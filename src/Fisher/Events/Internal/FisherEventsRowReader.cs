using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Fisher.Events.Schema;
using Fisher.Storage;
using JasperFx.Descriptors;
using JasperFx.Events;

namespace Fisher.Events.Internal;

/// <summary>
///     The canonical SELECT projection and row reader for <c>fi_events</c>.
/// </summary>
/// <remarks>
///     <para>
///         <b>The column order is locked here.</b> Every read composes its SELECT from
///         <see cref="ComposeSelectColumns" /> and reads positionally, so adding or renaming a
///         <c>fi_events</c> column means changing this file and only this file.
///     </para>
///     <para>
///         Every column conversion is explicit rather than delegated to
///         <c>DbDataReader.GetGuid</c> / <c>GetFieldValue&lt;DateTimeOffset&gt;</c>. That is
///         deliberate: Fisher stores Guids and timestamps as TEXT, and the write path converts them
///         explicitly on the way in (see <see cref="SqliteStorageDialect{TId}.ToDatabaseValue" /> and
///         <see cref="SqliteTimestamp" />). Reading them back through a provider convenience method
///         would leave the round trip depending on Microsoft.Data.Sqlite's coercion rules rather than
///         on Fisher's own storage decisions — the kind of asymmetry that breaks quietly under a
///         provider upgrade.
///     </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification =
        "Class-level: hydrates IEvent instances via ISerializer.FromJson on the event data column and the event mapping's Wrap. Event types are preserved by EventGraph registration on the caller side.")]
[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification =
        "Class-level: ISerializer.FromJson and Event<T>.MakeGenericType for envelope construction are annotated RDC. AOT consumers supply a source-generator-backed ISerializer.")]
internal static class FisherEventsRowReader
{
    /// <summary>
    ///     Mandatory columns, always projected. Ordinals 0–9.
    /// </summary>
    internal const string CoreSelectColumns =
        "seq_id, id, stream_id, version, data, type, timestamp, tenant_id, dotnet_type, is_archived";

    /// <summary>
    ///     How many columns <see cref="CoreSelectColumns" /> holds — the first ordinal any optional
    ///     metadata column can occupy.
    /// </summary>
    internal const int CoreColumnCount = 10;

    /// <summary>
    ///     <see cref="CoreSelectColumns" /> plus whichever optional metadata columns the active
    ///     options enable. Must stay in lockstep with <see cref="MetadataSlots.For" />.
    /// </summary>
    internal static string ComposeSelectColumns(EventStoreOptions options)
    {
        var sb = new StringBuilder(CoreSelectColumns);

        if (options.EnableCorrelationId)
        {
            sb.Append(", correlation_id");
        }

        if (options.EnableCausationId)
        {
            sb.Append(", causation_id");
        }

        if (options.EnableHeaders)
        {
            sb.Append(", headers");
        }

        if (options.EnableUserName)
        {
            sb.Append(", user_name");
        }

        // Last in the list, so every ordinal above it is unmoved by the optional columns before it.
        // Unconditional, because the column is (fisher#93).
        sb.Append(", data_binary");

        return sb.ToString();
    }

    /// <summary>
    ///     Read the current row as a wire <see cref="EventRecord" /> for the event store explorer
    ///     surface — <c>ReadStreamAsync</c> and friends.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Unlike <see cref="ReadEventAsGuid" /> and its siblings this <b>never resolves the CLR
    ///         event type</b>, and that is the entire point of the shape. The explorer exists to be
    ///         usable from a process that does not have the consumer's event assemblies — a CLI, a
    ///         monitoring console — so the body travels as raw JSON and the caller renders it. A row
    ///         whose <c>dotnet_type</c> this process cannot resolve is returned in full here, where the
    ///         hydrating readers return null and let the caller skip it.
    ///     </para>
    ///     <para>
    ///         The one case that cannot honour that is a binary body (fisher#93): reconstituting JSON
    ///         from MessagePack requires the type. When it resolves the body is round-tripped through
    ///         the serializer; when it does not, the record carries a placeholder rather than being
    ///         dropped, because a stream that silently loses its binary events is worse for a debugging
    ///         tool than one that says which events it could not render.
    ///     </para>
    /// </remarks>
    internal static EventRecord ReadEventRecord(DbDataReader reader, in EventHydrationContext ctx,
        in MetadataSlots slots)
    {
        var seqId = reader.GetInt64(0);
        var eventId = Guid.Parse(reader.GetString(1));
        var streamId = reader.GetString(2);
        var eventVersion = reader.GetInt64(3);
        var typeName = reader.GetString(5);
        var timestamp = SqliteTimestamp.FromDatabaseValue(reader.GetString(6));
        var tenantId = reader.IsDBNull(7) ? ctx.DefaultTenantId : reader.GetString(7);
        var dotNetTypeName = reader.IsDBNull(8) ? null : reader.GetString(8);

        JsonElement data;

        try
        {
            data = ReadBodyAsJson(reader, ctx, slots, typeName, dotNetTypeName);
        }
        catch (Exception e) when (IsBodyFailure(e))
        {
            throw DeserializationFailure(ctx, seqId, typeName, streamId, tenantId, e);
        }

        return new EventRecord(
            eventId,
            seqId,
            eventVersion,
            streamId,
            typeName,
            data,
            Metadata: null,
            timestamp,
            tenantId,
            Tags: null);
    }

    private static JsonElement ReadBodyAsJson(DbDataReader reader, in EventHydrationContext ctx,
        in MetadataSlots slots, string typeName, string? dotNetTypeName)
    {
        // Per row, not per type — same rule as ReadEventCore. data_binary being null is what decides
        // which column holds this row's body, so rows written before a type was marked [BinaryEvent]
        // still read as JSON.
        if (reader.IsDBNull(slots.BinaryDataIdx))
        {
            return JsonDocument.Parse(reader.GetString(4)).RootElement.Clone();
        }

        // fisher#795: by the stored event type name first, as every other hydration path
        var resolvedType = ctx.EventGraph.ResolveStoredEventType(typeName, dotNetTypeName);

        if (resolvedType is null)
        {
            return JsonDocument
                .Parse($$"""
                         {"$fisher":"binary event body; the CLR type {{JsonEncodedText.Encode(dotNetTypeName ?? "(unknown)")}} is not loaded in this process"}
                         """)
                .RootElement.Clone();
        }

        var mapping = ctx.EventGraph.EventMappingFor(resolvedType);
        var body = DeserializeBinary(reader, slots, mapping, resolvedType);

        return JsonSerializer.SerializeToDocument(body, resolvedType).RootElement.Clone();
    }

    /// <summary>
    ///     Read the current row as a hydrated <see cref="IEvent" /> for a Guid-identified stream.
    /// </summary>
    /// <exception cref="UnknownEventTypeException">
    ///     fisher#795: the row's type resolves to nothing in this process. It used to be skipped, so an aggregate
    ///     folded without it; Marten and Polecat throw.
    /// </exception>
    internal static async ValueTask<IEvent> ReadEventAsGuid(DbDataReader reader, EventHydrationContext ctx,
        MetadataSlots slots, CancellationToken token)
    {
        var @event = await ReadEventCore(reader, ctx, slots, token).ConfigureAwait(false)
                     ?? throw UnknownEventType(reader);

        @event.StreamId = ctx.StreamId is Guid g ? g : Guid.Empty;
        return @event;
    }

    /// <summary>
    ///     Read the current row as a hydrated <see cref="IEvent" /> for a string-identified stream.
    /// </summary>
    /// <exception cref="UnknownEventTypeException">As <see cref="ReadEventAsGuid" /> (fisher#795).</exception>
    internal static async ValueTask<IEvent> ReadEventAsString(DbDataReader reader, EventHydrationContext ctx,
        MetadataSlots slots, CancellationToken token)
    {
        var @event = await ReadEventCore(reader, ctx, slots, token).ConfigureAwait(false)
                     ?? throw UnknownEventType(reader);

        @event.StreamKey = ctx.StreamId.ToString();
        return @event;
    }

    /// <summary>
    ///     Read the current row for a query that spans streams, taking the stream identity from the row
    ///     rather than from the context.
    /// </summary>
    /// <remarks>
    ///     The single-stream reads above take the identity from
    ///     <see cref="EventHydrationContext.StreamId" /> because the caller filtered on it and already
    ///     knows the answer. A DCB tag query does not: matching events can come from any number of
    ///     streams, and taking the identity from the context would stamp every result with the same
    ///     wrong id. <c>stream_id</c> is at ordinal 2 of <see cref="CoreSelectColumns" />, which is why
    ///     this belongs here rather than at the call site.
    /// </remarks>
    internal static async ValueTask<IEvent?> ReadEventAcrossStreams(DbDataReader reader,
        EventHydrationContext ctx, MetadataSlots slots, bool isGuidIdentity, CancellationToken token)
    {
        var @event = await ReadEventCore(reader, ctx, slots, token).ConfigureAwait(false);

        if (@event is null)
        {
            return null;
        }

        if (isGuidIdentity)
        {
            @event.StreamId = Guid.Parse(reader.GetString(2));
        }
        else
        {
            @event.StreamKey = reader.GetString(2);
        }

        return @event;
    }

    /// <summary>
    ///     <see cref="ReadEventAcrossStreams" /> for a read that cannot leave an event out (fisher#795): a stream read,
    ///     a raw event query or a DCB tag read throws <see cref="UnknownEventTypeException" /> for a row whose type
    ///     resolves to nothing, as Marten and Polecat do, where they used to skip it. The async daemon and the stored
    ///     event rewriter keep <see cref="ReadEventAcrossStreams" />, which returns null: the daemon applies its own
    ///     <c>SkipUnknownEvents</c> policy, and the rewriter leaves an unreadable row as it is.
    /// </summary>
    internal static async ValueTask<IEvent> ReadKnownEventAcrossStreams(DbDataReader reader,
        EventHydrationContext ctx, MetadataSlots slots, bool isGuidIdentity, CancellationToken token)
        => await ReadEventAcrossStreams(reader, ctx, slots, isGuidIdentity, token).ConfigureAwait(false)
           ?? throw UnknownEventType(reader);

    /// <summary>
    ///     The refusal for a row whose type resolves to nothing, naming its <c>dotnet_type</c> (or its stored event
    ///     type name when it has none) and its sequence.
    /// </summary>
    /// <remarks>
    ///     marten#6457 parity: an empty <c>dotnet_type</c>, as another writer sharing the table may leave, is "none"
    ///     too, so the message names the alias to register rather than <c>''</c>.
    /// </remarks>
    internal static UnknownEventTypeException UnknownEventType(DbDataReader reader)
    {
        var (sequence, dotNetTypeName) = ReadUnresolvedIdentity(reader);
        return new UnknownEventTypeException(dotNetTypeName ?? reader.GetString(5), sequence);
    }

    /// <summary>
    ///     The failure for a row whose body won't read, with the row's stream and tenant on it (marten#6003), so the
    ///     daemon can park the stream of a single-stream projection without an <see cref="IEvent" /> to look at.
    /// </summary>
    private static JasperFx.Events.EventDeserializationFailureException DeserializationFailure(
        in EventHydrationContext ctx, long seqId, string typeName, string streamId, string tenantId, Exception e)
    {
        var isGuid = ctx.EventGraph.StreamIdentity == StreamIdentity.AsGuid;

        return new JasperFx.Events.EventDeserializationFailureException(seqId, typeName, e)
        {
            StreamId = isGuid && Guid.TryParse(streamId, out var id) ? id : null,
            StreamKey = isGuid ? null : streamId,
            TenantId = tenantId
        };
    }

    /// <summary>
    ///     The identity of a row whose <c>dotnet_type</c> did not resolve, for an error message.
    /// </summary>
    /// <remarks>
    ///     Exists so the async daemon can raise <c>UnknownEventTypeException</c> naming the offending
    ///     sequence and type when it is configured <em>not</em> to skip unknown events. Reading those
    ///     two columns at the call site instead would put ordinal knowledge outside this file, which is
    ///     the one thing the column order contract forbids.
    /// </remarks>
    internal static (long Sequence, string? DotNetTypeName) ReadUnresolvedIdentity(DbDataReader reader)
        => (reader.GetInt64(0), reader.IsDBNull(8) ? null : reader.GetString(8) is { Length: > 0 } name ? name : null);

    /// <summary>
    ///     Decode a row whose body is in <c>data_binary</c>.
    /// </summary>
    /// <remarks>
    ///     Refused by name when the row is binary and the type has no serializer registered in this
    ///     process — the same row a differently configured process wrote perfectly well. Returning
    ///     null or falling through to the JSON placeholder would present an event with every member
    ///     at its default, which is a far worse answer than an exception naming the configuration.
    /// </remarks>
    private static object DeserializeBinary(DbDataReader reader, in MetadataSlots slots,
        FisherEventType mapping, Type resolvedType)
        => RequireBinarySerializer(mapping, resolvedType)
            .Deserialize(resolvedType, (byte[])reader.GetValue(slots.BinaryDataIdx));

    /// <summary>
    ///     The binary serializer registered for this event type, or a refusal naming the missing
    ///     configuration.
    /// </summary>
    /// <remarks>
    ///     <b>Deliberately separable from the decode itself, and <see cref="ReadEventCore" /> calls it
    ///     outside that method's deserialization guard</b> (fisher#308). "No IEventBinarySerializer is
    ///     registered for this type" is a misconfiguration of the whole store rather than one
    ///     unreadable row, so it must not become an
    ///     <see cref="JasperFx.Events.EventDeserializationFailureException" /> that
    ///     <c>SkipSerializationErrors</c> then quarantines — that would bury the one thing worth
    ///     saying under a dead letter per binary event in the store.
    /// </remarks>
    private static IEventBinarySerializer RequireBinarySerializer(FisherEventType mapping, Type resolvedType)
        => mapping.BinarySerializer ?? throw new InvalidOperationException(
            $"This event row's body is a BLOB in {EventsTable.TableSuffix}.data_binary, but no "
            + $"IEventBinarySerializer is registered for '{resolvedType.FullName}'. Set "
            + "StoreOptions.Events.DefaultBinarySerializer, or register one for this type with "
            + $"StoreOptions.Events.UseBinarySerializer<{resolvedType.Name}>(...).");

    /// <summary>
    ///     Whether a failure raised while reading a row's body should be reported as an
    ///     <see cref="JasperFx.Events.EventDeserializationFailureException" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Cancellation is the caller's, not the data's, and an already-classified failure keeps
    ///         the sequence it was raised with rather than being wrapped a second time.
    ///     </para>
    ///     <para>
    ///         <b><see cref="JasperFx.Events.Upcasting.UpcastingException" /> is excluded for the same
    ///         reason <see cref="RequireBinarySerializer" />'s refusal is raised outside the guard
    ///         entirely.</b> Upstream raises it in exactly two places, and both are contract refusals
    ///         rather than data failures: an async-only transformation reached from a synchronous
    ///         path, and a payload asked for an encoding it cannot supply — which is what Fisher's own
    ///         "a raw-JSON transformation cannot read a <c>data_binary</c> body" refusal is. Those are
    ///         misconfigurations of the whole transformation, so wrapping them would let
    ///         <c>SkipSerializationErrors</c> — on by default — quarantine every event of that type in
    ///         turn and bury the message that names the remedy. A transformation's <em>own</em>
    ///         exception is not an <c>UpcastingException</c> and is still wrapped, which is the data
    ///         failure the policy is for.
    ///     </para>
    /// </remarks>
    private static bool IsBodyFailure(Exception e)
        => e is not OperationCanceledException
           and not JasperFx.Events.EventDeserializationFailureException
           and not JasperFx.Events.Upcasting.UpcastingException;

    /// <summary>
    ///     Run the registered upcast transformation for this row's stored event type name, if there is
    ///     one, and return the transformed body. Null means "no transformation" — hydrate normally.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>The stored event type name decides, and the <c>dotnet_type</c> hint does not get a
    ///         vote</b> — the marten#4680 authority rule, which the shared registry states as: a
    ///         registered transformation is the authoritative interpretation of its source name. It is
    ///         consulted <em>before</em> <c>ResolveEventType</c> for exactly that reason. The case it
    ///         exists for is a store that still has the old CLR type in its codebase: a typed append of
    ///         it writes both the source name and a <c>dotnet_type</c> pointing at the old type, and
    ///         letting the hint win would read those rows back as the old schema while every row
    ///         written by the previous deployment upcast correctly. Same store, same event type name,
    ///         two answers.
    ///     </para>
    ///     <para>
    ///         <b>Guarded on <c>HasAny</c> first</b>, so a store with no upcasts pays one boolean field
    ///         read per row and nothing else — no dictionary probe, no payload struct, no state
    ///         machine, since the method completes synchronously.
    ///     </para>
    /// </remarks>
    private static async ValueTask<object?> TryUpcast(DbDataReader reader, EventHydrationContext ctx,
        MetadataSlots slots, string typeName, CancellationToken token)
    {
        var upcasters = ctx.EventGraph.Upcasters;

        if (!upcasters.HasAny || !upcasters.TryFindTransformation(typeName, out var transformation))
        {
            return null;
        }

        var binary = reader.IsDBNull(slots.BinaryDataIdx)
            ? null
            : (byte[])reader.GetValue(slots.BinaryDataIdx);

        var payload = new Upcasting.FisherUpcastPayload(ctx.EventGraph, ctx.Serializer,
            reader.GetString(4), binary, typeName);

        // The async delegate, always — never the sync one. An async-only registration's synchronous
        // delegate throws UpcastingException by design, and Fisher has no synchronous read path to
        // reserve it for; a transformation registered the ordinary way wraps its sync delegate here
        // and completes without awaiting anything.
        return await transformation.UpcastAsync(payload, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Everything except the stream identity, which the specialized wrappers assign.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Asynchronous because upcasting can be</b> (fisher#191). The shared contract lets a
    ///         transformation be registered async-only, whose synchronous delegate throws by design —
    ///         so a store that hydrated synchronously could not honour one at all. Every Fisher read
    ///         path that reaches here is already inside an <c>await reader.ReadAsync(...)</c> loop, so
    ///         the change costs a <c>ValueTask</c> per row and nothing else; the ordinary path never
    ///         awaits anything and completes synchronously.
    ///     </para>
    /// </remarks>
    private static async ValueTask<IEvent?> ReadEventCore(DbDataReader reader, EventHydrationContext ctx,
        MetadataSlots slots, CancellationToken token)
    {
        var seqId = reader.GetInt64(0);

        // Parse over GetString, measured (fisher#546): the provider has no allocation-free TEXT read, and
        // GetChars/GetBytes open a blob handle per call. CLAUDE.md's "Row readers" has the numbers.
        var eventId = Guid.Parse(reader.GetString(1));
        // stream_id at ordinal 2 — the caller already knows it; not read here.
        var eventVersion = reader.GetInt64(3);
        var typeName = reader.GetString(5);
        var eventTimestamp = SqliteTimestamp.FromDatabaseValue(reader.GetString(6));
        var tenantId = reader.IsDBNull(7) ? ctx.DefaultTenantId : reader.GetString(7);
        var dotNetTypeName = reader.IsDBNull(8) ? null : reader.GetString(8);
        var isArchived = reader.GetInt64(9) != 0;

        object? upcast;

        try
        {
            upcast = await TryUpcast(reader, ctx, slots, typeName, token).ConfigureAwait(false);
        }
        catch (Exception e) when (IsBodyFailure(e))
        {
            throw DeserializationFailure(ctx, seqId, typeName, reader.GetString(2), tenantId, e);
        }

        // fisher#795: by the stored event type name first (EventGraph.ResolveStoredEventType), so an event type moved
        // to another namespace reads back as the registered type rather than the old one while that is still loaded
        var resolvedType = upcast?.GetType() ?? ctx.EventGraph.ResolveStoredEventType(typeName, dotNetTypeName);

        if (resolvedType is null)
        {
            return null;
        }

        var mapping = ctx.EventGraph.EventMappingFor(resolvedType);

        // Whichever column holds this row's body — decided PER ROW, by data_binary being null or not,
        // never by the event type's current setting (fisher#93). That is what makes marking a type
        // [BinaryEvent] an in-place change: rows written before the change still carry JSON, and this
        // still reads them. A dispatch on the type would misread every one of them instead.
        //
        // The binary serializer is resolved BEFORE the guard below and its refusal is left to
        // propagate — see RequireBinarySerializer for why a missing registration must not be
        // quarantinable.
        var binarySerializer = upcast is not null || reader.IsDBNull(slots.BinaryDataIdx)
            ? null
            : RequireBinarySerializer(mapping, resolvedType);

        object data;

        try
        {
            // fisher#308. A body that will not parse is the one failure the daemon's
            // SkipSerializationErrors policy governs, and it had nothing to catch: a raw JsonException
            // escaped the loader, was wrapped in EventLoaderException after the resilient loader's
            // retries, and paused the shard as ShardFailureCategory.Other with no dead letter. Done
            // here rather than at each caller because this is the single hydration point every read
            // path converges on — the same argument the upcasting hook makes one line above.
            //
            // The BLOB is read as a byte[] and handed to the byte[] Deserialize, not into a rented buffer
            // for the span overload (jasperfx#1187), and that was measured rather than assumed
            // (fisher#555). Microsoft.Data.Sqlite 10.0.9 has no allocation-free read of a column's
            // bytes: GetBytes and GetStream copy a cached array unless the row carries the rowid, and
            // with the rowid (seq_id is selected) they open incremental blob I/O per row, which costs
            // ~2 µs and ~350 bytes against ~0.3 µs and 224 bytes for a 200-byte body. The span default
            // would also copy the bytes back into an array for any serializer that does not override it.
            data = upcast ?? (binarySerializer is null
                ? ctx.Serializer.FromJson(resolvedType, reader.GetString(4))
                : binarySerializer.Deserialize(resolvedType, (byte[])reader.GetValue(slots.BinaryDataIdx)));
        }
        catch (Exception e) when (IsBodyFailure(e))
        {
            throw DeserializationFailure(ctx, seqId, typeName, reader.GetString(2), tenantId, e);
        }

        var @event = mapping.Wrap(data);

        @event.Id = eventId;
        @event.Sequence = seqId;
        @event.Version = eventVersion;
        @event.Timestamp = eventTimestamp;
        @event.TenantId = tenantId;
        @event.EventTypeName = typeName;
        @event.DotNetTypeName = dotNetTypeName!;
        @event.IsArchived = isArchived;

        if (slots.CorrelationIdx >= 0)
        {
            @event.CorrelationId = reader.IsDBNull(slots.CorrelationIdx)
                ? null
                : reader.GetString(slots.CorrelationIdx);
        }

        if (slots.CausationIdx >= 0)
        {
            @event.CausationId = reader.IsDBNull(slots.CausationIdx)
                ? null
                : reader.GetString(slots.CausationIdx);
        }

        if (slots.HeadersIdx >= 0 && !reader.IsDBNull(slots.HeadersIdx))
        {
            @event.Headers = ctx.Serializer
                .FromJson<Dictionary<string, object>>(reader.GetString(slots.HeadersIdx));
        }

        if (slots.UserNameIdx >= 0)
        {
            @event.UserName = reader.IsDBNull(slots.UserNameIdx)
                ? null
                : reader.GetString(slots.UserNameIdx);
        }

        return @event;
    }
}
