using Fisher.Events.Daemon;
using Fisher.Storage;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fisher;

/// <summary>
///     The storage seam the async projection daemon runs on — <see cref="IEventStore{TOperations,TQuerySession}" />
///     closed over Fisher's session pair.
/// </summary>
/// <remarks>
///     <para>
///         The daemon itself is JasperFx's: the coordinator, the subscription agents, the shard tracker,
///         the throttled and resilient loaders. What a store supplies is this interface plus the three
///         types in <c>Events/Daemon</c> — the high-water detector, the event loader and the projection
///         batch. Everything here is either a projection of configuration the store already holds or a
///         short piece of SQL against <c>fi_event_progression</c>.
///     </para>
///     <para>
///         Implemented explicitly, as the rest of the <see cref="IEventStore" /> surface is, so none of
///         it lands on the store's own public API. Application code never calls these; the daemon does.
///     </para>
///     <para>
///         <b>Every member taking an <see cref="IEventDatabase" /> resolves against it</b> (fisher#57).
///         For a long time they all ignored it, on the true-enough grounds that a Fisher store was one
///         file; under database-per-tenant (fisher#47) it is not, and ignoring it would read one tenant's
///         events and write every tenant's documents from them. <see cref="DatabaseFrom" /> is the single
///         place that resolution happens.
///     </para>
///     <para>
///         <b>A daemon is per database, and shard names did not have to change.</b>
///         <c>fi_event_progression</c> lives in each tenant's own file, so two tenants running the same
///         projection are two daemons writing the same shard name to two different tables. Making shard
///         identity (projection, tenant) — which fisher#57 expected — would have been a second key for a
///         distinction the file boundary already draws.
///     </para>
/// </remarks>
public partial class DocumentStore : IEventStore<IDocumentSession, IQuerySession>,
    ISubscriptionRunner<Subscriptions.ISubscription>
{
    // ---- configuration the daemon reads ----

    IEventRegistry IEventStore<IDocumentSession, IQuerySession>.Registry => EventGraph;

    string IEventStore<IDocumentSession, IQuerySession>.DefaultDatabaseName => Database.Identifier;

    ErrorHandlingOptions IEventStore<IDocumentSession, IQuerySession>.ContinuousErrors
        => Options.Projections.Errors;

    ErrorHandlingOptions IEventStore<IDocumentSession, IQuerySession>.RebuildErrors
        => Options.Projections.RebuildErrors;

    ErrorHandlingOptions IEventStore<IDocumentSession, IQuerySession>.ErrorHandlingOptions(ShardExecutionMode mode)
        => mode == ShardExecutionMode.Rebuild ? Options.Projections.RebuildErrors : Options.Projections.Errors;

    /// <summary>
    ///     jasperfx#1256: the daemon builds a projection batch that failed transiently again through this, the same
    ///     pipeline every other Fisher command runs in. Its retry already handles a <c>SQLITE_BUSY</c>,
    ///     <c>SQLITE_LOCKED</c> or <c>SQLITE_PROTOCOL</c> <see cref="Microsoft.Data.Sqlite.SqliteException" />, so a
    ///     batch that lost a race for the write lock is built again instead of pausing the shard. When the retries
    ///     run out, the shard pauses with <c>ShardFailure.IsTransient</c> true. <c>ConfigurePolly</c> and
    ///     <c>ExtendPolly</c> change it here too.
    /// </summary>
    Polly.ResiliencePipeline IEventStore<IDocumentSession, IQuerySession>.ResiliencePipeline
        => Options.ResiliencePipeline;

    IReadOnlyList<AsyncShard<IDocumentSession, IQuerySession>>
        IEventStore<IDocumentSession, IQuerySession>.AllShards() => Options.Projections.AllShards();

    TimeProvider IEventStore<IDocumentSession, IQuerySession>.TimeProvider => EventGraph.TimeProvider;

    AutoCreate IEventStore<IDocumentSession, IQuerySession>.AutoCreateSchemaObjects
        => Options.AutoCreateSchemaObjects;

    /// <summary>
    ///     The identity type the daemon addresses a projected document by.
    /// </summary>
    /// <remarks>
    ///     The stream identity primitive rather than the aggregate's own id type — this answers "what
    ///     does a shard slice by", not "what does the generated dispatcher key on". See
    ///     <see cref="Storage.AggregateIdentity" /> for the other question, which has a different answer
    ///     for a strong-typed id.
    /// </remarks>
    Type IEventStore<IDocumentSession, IQuerySession>.IdentityTypeForProjectedType(Type aggregateType)
        => EventGraph.StreamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);

    /// <summary>
    ///     Every database this store owns, so store-agnostic tooling can reach the
    ///     <see cref="IEventDatabase" /> reads without knowing Fisher's types.
    /// </summary>
    /// <remarks>
    ///     One under every tenancy but database-per-tenant (fisher#47), where it is one per tenant —
    ///     which is what makes a monitoring console show a hundred tenants' progress rather than one.
    /// </remarks>
    ValueTask<IReadOnlyList<IEventDatabase>> IEventStore.AllDatabases()
        => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(Tenancy.AllDatabases().Cast<IEventDatabase>().ToList());

    /// <summary>
    ///     The one database holding a tenant's events, so a caller waiting on or querying a single
    ///     tenant reaches that tenant's file rather than every file (fisher#437).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         JasperFx's default answers only for a single-database store, so under database-per-tenant
    ///         it said null and Bobcat's <c>AfterAsyncDaemonsCatchUpAsync(tenantId)</c> and Wolverine's
    ///         correlation-id query fell back to <see cref="IEventStore.AllDatabases" />. Under conjoined
    ///         tenancy every tenant answers with the one database, as before.
    ///     </para>
    ///     <para>
    ///         <b>A lookup, never a provisioning.</b> It resolves through
    ///         <see cref="ITenancy.ExistingDatabaseFor" />, not <see cref="ITenancy.DatabaseFor" />, for
    ///         the reason fisher#390 gave: under the directory convention <c>DatabaseFor</c> answers for
    ///         any id and its first connection creates and migrates the file. A tenant the tenancy does
    ///         not know, or has suspended, is null, which the contract reads as "fall back".
    ///     </para>
    /// </remarks>
    ValueTask<IEventDatabase?> IEventStore.FindDatabaseForTenantAsync(string tenantId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        try
        {
            return ValueTask.FromResult<IEventDatabase?>(Tenancy.ExistingDatabaseFor(tenantId));
        }
        // The shared base type rather than Fisher's own, so a custom ITenancy refusing with it is read
        // the same way. DisabledTenantException derives from it, so a suspended tenant lands here too.
        catch (JasperFx.MultiTenancy.UnknownTenantIdException)
        {
            return ValueTask.FromResult<IEventDatabase?>(null);
        }
    }

    // ---- sessions and loaders ----

    /// <summary>
    ///     A session on the database a shard is running against.
    /// </summary>
    /// <remarks>
    ///     <b>The <see cref="IEventDatabase" /> parameter carries the answer now (fisher#57), where for
    ///     a long time it was ignored on the grounds that a Fisher store was one file.</b> Under
    ///     database-per-tenant it is not, and ignoring it here is precisely what would have read one
    ///     tenant's events and written every tenant's documents from them. Every member of this
    ///     interface taking one now resolves through <see cref="DatabaseFrom" />.
    /// </remarks>
    IDocumentSession IEventStore<IDocumentSession, IQuerySession>.OpenSession(IEventDatabase database)
        => OpenSessionOn(DatabaseFrom(database));

    /// <inheritdoc cref="IEventStore{TOperations,TQuerySession}.OpenSession(IEventDatabase)" />
    IDocumentSession IEventStore<IDocumentSession, IQuerySession>.OpenSession(IEventDatabase database,
        string tenantId) => OpenSessionOn(DatabaseFrom(database), tenantId);

    /// <summary>
    ///     The <see cref="FisherDatabase" /> behind an <see cref="IEventDatabase" /> the daemon hands
    ///     back.
    /// </summary>
    /// <remarks>
    ///     Always one of this store's own — the daemon only ever passes back a database it was given by
    ///     <see cref="IEventStore.AllDatabases" /> or by the detector. A null falls back to
    ///     <see cref="Database" /> rather than throwing, because JasperFx has paths that pass none and
    ///     the default database is the right answer for every store that is not database-per-tenant.
    /// </remarks>
    private FisherDatabase DatabaseFrom(IEventDatabase? database)
        => database as FisherDatabase ?? Database;

    /// <summary>
    ///     Build the loader one shard pages its events through.
    /// </summary>
    /// <remarks>
    ///     The bare <see cref="FisherEventLoader" /> is wrapped in JasperFx's
    ///     <see cref="ResilientEventLoader" />, which supplies both the retry around
    ///     <see cref="StoreOptions.ResiliencePipeline" /> and the load metrics the daemon reports. That
    ///     is why the loader itself does neither.
    /// </remarks>
    IEventLoader IEventStore<IDocumentSession, IQuerySession>.BuildEventLoader(IEventDatabase database,
        ILogger loggerFactory, EventFilterable filtering, AsyncOptions shardOptions)
    {
        var target = DatabaseFrom(database);

        return new ResilientEventLoader(Options.ResiliencePipeline,
            new FisherEventLoader(target, Options, filtering), target);
    }

    /// <summary>
    ///     Open one transaction's worth of projection work.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The range's progress is recorded into the batch immediately, so it commits in the same
    ///         transaction as whatever the projection goes on to write. See
    ///         <see cref="FisherProjectionBatch" /> for why splitting those is not an option.
    ///     </para>
    ///     <para>
    ///         <b>This is also the natural key lookup's replay path</b> (fisher#206), and it is here
    ///         rather than inside the batch because here is where the range's events are. The lookup is
    ///         maintained by an inline projection on the append side; a replay appends no streams, so
    ///         without this hook a natural key could never be backfilled onto a stream that already
    ///         existed and a rebuild could never repopulate the table. Marten's equivalent hangs off the
    ///         same call for the same reason.
    ///     </para>
    ///     <para>
    ///         <b>Every page of every shard, not only a rebuild.</b> A rebuild is what an operator
    ///         reaches for to backfill, but a fresh async shard catching up from zero does the same job
    ///         and there is no reason to make the two behave differently. The writes go onto the batch's
    ///         own session, so they commit with the shard's progression row rather than in a transaction
    ///         of their own.
    ///     </para>
    /// </remarks>
    async ValueTask<IProjectionBatch<IDocumentSession, IQuerySession>>
        IEventStore<IDocumentSession, IQuerySession>.StartProjectionBatchAsync(EventRange range,
            IEventDatabase database, ShardExecutionMode mode, AsyncOptions projectionOptions,
            CancellationToken token)
    {
        var batch = new FisherProjectionBatch(this, EventGraph, DatabaseFrom(database), mode);
        await batch.RecordProgress(range).ConfigureAwait(false);

        var naturalKeys = Options.Projections.NaturalKeyProjection;

        if (naturalKeys.HasAny && range.Events is { Count: > 0 })
        {
            // Grouped by tenant, because a session is opened per tenant and an event's own tenant is
            // what its lookup row has to be written under — the same rule the append path follows by
            // reading stream.TenantId rather than the session's.
            foreach (var byTenant in range.Events.GroupBy(x => x.TenantId ?? StorageConstants.DefaultTenantId))
            {
                naturalKeys.Replay(batch.SessionForTenant(byTenant.Key), byTenant.ToList());
            }
        }

        return batch;
    }

    // ---- per-identity rebuild (fisher#629, jasperfx#1201) ----

    /// <summary>
    ///     Fisher implements the per-identity rebuild seams: the re-fold loader below,
    ///     <see cref="Projections.FisherProjectionStorage{TDoc,TId}" />'s <c>HardDeleteById</c>, and a projection
    ///     batch that records progression for an empty range <c>(C, C]</c>.
    /// </summary>
    /// <remarks>
    ///     The empty range needs nothing of its own. <see cref="Storage.ShardProgressionOperation" />'s guarded
    ///     upsert writes <c>last_seq_id = C where last_seq_id = C</c>, which matches and returns its row, so the
    ///     floor check (fisher#402) passes and an idle shard's progression does not move. A batch with no
    ///     session of its own still writes it, through the session <see cref="FisherProjectionBatch" /> opens
    ///     for that case.
    /// </remarks>
    bool IEventStore<IDocumentSession, IQuerySession>.SupportsIdentityRebuild => true;

    /// <summary>
    ///     One stream's events for a per-identity re-fold, read with the daemon loader's rules. See
    ///     <see cref="FisherIdentityRebuildLoader" />.
    /// </summary>
    Task<IReadOnlyList<IEvent>> IEventStore<IDocumentSession, IQuerySession>.LoadEventsForIdentityRebuildAsync(
        IEventDatabase database, IdentityRebuildEventRequest request, CancellationToken token)
    {
        var loader = new FisherIdentityRebuildLoader(DatabaseFrom(database), Options);

        return Options.ResiliencePipeline.ExecuteAsync(
            async ct => await loader.LoadAsync(request, ct).ConfigureAwait(false), token).AsTask();
    }

    // ---- parked identities and identity event sources (fisher#652, marten#6003) ----

    /// <summary>
    ///     Fisher parks a failing projection identity: <c>fi_parked_identities</c>, written and deleted in the
    ///     projection batch's transaction, and the reads on <see cref="Storage.FisherDatabase" />.
    /// </summary>
    bool IEventStore<IDocumentSession, IQuerySession>.SupportsParkedIdentities => true;

    /// <summary>
    ///     Every identity source: the stream, a DCB tag table, a projection's slice index, and a scan.
    /// </summary>
    bool IEventStore<IDocumentSession, IQuerySession>.SupportsIdentityEventSource(IdentityEventSource source)
        => source is IdentityEventSource.Stream or IdentityEventSource.Tag or IdentityEventSource.SliceIndex
            or IdentityEventSource.Scan;

    /// <summary>
    ///     One identity's events from one source, read with the daemon loader's rules. See
    ///     <see cref="FisherIdentityRebuildLoader" />.
    /// </summary>
    Task<IReadOnlyList<IEvent>> IEventStore<IDocumentSession, IQuerySession>.LoadEventsForIdentityAsync(
        IEventDatabase database, IdentityEventLoadRequest request, CancellationToken token)
    {
        var loader = new FisherIdentityRebuildLoader(DatabaseFrom(database), Options);

        return Options.ResiliencePipeline.ExecuteAsync(
            async ct => (IReadOnlyList<IEvent>)await loader.LoadAsync(request, ct).ConfigureAwait(false), token)
            .AsTask();
    }

    // ---- progression bookkeeping ----

    /// <summary>
    ///     Reset a subscription's progress to a floor, or clear it outright.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A null or zero floor deletes every progression row the subscription owns rather than
    ///         writing a zero, because a missing row and a row at zero mean the same thing to the daemon,
    ///         and the deletion also sweeps up shard rows the current configuration no longer names.
    ///     </para>
    ///     <para>
    ///         A subscription owns one row per shard (<c>Name:ShardKey</c>), so the delete matches on a
    ///         <c>like</c> prefix — the shape Marten and Polecat both use. Note that <c>_</c> is a
    ///         single-character wildcard to SQL's <c>LIKE</c>: a subscription named <c>tally</c> and one
    ///         named <c>tallyX</c> are distinct, but a projection name containing <c>_</c> would match
    ///         loosely. That is the same trap the document cleaner sidesteps by filtering in C#; here the
    ///         set being matched is one small table of the store's own shard names rather than every
    ///         table in the file.
    ///     </para>
    /// </remarks>
    async Task IEventStore<IDocumentSession, IQuerySession>.RewindSubscriptionProgressAsync(IEventDatabase database,
        string subscriptionName, CancellationToken token, long? sequenceFloor)
    {
        var target = DatabaseFrom(database);

        if (sequenceFloor is null or 0)
        {
            await DeleteProgressionRowsAsync(target, subscriptionName, token).ConfigureAwait(false);
        }
        else
        {
            await WriteProgressionRowAsync(target, subscriptionName, sequenceFloor.Value, token).ConfigureAwait(false);
        }

        // fisher#652: parks above the floor go (the shard parks them again when it gets there), and so do the slice
        // index rows above it, which the shard writes again
        await target.DeleteParkedAndSliceIndexAboveAsync(subscriptionName, sequenceFloor ?? 0, token)
            .ConfigureAwait(false);
    }

    async Task IEventStore<IDocumentSession, IQuerySession>.RewindAgentProgressAsync(IEventDatabase database,
        string shardName, CancellationToken token, long sequenceFloor)
    {
        var target = DatabaseFrom(database);
        await WriteProgressionRowAsync(target, shardName, sequenceFloor, token).ConfigureAwait(false);
        await target.DeleteParkedAndSliceIndexAboveAsync(shardName, sequenceFloor, token).ConfigureAwait(false);
    }

    Task IEventStore<IDocumentSession, IQuerySession>.DeleteProjectionProgressAsync(IEventDatabase database,
        string subscriptionName, CancellationToken token)
        => DeleteProgressionRowsAsync(DatabaseFrom(database), subscriptionName, token);

    /// <summary>
    ///     Drop a projection's progress <em>and</em> the documents it published, which is what a rebuild
    ///     starts from.
    /// </summary>
    /// <remarks>
    ///     Both halves run in one transaction. A teardown that deleted the progression and then failed
    ///     before clearing the documents would leave a projection that replays from zero on top of rows
    ///     it already wrote — the exact double-application a rebuild exists to avoid.
    /// </remarks>
    async Task IEventStore<IDocumentSession, IQuerySession>.TeardownExistingProjectionStateAsync(
        IEventDatabase database, string subscriptionName, CancellationToken token)
    {
        var target = DatabaseFrom(database);

        // fisher#109 (jasperfx#684): asked before any progression row is deleted, because the answer reads them
        var kept = await KeptCompositeMembersAsync(subscriptionName, database, token).ConfigureAwait(false);
        var tables = TablesTornDownFor(subscriptionName, kept);

        // Outside the resilience pipeline below, so a retried SQLITE_BUSY does not warn twice about
        // one rebuild -- the same reason every other once-per-unit-of-work step sits outside it.
        WarnAboutTablesSharedWithAnotherProjection(subscriptionName, tables);

        await Options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await target.OpenConnectionAsync(ct).ConfigureAwait(false);

            // fisher#208. The third writer, and the one whose wait an operator is most likely to be
            // watching in the moment — a rebuild's teardown blocks behind live traffic, and the
            // holder tag is what keeps that spike off the session series.
            var waitedFrom = Options.OpenTelemetry.StartWriteLockWait();

            await using var transaction = (Microsoft.Data.Sqlite.SqliteTransaction)await connection
                .BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct).ConfigureAwait(false);

            Options.OpenTelemetry.RecordWriteLockWait(
                waitedFrom, Services.OpenTelemetryOptions.RebuildHolder);

            // A composite's members keep progression rows of their own, and they are rebuilt with it,
            // so they are cleared with it too. Before fisher#402 a leftover member row was simply
            // overwritten when the replay reached it; the progression write is now guarded on the
            // floor it started from, so a member row left at the old ceiling fails the replay's first
            // batch as out of order.
            //
            // fisher#109: a kept member's row is the position the replay skips it to, so it stays. The
            // exclusion is by prefix, matching the delete, so no other name's prefix can reach a kept row.
            var keptNames = kept.Select(x => x.Name).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var name in ProgressionNamesClearedBy(subscriptionName).Except(keptNames, StringComparer.Ordinal))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;

                var sql = new System.Text.StringBuilder(
                    $"delete from {EventGraph.ProgressionTableName} where name like @name");
                command.Parameters.AddWithValue("@name", name + "%");
                for (var i = 0; i < keptNames.Length; i++)
                {
                    sql.Append($" and name not like @kept{i}");
                    command.Parameters.AddWithValue($"@kept{i}", keptNames[i] + "%");
                }

                command.CommandText = sql.ToString();
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // A projection's document table is created on first write, so on a first-ever rebuild it may
            // not exist yet. The existence test has to happen here rather than as a predicate on the
            // delete: SQLite resolves table names when it prepares the statement, so a `where exists
            // (select ... from sqlite_master ...)` guard would still fail before it ever ran.
            var existing = await ReadExistingTableNamesAsync(connection, transaction, ct).ConfigureAwait(false);

            foreach (var table in tables.Where(existing.Contains))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"delete from {Weasel.Sqlite.SchemaUtils.QuoteName(table)}";
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // fisher#652: a rebuild re-folds every identity, so nothing stays parked, and it writes the slice index
            // again from its start
            await target.DeleteParkedAndSliceIndexAboveAsync(connection, transaction, subscriptionName, null, ct)
                .ConfigureAwait(false);

            Diagnostics.DaemonTrace.Record("teardown.commit", subscriptionName, tables.Count);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);

        Diagnostics.DaemonTrace.Record("teardown.done", subscriptionName);
    }

    /// <summary>
    ///     fisher#109 (jasperfx#684): the members of the composite named <paramref name="subscriptionName" />
    ///     that a rebuild leaves standing. Empty unless it is a composite with <c>KeepUnchangedMembers</c> on.
    ///     Then JasperFx leaves out of <c>MembersToTearDownAsync</c> each member whose own progression row is
    ///     ahead of the composite's: it kept its version through a bump of the composite's, and the replay
    ///     skips it up to that row, so its documents and its row have to stay exactly as they are.
    /// </summary>
    /// <remarks>
    ///     Fisher runs a composite under its store-global shard name only, so the composite's own row is the
    ///     default <c>MembersToTearDownAsync</c> compares against.
    /// </remarks>
    private async Task<IReadOnlyList<IProjectionSource<IDocumentSession, IQuerySession>>> KeptCompositeMembersAsync(
        string subscriptionName, IEventDatabase database, CancellationToken token)
    {
        if (!Options.Projections.TryFindProjection(subscriptionName, out var source)
            || source is not JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentSession, IQuerySession>
                composite
            || !composite.KeepUnchangedMembers)
        {
            return [];
        }

        var tornDown = await composite.MembersToTearDownAsync(database, token: token).ConfigureAwait(false);
        return composite.AllProjections().Except(tornDown).ToList();
    }

    /// <summary>
    ///     The tables a rebuild of <paramref name="subscriptionName" /> clears: everything it publishes, less
    ///     what only its <paramref name="kept" /> members publish (fisher#109).
    /// </summary>
    /// <remarks>
    ///     A composite's <c>PublishedTypes()</c> fans out to every member, kept or not, so a kept member's
    ///     tables are taken back out of it. A table a torn-down member also publishes is still cleared, and so
    ///     is one the composite's own options declare for teardown unless a kept member publishes it.
    /// </remarks>
    private IReadOnlyList<string> TablesTornDownFor(string subscriptionName,
        IReadOnlyList<IProjectionSource<IDocumentSession, IQuerySession>> kept)
    {
        var tables = PublishedTableNamesFor(subscriptionName);
        if (kept.Count == 0)
        {
            return tables;
        }

        Options.Projections.TryFindProjection(subscriptionName, out var source);
        var composite = (JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentSession, IQuerySession>)source!;

        var tornDownTables = composite.AllProjections().Except(kept)
            .SelectMany(PublishedTableNamesFor)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var keptTables = kept.SelectMany(PublishedTableNamesFor)
            .Where(x => !tornDownTables.Contains(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return tables.Where(x => !keptTables.Contains(x)).ToList();
    }

    /// <summary>
    ///     The progression row names a rebuild of <paramref name="subscriptionName" /> clears: its own, and
    ///     every member's if it is a composite (fisher#402).
    /// </summary>
    /// <remarks>
    ///     The members come from <c>CompositeProjection.ConstituentShardNames</c> (jasperfx#1080), the one
    ///     spelling of a member's shard identity the execution also uses — which also reaches the members
    ///     of a nested composite, where <c>AllProjections()</c> stopped one level down.
    /// </remarks>
    private IEnumerable<string> ProgressionNamesClearedBy(string subscriptionName)
    {
        yield return subscriptionName;

        var source = Options.Projections.All.FirstOrDefault(x => x.Name == subscriptionName);
        if (source is JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentSession, IQuerySession> composite)
        {
            foreach (var name in composite.ConstituentShardNames().Select(x => x.Name).Distinct(StringComparer.Ordinal))
            {
                yield return name;
            }
        }
    }

    /// <summary>
    ///     Warn when a rebuild is about to clear a table another registered projection also writes to
    ///     (fisher#122).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Teardown deletes <em>the whole of</em> every table the named projection publishes into,
    ///         and then the rebuild replays only that projection. So when two projections publish the
    ///         same document type they share one <c>fi_doc_*</c> table, and rebuilding either wipes
    ///         both — the rebuilt one is correct and the other's rows are simply gone until it too is
    ///         rebuilt. Nothing errors, the rebuild reports success, and the damage is to a read model
    ///         nobody is looking at.
    ///     </para>
    ///     <para>
    ///         <b>This is a warning and not a refusal, deliberately.</b> Sharing a published type is
    ///         legal and sometimes intended — it is only rebuilding that costs anything, and a store
    ///         that never rebuilds runs this configuration perfectly well. Refusing would break it;
    ///         saying nothing is what cost the reporter a debugging session.
    ///     </para>
    ///     <para>
    ///         <b>The message sends the operator to a rewind, not to a second rebuild, and that
    ///         correction came out of writing the test.</b> fisher#122 and its reporter both assumed
    ///         "rebuild them together" was the remedy. There is no such operation — every
    ///         <c>RebuildProjectionAsync</c> overload names one projection — so "together" means one
    ///         after the other, and the second teardown clears the shared table again and discards what
    ///         the first rebuild wrote. Only the projection rebuilt last keeps its rows.
    ///         <c>RewindSubscriptionAsync</c> is what actually works, because it replays onto the rows
    ///         that are there instead of clearing first.
    ///         <c>shared_published_table_rebuild.rebuilding_each_in_turn_still_leaves_one_of_them_empty</c>
    ///         pins the wrong advice as wrong.
    ///     </para>
    ///     <para>
    ///         <b>And it is at rebuild time rather than at registration.</b> A registration-time warning
    ///         fires on every boot about something that only matters when somebody rebuilds. Here the
    ///         operator is present, the information is actionable, and the other projections can be
    ///         named.
    ///     </para>
    ///     <para>
    ///         <b>Marten behaves identically</b>, so this is not a Fisher divergence and the semantics
    ///         are unchanged. What is added is that the store now says so.
    ///     </para>
    /// </remarks>
    private void WarnAboutTablesSharedWithAnotherProjection(string subscriptionName, IReadOnlyList<string> tables)
    {
        if (tables.Count == 0)
        {
            return;
        }

        var mine = new HashSet<string>(tables, StringComparer.OrdinalIgnoreCase);

        // Grouped by table rather than by projection, because the table is the thing being cleared and
        // one projection may share more than one of them.
        var shared = new SortedDictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var other in Options.Projections.All)
        {
            if (other.Name == subscriptionName)
            {
                continue;
            }

            foreach (var table in PublishedTableNamesFor(other).Where(mine.Contains))
            {
                if (!shared.TryGetValue(table, out var names))
                {
                    shared[table] = names = new SortedSet<string>(StringComparer.Ordinal);
                }

                names.Add(other.Name);
            }
        }

        if (shared.Count == 0)
        {
            return;
        }

        var detail = string.Join("; ",
            shared.Select(pair => $"{pair.Key} is also published by {string.Join(", ", pair.Value)}"));

        _daemonLogger.LogWarning(
            "Rebuilding projection {Projection} will clear {TableCount} table(s) that another registered "
            + "projection also publishes into: {Detail}. Teardown deletes the whole table and the rebuild "
            + "replays only {Projection}, so the other projection(s) will be left with no rows. Rebuilding "
            + "them afterwards does NOT fix it -- each rebuild clears the shared table again, so only the "
            + "one rebuilt last keeps its rows. Rewind them instead: "
            + "daemon.RewindSubscriptionAsync(name, token, sequenceFloor: 0) replays a projection onto the "
            + "rows that are there rather than clearing first.",
            subscriptionName, shared.Count, detail, subscriptionName);
    }

    /// <summary>
    ///     The unquoted tables a projection publishes into.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Normally that means one document table per published type the schema has mapped. A
    ///         flat-table projection publishes no types at all — its rows are not documents — so it names
    ///         its table directly through JasperFx's <c>IPublishesTables</c>; without that a rebuild would
    ///         replay onto the rows the previous run left behind.
    ///     </para>
    ///     <para>
    ///         fisher#811: <see cref="DeclaredTableNamesFor" /> reads that declaration wherever it can be
    ///         made, not only on the source itself.
    ///     </para>
    /// </remarks>
    private IReadOnlyList<string> PublishedTableNamesFor(string subscriptionName)
        => Options.Projections.TryFindProjection(subscriptionName, out var source)
            ? PublishedTableNamesFor(source!)
            : [];

    private IReadOnlyList<string> PublishedTableNamesFor(
        IProjectionSource<IDocumentSession, IQuerySession> source)
    {
        var tables = source.PublishedTypes()
            .Where(Options.Schema.HasMappingFor)
            .Select(x => Options.Schema.MappingFor(x).TableName.Name)
            .ToList();

        // A type stored outside Fisher (fisher#50) is deliberately not mapped, so the sweep above
        // cannot see it — the same gap IPublishesTables closes for a flat table, reached from the other
        // direction. Without this a rebuild replays onto the rows the previous run left behind.
        tables.AddRange(source.PublishedTypes()
            .Select(Options.Projections.StorageProviders.TableNameFor)
            .Where(x => x is not null)
            .Select(x => x!));

        tables.AddRange(DeclaredTableNamesFor(source));

        return tables.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    ///     The tables a projection names outright rather than through a document type (fisher#811).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Three places, and the teardown used to read only the first, against a Fisher-internal copy of
    ///         the interface:
    ///     </para>
    ///     <list type="bullet">
    ///         <item>
    ///             <description>
    ///                 The source itself implementing <see cref="JasperFx.Events.Projections.IPublishesTables" />,
    ///                 which is a <see cref="Projections.Flattened.FlatTableProjection" />.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 A <see cref="DeleteTableData" /> clean-up on its options. A wrapper is not the projection it
    ///                 wraps, so JasperFx's <c>ProjectionWrapper</c> and <c>CompositeProjectionSource</c> record a
    ///                 bare projection's <c>IPublishesTables</c> there instead; so does
    ///                 <c>DeleteDataInTableOnTeardown</c>, which Fisher silently ignored until now.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 A composite's members, at any depth. A composite's <c>PublishedTypes()</c> fans out to its
    ///                 members, which is why document tables were already found; table names have no such
    ///                 fan-out, so a flat table inside a composite was replayed onto.
    ///             </description>
    ///         </item>
    ///     </list>
    /// </remarks>
    private static IEnumerable<string> DeclaredTableNamesFor(IProjectionSource<IDocumentSession, IQuerySession> source)
    {
        if (source is JasperFx.Events.Projections.IPublishesTables publisher)
        {
            foreach (var table in publisher.PublishedTableNames())
            {
                yield return table;
            }
        }

        foreach (var cleanUp in source.Options.CleanUps.OfType<DeleteTableData>())
        {
            yield return cleanUp.TableIdentifier;
        }

        if (source is JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentSession, IQuerySession> composite)
        {
            foreach (var table in composite.AllProjections().SelectMany(DeclaredTableNamesFor))
            {
                yield return table;
            }
        }
    }

    private static async Task<HashSet<string>> ReadExistingTableNamesAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select name from sqlite_master where type = 'table'";

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task DeleteProgressionRowsAsync(FisherDatabase database, string subscriptionName,
        CancellationToken token)
    {
        await Options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"delete from {EventGraph.ProgressionTableName} where name like @name";
            command.Parameters.AddWithValue("@name", subscriptionName + "%");
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private async Task WriteProgressionRowAsync(FisherDatabase database, string shardIdentity, long sequence,
        CancellationToken token)
    {
        await Options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   insert into {EventGraph.ProgressionTableName} (name, last_seq_id, last_updated)
                                   values (@name, @seq, {SqliteTimestamp.NowExpression})
                                   on conflict (name) do update
                                     set last_seq_id = excluded.last_seq_id,
                                         last_updated = excluded.last_updated;
                                   """;
            command.Parameters.AddWithValue("@name", shardIdentity);
            command.Parameters.AddWithValue("@seq", sequence);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    // ---- building the daemon ----

    /// <summary>
    ///     Build a projection daemon over this store's database.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <paramref name="tenantIdOrDatabaseIdentifier" /> is accepted and ignored under every
    ///         tenancy but database-per-tenant, where there is one database and nothing to resolve
    ///         against. <b>Under database-per-tenant it names which tenant's file this daemon projects</b>
    ///         (fisher#57), and defaults to the default tenant's — so a store spanning several tenants
    ///         wants <see cref="BuildProjectionDaemonsAsync" />, or <c>AddAsyncDaemon</c>, which hosts one
    ///         per database.
    ///     </para>
    ///     <para>
    ///         <b>A daemon is per database, and shard names did not have to change</b>, which fisher#57
    ///         expected they would. <c>fi_event_progression</c> lives in each tenant's own file, so every
    ///         database already has its own high-water mark and its own progress row per shard — two
    ///         tenants running the same projection are two daemons writing the same shard name to two
    ///         different tables, and nothing collides. Making shard identity (projection, tenant) would
    ///         have been a second key for a distinction the file boundary already draws.
    ///     </para>
    ///     <para>
    ///         <strong>WAL is checked here rather than assumed.</strong> The daemon reads while
    ///         application sessions write, which under SQLite's default rollback journal serializes the
    ///         two — the daemon would block behind every writer and every writer behind the daemon. WAL
    ///         is on by default through <see cref="Weasel.Sqlite.SqlitePragmaSettings.Default" />, but a
    ///         consumer replacing <see cref="StoreOptions.PragmaSettings" /> can turn it off, and the
    ///         resulting stall looks like a slow projection rather than a misconfiguration. Warning at
    ///         start is where a human is actually looking.
    ///     </para>
    /// </remarks>
    public async ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(
        string? tenantIdOrDatabaseIdentifier = null, ILogger? logger = null)
    {
        logger ??= DefaultDaemonLogger();

        var target = tenantIdOrDatabaseIdentifier is null
            ? Database
            : DaemonDatabaseFor(tenantIdOrDatabaseIdentifier);

        return await BuildDaemonForAsync(target, logger).ConfigureAwait(false);
    }

    /// <summary>
    ///     The database a daemon is built for: <paramref name="tenantIdOrDatabaseIdentifier" /> as a tenant id
    ///     first, then as a database's <c>Identifier</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         fisher#698, the Fisher side of polecat#1152. JasperFx's <c>projections rebuild/run</c> resolves
    ///         <c>-t {tenant}</c> to the database whose descriptor lists the tenant, and <c>-d</c> to a database
    ///         by identifier, then hands this method the <em>identifier</em>. A file with one tenant is identified
    ///         by that tenant's id, so reading the value as a tenant id worked for it; a file several tenants share
    ///         is identified as <c>"a+b"</c> (see <see cref="SeparateDatabaseTenancy" />), which no tenant is
    ///         called, and the rebuild failed behind JasperFx's bare "Errors detected". Marten's
    ///         <c>FindOrCreateDatabase</c> takes either, which is what the parameter's name promises.
    ///     </para>
    ///     <para>
    ///         The identifier is looked up among the databases this store already holds, case-insensitively, as
    ///         the command's own <c>-d</c> match is, so that lookup registers and provisions nothing. A value
    ///         that is neither is refused with the tenancy's own exception, as before.
    ///     </para>
    /// </remarks>
    private FisherDatabase DaemonDatabaseFor(string tenantIdOrDatabaseIdentifier)
    {
        try
        {
            return Tenancy.DatabaseFor(tenantIdOrDatabaseIdentifier);
        }
        catch (UnknownTenantException)
        {
            var byIdentifier = Tenancy.AllDatabases().FirstOrDefault(x =>
                string.Equals(x.Identifier, tenantIdOrDatabaseIdentifier, StringComparison.OrdinalIgnoreCase));

            if (byIdentifier is not null) return byIdentifier;

            throw;
        }
    }

    /// <summary>
    ///     One daemon per database this store spans (fisher#57).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         One under every tenancy but database-per-tenant, where it is one per tenant file. This is
    ///         what <c>AddAsyncDaemon</c> hosts, and what a consumer building a daemon by hand should
    ///         reach for if the store is database-per-tenant — the single-daemon overload projects one
    ///         file and says nothing about the others.
    ///     </para>
    ///     <para>
    ///         <b>N daemons over N files do not contend</b>, which is the same property that makes stage
    ///         1 a performance feature: each writes to its own file and therefore holds its own write
    ///         lock. Under conjoined tenancy the same N projections would queue behind one.
    ///     </para>
    /// </remarks>
    public async ValueTask<IReadOnlyList<IProjectionDaemon>> BuildProjectionDaemonsAsync(ILogger? logger = null)
    {
        logger ??= DefaultDaemonLogger();

        // Tenants that appeared since the store was built are found here rather than assumed absent
        // (fisher#58); a no-op under every other tenancy.
        await RefreshTenantsAsync().ConfigureAwait(false);

        var daemons = new List<IProjectionDaemon>();

        foreach (var database in Tenancy.AllDatabases())
        {
            daemons.Add(await BuildDaemonForAsync(database, logger).ConfigureAwait(false));
        }

        return daemons;
    }

    /// <summary>
    ///     The logger the most recently built daemon was given, so a rebuild has somewhere to warn.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Stashed rather than passed, because the seam has no parameter for it.</b>
    ///         <c>TeardownExistingProjectionStateAsync</c> is on <see cref="IEventStore{T,TQ}" />, which
    ///         is JasperFx's interface and takes an <see cref="IEventDatabase" /> and a name. A rebuild
    ///         only ever reaches teardown through a daemon, and a daemon is only ever built through
    ///         <see cref="BuildDaemonForAsync" />, so this is set on every path that can reach the
    ///         warning.
    ///     </para>
    ///     <para>
    ///         Under database-per-tenant several daemons are built and the last logger wins. That is
    ///         harmless here: <c>AddAsyncDaemon</c> hands every one of them the same logger, and a
    ///         consumer building daemons by hand with different ones still gets the warning — on one of
    ///         its own loggers rather than on none.
    ///     </para>
    /// </remarks>
    private volatile ILogger _daemonLogger = NullLogger.Instance;

    private async ValueTask<IProjectionDaemon> BuildDaemonForAsync(FisherDatabase database, ILogger logger)
    {
        _daemonLogger = logger;

        // Per database, because the journal mode is a property of the file. A store with one tenant
        // configured without WAL is exactly the case the warning exists for, and warning once for the
        // store would miss it.
        WarnIfJournalModeIsNotWal(database, logger);
        LogProjectionIdentityAccess(logger);

        await database.EnsureStorageExistsAsync(typeof(IEvent), CancellationToken.None).ConfigureAwait(false);

        return new FisherProjectionDaemon(this, database, logger,
            new FisherHighWaterDetector(database, EventGraph));
    }

    /// <summary>
    ///     The daemon Wolverine-managed projection distribution builds, one per database it runs agents for.
    /// </summary>
    /// <remarks>
    ///     JasperFx's seam has no logger parameter, so the daemon logs through
    ///     <see cref="DefaultDaemonLogger" />, the host's logger when <c>AddFisher</c> registered the store
    ///     (fisher#658).
    /// </remarks>
    ValueTask<IProjectionDaemon> IEventStore.BuildProjectionDaemonAsync(DatabaseId id)
        => BuildProjectionDaemonAsync(id.Name);

    /// <summary>
    ///     The logger a daemon gets when its caller passes none: one from the host's
    ///     <see cref="ILoggerFactory" /> when the store came from <c>AddFisher</c>, otherwise
    ///     <see cref="NullLogger" />. Marten does the same from its <c>StoreOptions.LogFactory</c>.
    /// </summary>
    internal ILogger DefaultDaemonLogger()
        => (ILogger?)Options.LogFactory?.CreateLogger<FisherProjectionDaemon>() ?? NullLogger.Instance;

    /// <summary>
    ///     fisher#652 / marten#6003: say once per daemon how each async projection treats a failing identity, so
    ///     an operator can see why one pauses and what to change. The reason names the rule that keeps a
    ///     multi-stream projection from parking.
    /// </summary>
    private void LogProjectionIdentityAccess(ILogger logger)
    {
        if (!logger.IsEnabled(LogLevel.Information)) return;

        var parking = Options.Projections.Errors.ApplyErrors == ProjectionErrorAction.Park;

        foreach (var projection in Options.Projections.All.OfType<ProjectionBase>()
                     .Where(x => x.Lifecycle == ProjectionLifecycle.Async))
        {
            var access = projection is IHasIdentityAccess identified
                ? identified.IdentityAccess
                : IdentityAccess.NotSupported("Event projections, flat tables and subscriptions don't park.");

            var behaviour = !parking
                ? Options.Projections.Errors.ApplyErrors.ToString().ToLowerInvariant() + "s"
                : access.CanPark
                    ? "parks"
                    : "pauses";

            logger.LogInformation(
                "Projection {Projection} {Behaviour} on an apply error (identity access {IdentityAccess}): {Reason}",
                projection.Name, behaviour, access.Class, access.Reason);
        }
    }

    private void WarnIfJournalModeIsNotWal(FisherDatabase database, ILogger logger)
    {
        var journalMode = Options.PragmaSettings.JournalMode;

        if (journalMode != Weasel.Sqlite.JournalMode.WAL)
        {
            logger.LogWarning(
                "The Fisher async projection daemon is starting against database {Database} whose journal "
                + "mode is {JournalMode} rather than WAL. Without WAL, SQLite blocks readers while a writer "
                + "holds the database, so the daemon and every application session will serialize against "
                + "each other. Set StoreOptions.PragmaSettings.JournalMode to Wal.",
                database.Identifier, journalMode);
        }
    }

    /// <summary>
    ///     Drive one subscription over one range of events (fisher#21).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Resolved by <c>SubscriptionExecution&lt;T&gt;</c> through a soft <c>storage as
    ///         ISubscriptionRunner&lt;T&gt;</c> cast, which is why a store without this fails when a
    ///         subscription is registered rather than at compile time — and why subscriptions read as
    ///         absent rather than broken until now.
    ///     </para>
    ///     <para>
    ///         <b>The subscription's session is the batch's, so its writes commit in the same
    ///         transaction as the progression row.</b> That is what makes a subscription persisting
    ///         through Fisher exactly-once: it cannot advance past a range whose writes were rolled
    ///         back, and it cannot commit writes for a range it will replay. Work outside this
    ///         database is at-least-once and nothing can change that.
    ///     </para>
    ///     <para>
    ///         <b>The post-commit listener runs after <c>ExecuteAsync</c> returns, deliberately
    ///         outside the resilience pipeline.</b> A retried <c>SQLITE_BUSY</c> re-executes the whole
    ///         batch delegate, so a listener invoked inside it would fire twice for a transaction that
    ///         had already committed — the same property fisher#4 established for the message outbox
    ///         and fisher#12 for the batch's own input.
    ///     </para>
    ///     <para>
    ///         <b>And on a token the drain does not cancel (fisher#434).</b> Since jasperfx#953 a
    ///         stopping subscription cancels <paramref name="token" /> when <c>StopAndDrainTimeout</c>
    ///         expires, and that can land after the commit. Handed the cancelled token, a listener that
    ///         honours it — an HTTP call, a publish — gives up, and nothing ever asks again: the
    ///         progression row committed with the range, so the next owner of the shard starts after it.
    ///         The write is durable, so the listener is owed its run. The drain stays bounded regardless,
    ///         because it waits on its own timeout rather than on this method.
    ///         <c>subscription_drain_cancellation</c> pins both halves.
    ///     </para>
    /// </remarks>
    async Task ISubscriptionRunner<Subscriptions.ISubscription>.ExecuteAsync(
        Subscriptions.ISubscription subscription, IEventDatabase database, EventRange range,
        ShardExecutionMode mode, CancellationToken token)
    {
        await using var batch = new FisherProjectionBatch(this, EventGraph, DatabaseFrom(database), mode);

        await batch.RecordProgress(range).ConfigureAwait(false);

        // SessionForTenant both opens the session and enrols it in the batch, so the subscription's
        // own writes flush into the batch's transaction alongside the progression row.
        var session = batch.SessionForTenant(JasperFx.StorageConstants.DefaultTenantId);

        var listener = await subscription
            .ProcessEventsAsync(range, range.Agent, session, token).ConfigureAwait(false);

        await batch.ExecuteAsync(token).ConfigureAwait(false);

        if (listener is not null and not NullDaemonChangeListener)
        {
            // Committed: see the remarks for why this is no longer the drain's to cancel.
            await listener.AfterCommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
