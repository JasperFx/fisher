using Fisher.Internal;
using JasperFx.Events;

namespace Fisher.Events;

/// <summary>
///     The event store surface on a Fisher session, implementing JasperFx's shared
///     <see cref="IEventStoreOperations" /> — the interface the cross-store compliance suites run
///     everything through.
/// </summary>
/// <remarks>
///     Stream actions are accumulated here and turned into storage operations by
///     <see cref="AppendPlanner" /> during <c>SaveChangesAsync</c>, at which point the current server
///     version of each existing stream is known and event versions can be assigned.
/// </remarks>
public partial class EventOperations : EventOperationsBase, IEventStoreOperations
{
    private readonly Dictionary<object, StreamAction> _streams = new();
    private readonly FisherSession _session;
    private readonly string? _tenantId;

    internal EventOperations(FisherSession session, string? tenantId = null)
    {
        _session = session;
        _tenantId = tenantId;
    }

    /// <summary>
    ///     The tenant every append and every read here is scoped to.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The session's own, unless this is a tenant scope's event surface — see
    ///         <see cref="ITenantOperations" /> (fisher#33). Everything in this class reads it rather
    ///         than the session's, which is the entire mechanism: an appended <c>StreamAction</c> is
    ///         stamped with it here, and <c>AppendPlanner</c> already writes each stream's own tenant
    ///         rather than the session's, so a cross-tenant append needed no change to the write path.
    ///     </para>
    ///     <para>
    ///         A tenant scope gets its own <c>EventOperations</c>, and therefore its own
    ///         <see cref="_streams" /> dictionary. That is not tidiness: the dictionary is keyed by
    ///         stream id, and under conjoined tenancy the same id in two tenants is two different
    ///         streams — sharing one dictionary would silently merge them.
    ///     </para>
    /// </remarks>
    internal string TenantId
    {
        get
        {
            if (_tenantId is null)
            {
                return _session.TenantId;
            }

            // The event-store half of the rule FisherSession.StorageFor applies to documents: with
            // TenancyStyle.Single there is no tenant_id on fi_streams or fi_events, so a scoped append
            // would write the one unscoped stream space and a scoped read would answer about it — both
            // silently. Refused rather than ignored.
            if (Graph.TenancyStyle != JasperFx.MultiTenancy.TenancyStyle.Conjoined)
            {
                throw new InvalidOperationException(
                    $"The event store is not multi-tenanted, so it cannot be reached through ForTenant("
                    + $"\"{_tenantId}\"): fi_streams and fi_events have no tenant_id column, and both the "
                    + "append and the read would use the one stream space every tenant shares. Set "
                    + "StoreOptions.Events.TenancyStyle = TenancyStyle.Conjoined before the schema is "
                    + "created, or use the session itself.");
            }

            return _tenantId;
        }
    }

    private EventGraph Graph => _session.EventGraph;

    /// <summary>
    ///     Every stream touched in this unit of work, keyed by stream id or key.
    /// </summary>
    /// <remarks>
    ///     Public because an integration has to read it <b>before</b> the commit. Wolverine's fast event
    ///     forwarding publishes appended events as messages from an
    ///     <c>IDocumentSessionListener.BeforeSaveChangesAsync</c>, and its append tracking notifies the
    ///     runtime observer from the same hook; both need the pending streams, and
    ///     <see cref="Services.IChangeSet.GetStreams" /> only exists afterwards. Marten and Polecat both
    ///     expose the equivalent, which is what let wolverine#3907 port the two listeners unchanged.
    ///     Reading it does not commit or clear anything.
    /// </remarks>
    public IReadOnlyCollection<StreamAction> PendingStreams => _streams.Values;

    internal void ClearPendingStreams()
    {
        _streams.Clear();
        _versionsPinnedForCommit.Clear();

        // marten#6507: a read after the commit, or after the pending changes are ejected, starts from what is stored
        ClearHeld();
    }

    /// <summary>
    ///     Wrap raw event data in an <see cref="IEvent" /> envelope carrying its type metadata,
    ///     without appending it. Use this when the envelope's metadata — correlation id, headers, tags
    ///     — has to be set before the event is appended.
    /// </summary>
    public IEvent BuildEvent(object eventData) => Graph.BuildEvent(eventData);

    /// <summary>
    ///     Mark a stream and all of its events archived, so the async daemon skips them. Queued until
    ///     <c>SaveChangesAsync</c>.
    /// </summary>
    public void ArchiveStream(Guid streamId)
    {
        AssertGuidIdentity();
        _session.QueueOperation(Graph.ArchiveStreamOperation(streamId, TenantId, true));
    }

    /// <inheritdoc cref="ArchiveStream(Guid)" />
    public void ArchiveStream(string streamKey)
    {
        AssertStringIdentity();
        _session.QueueOperation(Graph.ArchiveStreamOperation(streamKey, TenantId, true));
    }

    /// <summary>
    ///     Reverse <see cref="ArchiveStream(Guid)" />: clear the archived flag on the stream and its
    ///     events. Queued until <c>SaveChangesAsync</c>.
    /// </summary>
    /// <remarks>
    ///     Implements <see cref="IEventStoreOperations.UnArchiveStream(Guid)" /> (JasperFx/marten#5476).
    ///     Save the unarchive in its own unit of work before appending to the stream: the append path
    ///     checks for an archived stream before the batch is written, so an unarchive and an append in
    ///     the same <c>SaveChangesAsync</c> is refused with <see cref="ArchivedStreamException" />.
    /// </remarks>
    public void UnArchiveStream(Guid streamId)
    {
        AssertGuidIdentity();
        _session.QueueOperation(Graph.ArchiveStreamOperation(streamId, TenantId, false));
    }

    /// <inheritdoc cref="UnArchiveStream(Guid)" />
    public void UnArchiveStream(string streamKey)
    {
        AssertStringIdentity();
        _session.QueueOperation(Graph.ArchiveStreamOperation(streamKey, TenantId, false));
    }

    /// <summary>
    ///     Hard-delete a stream and every event in it. Queued until <c>SaveChangesAsync</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Unlike <see cref="ArchiveStream(Guid)" />, which only sets a flag, this destroys data —
    ///         the events are gone and cannot be re-read or re-projected. Archiving is what you want
    ///         for a stream that is merely finished.
    ///     </para>
    ///     <para>
    ///         The deleted events keep their <c>seq_id</c> values reserved, because
    ///         <c>AUTOINCREMENT</c> never reuses a sequence number. That is what stops a tombstoned
    ///         stream from hiding later events behind an async projection's high-water mark — see
    ///         CLAUDE.md.
    ///     </para>
    /// </remarks>
    public void TombstoneStream(Guid streamId)
    {
        AssertGuidIdentity();
        _session.QueueOperation(Graph.TombstoneStreamOperation(streamId, TenantId));
    }

    /// <inheritdoc cref="TombstoneStream(Guid)" />
    public void TombstoneStream(string streamKey)
    {
        AssertStringIdentity();
        _session.QueueOperation(Graph.TombstoneStreamOperation(streamKey, TenantId));
    }

    // ---- the shared write surface (jasperfx#1047) ----
    //
    // StartStream, Append, AppendOptimistic, AppendExclusive, FetchForWriting, FetchForExclusiveWriting,
    // WriteToAggregate and WriteExclusivelyToAggregate are EventOperationsBase's, which validates every
    // overload the same way on every store before anything is read. What is Fisher's is below: tracking
    // the actions in the session (stamped with THIS instance's tenant, which is a tenant scope's under
    // ForTenant), reading a version, and the fold.
    //
    // ⚠️ Append(stream, expectedVersion, ...) now means the version AFTER the append, as on Marten and
    // Polecat. Fisher used to read it as the version before.

    protected override StreamIdentity StreamIdentity => Graph.StreamIdentity;

    protected override StreamAction StartStreamCore(Type? aggregateType, Guid id, object[] events)
    {
        var stream = StreamAction.Start(Graph, id, events);
        stream.TenantId = TenantId;
        stream.AggregateType = aggregateType;

        return Track(id, stream);
    }

    protected override StreamAction StartStreamCore(Type? aggregateType, string streamKey, object[] events)
    {
        var stream = StreamAction.Start(Graph, streamKey, events);
        stream.TenantId = TenantId;
        stream.AggregateType = aggregateType;

        return Track(streamKey, stream);
    }

    protected override StreamAction AppendCore(Guid stream, object[] events)
        => AppendTo(stream, () => StreamAction.Append(Graph, stream, events), events);

    protected override StreamAction AppendCore(string stream, object[] events)
        => AppendTo(stream, () => StreamAction.Append(Graph, stream, events), events);

    // fisher#689: "exclusive" takes the database file's write lock (BEGIN IMMEDIATE) and holds it until the
    // unit of work commits, so a competing exclusive writer waits its turn instead of failing. SQLite has no
    // row lock, so it is the file's lock rather than the stream's. See FisherSession.AcquireExclusiveWriteLockAsync.
    // A missing stream is NonExistentStreamException, which AppendOptimistic has always thrown.
    protected override async Task<long> ReadStreamVersionCore<TId>(TId stream, bool exclusive, CancellationToken token)
    {
        if (exclusive)
        {
            await _session.AcquireExclusiveWriteLockAsync(stream, null, token).ConfigureAwait(false);
        }

        return await RequireStreamVersionAsync(stream, token).ConfigureAwait(false);
    }

    protected override async Task<IEventStream<T>> FetchForWritingCore<T, TId>(TId id, long? expectedVersion,
        bool exclusive, CancellationToken cancellation)
    {
        if (exclusive)
        {
            await _session.AcquireExclusiveWriteLockAsync(id, typeof(T), cancellation).ConfigureAwait(false);
        }

        return await FetchForWritingAsync<T>(id, expectedVersion, cancellation).ConfigureAwait(false);
    }

    protected override Task SaveChangesCore(CancellationToken cancellation) => _session.SaveChangesAsync(cancellation);

    private StreamAction AppendTo(object key, Func<StreamAction> create, object[] events)
    {
        if (_streams.TryGetValue(key, out var existing))
        {
            existing.AddEvents(events.Select(Graph.BuildEvent).ToArray());
            return existing;
        }

        var stream = create();
        stream.TenantId = TenantId;

        return Track(key, stream);
    }

    private StreamAction Track(object key, StreamAction stream)
    {
        _streams[key] = stream;
        return stream;
    }

    /// <summary>
    ///     Whether this stream action is the one currently tracked for its stream.
    /// </summary>
    internal bool IsTracking(StreamAction stream)
        => _streams.TryGetValue(KeyFor(stream), out var tracked) && ReferenceEquals(tracked, stream);

    /// <summary>
    ///     Re-track a stream action that replaced the one previously held for its stream — how
    ///     <c>IEventStream.TryFastForwardVersion</c> re-arms a stream after its events were committed.
    /// </summary>
    internal void TrackFetched(StreamAction stream) => Track(KeyFor(stream), stream);

    private object KeyFor(StreamAction stream)
        => IsGuidIdentity ? stream.Id : stream.Key!;

    private void AssertGuidIdentity()
    {
        if (Graph.StreamIdentity != StreamIdentity.AsGuid)
        {
            throw new InvalidOperationException(
                "This event store is configured for string stream identity (StreamIdentity.AsString); " +
                "use the string stream key overloads.");
        }
    }

    private void AssertStringIdentity()
    {
        if (Graph.StreamIdentity != StreamIdentity.AsString)
        {
            throw new InvalidOperationException(
                "This event store is configured for Guid stream identity (StreamIdentity.AsGuid); " +
                "use the Guid stream id overloads.");
        }
    }
}
