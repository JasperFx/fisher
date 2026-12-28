using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Fisher.Events.Upcasting;
using Fisher.Serialization;
using Fisher.Storage;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Upcasting;
using Weasel.Storage;

namespace Fisher.Events.Internal;

/// <summary>
///     The one place an <c>fi_events</c> row becomes an <see cref="IEvent" />, on Weasel.Storage's
///     <see cref="EventRowReaderBase" /> (fisher#811 item 4). The row has to be in
///     <see cref="FisherEventsRowReader.ComposeSelectColumns" />'s order.
/// </summary>
/// <remarks>
///     <para>
///         The base owns the order of the work: the upcast first (marten#4680), then the type, the body, the envelope
///         and the metadata, and which failures mean what to the daemon. Fisher supplies what is its own:
///     </para>
///     <list type="bullet">
///         <item>
///             <b>Every Guid and timestamp converted from TEXT here</b>, never through the provider's
///             <c>GetGuid</c>/<c>GetFieldValue&lt;DateTimeOffset&gt;</c>: Fisher writes them as TEXT through its own
///             conversions, and the round trip must not depend on Microsoft.Data.Sqlite's coercion rules
///             (<see cref="ReadRow" />).
///         </item>
///         <item>
///             The stored event type name before <c>dotnet_type</c> (fisher#795), through
///             <see cref="ResolveEventMapping" />, which also refuses a binary row with no binary serializer
///             registered, unwrapped: a missing registration is a configuration error that must stop the daemon,
///             not an unreadable event <c>SkipSerializationErrors</c> may quarantine.
///         </item>
///         <item>
///             A binary row upcast too (<see cref="TryFindUpcast" />): <see cref="FisherUpcastPayload" /> reads the
///             BLOB through the old type's serializer, where the base upcasts JSON rows only. And an
///             <see cref="UpcastingException" /> (an upcaster that cannot run against the row, by configuration)
///             propagates as itself, not as an unreadable event (<see cref="DeserializationFailure" />).
///         </item>
///         <item>
///             The BLOB read off the reader as a <c>byte[]</c> when no upcast needs it first
///             (<see cref="EventRow.BinaryDataOnReader" />), measured in fisher#555 as cheaper than any pooled or
///             span read Microsoft.Data.Sqlite offers.
///         </item>
///     </list>
///     <para>
///         <b>Two per serializer</b>, from <see cref="EventGraph.RowReaderFor" />. An across-streams reader takes
///         each event's stream from its row. A stream reader does not read <c>stream_id</c> at all, because the caller
///         already knows it (<see cref="ReadInStreamAsync" />), which saves a string and a parse per row on every
///         stream fetch, aggregation and <c>FetchForWriting</c>.
///     </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification =
        "Class-level: hydrates IEvent instances via ISerializer.FromJson on the event data column and the event mapping's Wrap. Event types are preserved by EventGraph registration on the caller side.")]
[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification =
        "Class-level: ISerializer.FromJson and Event<T>.MakeGenericType for envelope construction are annotated RDC. AOT consumers supply a source-generator-backed ISerializer.")]
internal sealed class FisherEventRowReader : EventRowReaderBase
{
    private const int StreamIdOrdinal = 2;
    private const int DataOrdinal = 4;
    private const int TypeOrdinal = 5;
    private const int TenantOrdinal = 7;
    private const int DotNetTypeOrdinal = 8;

    private readonly EventGraph _events;
    private readonly MetadataSlots _slots;
    private readonly bool _guidStreams;
    private readonly bool _readsStreamId;

    internal FisherEventRowReader(EventGraph events, ISerializer serializer, bool readsStreamId) : base(events)
    {
        _events = events;
        Serializer = serializer;
        _slots = MetadataSlots.For(events.EventOptions);
        _guidStreams = events.StreamIdentity == StreamIdentity.AsGuid;
        _readsStreamId = readsStreamId;
    }

    public ISerializer Serializer { get; }

    /// <summary>
    ///     An across-streams read that cannot leave an event out (fisher#795): a row whose type nothing resolves
    ///     throws <see cref="UnknownEventTypeException" /> rather than reading as null.
    /// </summary>
    public ValueTask<IEvent> ReadKnownAsync(DbDataReader reader, CancellationToken token)
    {
        var pending = ReadAsync(reader, token);
        if (pending.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // completed successfully, so Result does not block
            return new ValueTask<IEvent>(pending.Result ?? throw FisherEventsRowReader.UnknownEventType(reader));
#pragma warning restore VSTHRD103
        }

        return awaitKnown(reader, pending);
    }

    private static async ValueTask<IEvent> awaitKnown(DbDataReader reader, ValueTask<IEvent?> pending)
        => await pending.ConfigureAwait(false) ?? throw FisherEventsRowReader.UnknownEventType(reader);

    /// <summary>
    ///     A row of the stream <paramref name="streamId" /> (a Guid or a string, per the store's identity), read by
    ///     a stream reader, which never reads <c>stream_id</c> back off the row. A row whose type nothing resolves
    ///     throws, so an aggregate never folds without it (fisher#795).
    /// </summary>
    /// <remarks>
    ///     Not an <c>async</c> method: a row with no upcast completes synchronously in the base, and a wrapper here
    ///     would put back the state machine per row that took away.
    /// </remarks>
    public ValueTask<IEvent> ReadInStreamAsync(DbDataReader reader, object streamId, CancellationToken token)
    {
        var pending = ReadAsync(reader, token);
        if (pending.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // completed successfully, so Result does not block
            return new ValueTask<IEvent>(stamp(pending.Result ?? throw FisherEventsRowReader.UnknownEventType(reader),
                streamId));
#pragma warning restore VSTHRD103
        }

        return awaitInStream(reader, pending, streamId);
    }

    private async ValueTask<IEvent> awaitInStream(DbDataReader reader, ValueTask<IEvent?> pending, object streamId)
    {
        IEvent? @event;
        try
        {
            @event = await pending.ConfigureAwait(false);
        }
        // The row's stream was not read, so the failure names the stream the caller is reading.
        catch (EventDeserializationFailureException e) when (e.StreamId is null && e.StreamKey is null)
        {
            throw new EventDeserializationFailureException(e.Sequence, e.EventTypeName, e.InnerException!)
            {
                StreamId = streamId as Guid?,
                StreamKey = _guidStreams ? null : streamId.ToString(),
                TenantId = e.TenantId
            };
        }

        return stamp(@event ?? throw FisherEventsRowReader.UnknownEventType(reader), streamId);
    }

    private IEvent stamp(IEvent @event, object streamId)
    {
        if (_guidStreams)
        {
            @event.StreamId = streamId is Guid id ? id : Guid.Empty;
        }
        else
        {
            @event.StreamKey = streamId.ToString();
        }

        return @event;
    }

    protected override EventRow ReadRow(DbDataReader reader)
    {
        var typeName = reader.GetString(TypeOrdinal);
        var binary = !reader.IsDBNull(_slots.BinaryDataIdx);

        // A binary row an upcast will read needs its JSON placeholder and its bytes on the row, because the upcast
        // payload is built from the row alone. Every other binary row leaves the bytes on the reader for
        // DeserializeData to read; a JSON row reads its body, as it always did.
        var upcastsBinary = binary && Registry.Upcasters.HasAny && Registry.Upcasters.TryFindTransformation(typeName, out _);

        string? streamKey = null;
        var streamId = Guid.Empty;
        if (_readsStreamId)
        {
            if (_guidStreams)
            {
                streamId = Guid.Parse(reader.GetString(StreamIdOrdinal));
            }
            else
            {
                streamKey = reader.GetString(StreamIdOrdinal);
            }
        }

        return new EventRow
        {
            Sequence = reader.GetInt64(0),
            // Parse over GetString, measured (fisher#546): the provider has no allocation-free TEXT read, and
            // GetChars/GetBytes open a blob handle per call. CLAUDE.md's "Row readers" has the numbers.
            Id = Guid.Parse(reader.GetString(1)),
            StreamId = streamId,
            StreamKey = streamKey,
            Version = reader.GetInt64(3),
            Json = !binary || upcastsBinary ? reader.GetString(DataOrdinal) : null,
            BinaryData = upcastsBinary ? (byte[])reader.GetValue(_slots.BinaryDataIdx) : null,
            // Per row, not per type (fisher#93): data_binary being null is what decides which column holds this
            // row's body, so rows written before a type was marked [BinaryEvent] still read as JSON.
            BinaryDataOnReader = binary && !upcastsBinary,
            EventTypeName = typeName,
            DotNetTypeName = reader.IsDBNull(DotNetTypeOrdinal) ? null : reader.GetString(DotNetTypeOrdinal),
            Timestamp = SqliteTimestamp.FromDatabaseValue(reader.GetString(6)),
            // NOT NULL with a default in the schema; the fallback is for a file another writer touched.
            TenantId = reader.IsDBNull(TenantOrdinal) ? StorageConstants.DefaultTenantId : reader.GetString(TenantOrdinal),
            IsArchived = reader.GetInt64(9) != 0
        };
    }

    // The async delegate, always, since every Fisher read path awaits: an async-only registration's synchronous
    // delegate throws UpcastingException by design. A binary row is upcast too; FisherUpcastPayload reads the BLOB.
    protected override bool TryFindUpcast(EventRow row, [NotNullWhen(true)] out UpcastTransformation? transformation)
    {
        if (!Registry.Upcasters.HasAny)
        {
            transformation = null;
            return false;
        }

        return Registry.Upcasters.TryFindTransformation(row.EventTypeName, out transformation);
    }

    protected override IUpcastPayload CreateUpcastPayload(EventRow row)
        => new FisherUpcastPayload(_events, Serializer, row.Json!, row.BinaryData, row.EventTypeName);

    // fisher#795: by the stored event type name first, so an event type moved to another namespace reads back as the
    // registered type rather than the old one while that is still loaded. Called outside the base's failure wrap, so
    // a binary row with no serializer refuses as itself: see RequireBinarySerializer.
    protected override IEventType? ResolveEventMapping(in EventRow row)
    {
        var type = _events.ResolveStoredEventType(row.EventTypeName, row.DotNetTypeName);
        if (type is null)
        {
            return null;
        }

        var mapping = _events.EventMappingFor(type);
        if (row.IsBinary)
        {
            RequireBinarySerializer(mapping, type);
        }

        return mapping;
    }

    protected override object DeserializeData(Type eventType, EventRow row)
        => row.BinaryData is { } bytes
            ? RequireBinarySerializer(_events.EventMappingFor(eventType), eventType).Deserialize(eventType, bytes)
            : Serializer.FromJson(eventType, row.Json!);

    // The BLOB as a byte[] for the byte[] Deserialize, not a rented buffer for the span overload (jasperfx#1187),
    // measured rather than assumed (fisher#555): Microsoft.Data.Sqlite has no allocation-free read of a column's bytes,
    // and with the rowid selected GetBytes/GetStream open incremental blob I/O per row (~2 µs against ~0.3 µs).
    protected override object DeserializeData(Type eventType, EventRow row, DbDataReader reader)
        => row.BinaryDataOnReader
            ? RequireBinarySerializer(_events.EventMappingFor(eventType), eventType)
                .Deserialize(eventType, (byte[])reader.GetValue(_slots.BinaryDataIdx))
            : DeserializeData(eventType, row);

    protected override void ReadMetadata(DbDataReader reader, IEvent @event)
    {
        if (_slots.CorrelationIdx >= 0)
        {
            @event.CorrelationId = reader.IsDBNull(_slots.CorrelationIdx) ? null : reader.GetString(_slots.CorrelationIdx);
        }

        if (_slots.CausationIdx >= 0)
        {
            @event.CausationId = reader.IsDBNull(_slots.CausationIdx) ? null : reader.GetString(_slots.CausationIdx);
        }

        if (_slots.HeadersIdx >= 0 && !reader.IsDBNull(_slots.HeadersIdx))
        {
            @event.Headers = Serializer.FromJson<Dictionary<string, object>>(reader.GetString(_slots.HeadersIdx));
        }

        if (_slots.UserNameIdx >= 0)
        {
            @event.UserName = reader.IsDBNull(_slots.UserNameIdx) ? null : reader.GetString(_slots.UserNameIdx);
        }
    }

    // fisher#308 / marten#6003: an unreadable body is EventDeserializationFailureException carrying the row's stream
    // and tenant, which SkipSerializationErrors governs. Two failures are not unreadable bodies and propagate as
    // themselves, as they always have: an UpcastingException (the upcaster cannot run against this row, which is a
    // configuration error) and an EventDeserializationFailureException an upcaster raised itself.
    protected override Exception DeserializationFailure(EventRow row, Exception inner)
    {
        if (inner is UpcastingException or EventDeserializationFailureException)
        {
            ExceptionDispatchInfo.Throw(inner);
        }

        return new EventDeserializationFailureException(row.Sequence, row.EventTypeName, inner)
        {
            StreamId = _guidStreams && row.StreamId != Guid.Empty ? row.StreamId : null,
            StreamKey = _guidStreams ? null : row.StreamKey,
            TenantId = row.TenantId
        };
    }

    /// <summary>
    ///     The binary serializer a BLOB row needs. Its refusal is never wrapped as an unreadable event: the row is
    ///     fine and the process is misconfigured, so the daemon must stop rather than quarantine every binary event.
    /// </summary>
    internal static IEventBinarySerializer RequireBinarySerializer(FisherEventType mapping, Type resolvedType)
        => mapping.BinarySerializer ?? throw new InvalidOperationException(
            $"This event row's body is a BLOB in {Schema.EventsTable.TableSuffix}.data_binary, but no "
            + $"IEventBinarySerializer is registered for '{resolvedType.FullName}'. Set "
            + "StoreOptions.Events.DefaultBinarySerializer, or register one for this type with "
            + $"StoreOptions.Events.UseBinarySerializer<{resolvedType.Name}>(...).");
}
