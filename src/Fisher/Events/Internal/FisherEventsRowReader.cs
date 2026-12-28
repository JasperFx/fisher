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
    ///         Unlike <see cref="FisherEventRowReader" /> this <b>never resolves the CLR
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
        // Per row, not per type — same rule as FisherEventRowReader. data_binary being null is what decides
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
    ///     <b>Deliberately separable from the decode itself, and <see cref="FisherEventRowReader" /> keeps its own copy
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
}
