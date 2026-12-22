using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Compliance;

/*
 * fisher#790: the capability flags and seams JasperFx 3.35.0 and 3.36.0 added to the event store compliance fixture
 * (jasperfx#1466-#1478, #1482, #1488, #1493). A flag left false says why, in the comment beside it.
 */
public partial class FisherComplianceFixture
{
    private DocumentStore? _impatientStore;

    /// <summary>
    ///     Replayed at the end of <see cref="ConfigureStore" />: the fixture axes, the shared fast daemon timings
    ///     (jasperfx#1478) and the event skipping the suites can ask for.
    /// </summary>
    private void ApplyJfx335Options(StoreOptions options, ComplianceStoreConfig config)
    {
        if (config.AppendMode is { } mode && mode != EventAppendMode.Quick)
        {
            throw new NotSupportedException($"Fisher only has the quick append mode, not {mode}");
        }

        if (config.TagStorage == ComplianceTagStorage.HStore)
        {
            throw new NotSupportedException("Fisher keeps DCB tags in tag tables only");
        }

        if (config.TenantPartitionedEvents)
        {
            throw new NotSupportedException("Fisher has no tenant-partitioned event storage");
        }

        if (config.EnableEventSkipping)
        {
            throw new NotSupportedException("Fisher has no event skipping");
        }

        // Extended progression is on by default in Fisher 2, so EnableExtendedProgressionTracking needs nothing.
        // The daemon reads its settings from Projections (a DaemonSettings), not from StoreOptions.DaemonSettings,
        // which only carries MaxConcurrentRebuildsPerDatabase.
        UseComplianceDaemonTimings(options.Projections);
    }

    private static void ApplyHostedDaemonTimings(DaemonSettings settings, ComplianceCoordinatorHostOptions hostOptions)
    {
        ComplianceDaemonTimings.Apply(settings);
        if (hostOptions.FastCoordinatorLoop)
        {
            ComplianceDaemonTimings.ApplyCoordinatorTimings(settings);
        }
    }

    // ------------------------------------------------------------------ jasperfx#1467 / #1468: the fixture axes

    /// <summary>
    ///     False, a divergence rather than a gap: Fisher appends with direct INSERTs only (QuickAppend), so there is no
    ///     rich append mode to run the suites under.
    /// </summary>
    public override bool SupportsRichAppendMode => false;

    /// <summary>
    ///     Quick is the only append mode Fisher has, so every enrolment already runs under it, and no QuickAppend-axis
    ///     copy of a suite is enrolled.
    /// </summary>
    public override bool SupportsQuickAppendMode => true;

    /// <summary>
    ///     False, a divergence: HStore tag storage is a PostgreSQL column type. Fisher's DCB tags always live in their
    ///     own tag tables.
    /// </summary>
    public override bool SupportsHStoreTagStorage => false;

    /// <summary>
    ///     False, a gap: Fisher has no <c>Events.UseTenantPartitionedEvents</c>. A tenant that needs its own event
    ///     sequence gets its own file under database-per-tenant instead.
    /// </summary>
    public override bool SupportsTenantPartitionedEvents => false;

    // ------------------------------------------------------------------ jasperfx#1472: the DCB half

    /// <summary>
    ///     fisher#788 (jasperfx#1454, marten#6362). <c>AggregateIdentity</c> asks
    ///     <c>BoundaryAggregates.IsBoundaryAggregate</c> whether a DCB fetch's aggregate is a boundary aggregate, so one
    ///     the source generator inferred from its use (no <c>[BoundaryAggregate]</c>) is fetched by its
    ///     <c>string</c>-keyed evolver.
    /// </summary>
    public override bool SupportsInferredBoundaryAggregates => true;

    /// <summary>
    ///     <c>IBatchedQuery.QueryByTags</c> and <c>AggregateByTags&lt;T&gt;</c>, which the compliance batch forwards to.
    /// </summary>
    public override bool SupportsBatchedTagQueries => true;

    /// <summary>
    ///     <c>Events.RegisterTagType&lt;TTag, TInner&gt;(unwrapper, tableSuffix)</c>, the trim and AOT safe registration.
    /// </summary>
    public override bool SupportsExplicitTagTypeRegistration => true;

    // ------------------------------------------------------------------ jasperfx#1472: the new event suites

    /// <summary>
    ///     False, a gap: Fisher has no public way to give an event type a stored name of your choosing (Marten's
    ///     <c>Events.MapEventType</c>). Every event type is stored under the name <c>EventGraph</c> derives from it.
    /// </summary>
    public override bool SupportsEventTypeAliases => false;

    /// <summary>
    ///     False, a gap: Fisher has no event skipping (Marten's <c>MarkEventsAsSkipped</c> and
    ///     <c>EnableEventSkippingInProjectionsOrSubscriptions</c>), so fi_events has no skipped flag to set.
    /// </summary>
    public override bool SupportsEventSkipping => false;

    // ------------------------------------------------------------------ jasperfx#1472: the extended event suites

    /// <summary>
    ///     <c>IDocumentSession.SetHeader</c>, which every event the session appends afterwards carries when
    ///     <c>Events.EnableHeaders</c> is on.
    /// </summary>
    public override bool SupportsSessionHeaders => true;

    public override void SetSessionHeader(IDocumentSession session, string key, object value)
        => session.SetHeader(key, value);

    /// <summary>
    ///     False, a divergence: Fisher appends with QuickAppend only, which takes every event's timestamp from the
    ///     database (<c>strftime('%Y-%m-%dT%H:%M:%fZ','now')</c>), so a supplied <c>IEvent.Timestamp</c> is not kept.
    /// </summary>
    public override bool SupportsEventTimestampOverrides => false;

    /// <summary>
    ///     <see cref="QueryRawEventsAsync" /> runs the predicate through <c>Events.QueryEventsAsync</c>, over the same
    ///     member parser <c>AssignTagWhere</c> uses.
    /// </summary>
    public override bool SupportsRawEventPredicates => true;

    // ------------------------------------------------------------------ jasperfx#1488: database per tenant

    /// <summary>
    ///     <c>Advanced.QueryAcrossAllDatabasesAsync</c>, the overload that hands each query its database.
    /// </summary>
    public override bool SupportsQueryAcrossAllDatabases => true;

    public override Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<JasperFx.Events.Documents.IDocumentReadOperations, string, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism, string[]? tenantIds, CancellationToken token)
    {
        Func<IQuerySession, Fisher.Storage.FisherDatabase, CancellationToken, Task<IReadOnlyList<T>>> adapted =
            (session, database, ct) => query(session, database.Identifier, ct);

        return tenantIds == null
            ? Store.Advanced.QueryAcrossAllDatabasesAsync(adapted, maxParallelism, token)
            : Store.Advanced.QueryAcrossAllDatabasesAsync(adapted, maxParallelism, token, tenantIds);
    }

    // ------------------------------------------------------------------ jasperfx#1469: failure categories

    /// <summary>
    ///     Both the event type name and the .NET type name go, so neither lookup can resolve the row.
    /// </summary>
    public override bool SupportsUnknownEventTypes => true;

    public override async Task MakeEventTypeUnknownAsync(long sequence)
    {
        await using var connection = new SqliteConnection(_database!.ConnectionString);
        await connection.OpenAsync(Cancellation).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"update {Store.Options.EventGraph.EventsTableName} set type = 'compliance_unknown', "
            + "dotnet_type = 'Compliance.Unknown, Compliance.Nowhere' where seq_id = @seq";
        command.Parameters.AddWithValue("@seq", sequence);

        var updated = await command.ExecuteNonQueryAsync(Cancellation).ConfigureAwait(false);
        if (updated != 1)
        {
            throw new InvalidOperationException($"No stored event has sequence {sequence}.");
        }
    }

    /// <summary>
    ///     <c>FetchForExclusiveWriting</c> and <c>AppendExclusive</c> hold the file's write lock to the commit
    ///     (fisher#689), and a writer that cannot get it in time gets <c>StreamLockedException</c>.
    /// </summary>
    public override bool SupportsStreamLocking => true;

    /// <summary>
    ///     A session on a second store over the same file, configured like the fixture's own, whose connections give
    ///     up on the write lock within a second: <c>Default Timeout=1</c> bounds the wait at <c>BEGIN IMMEDIATE</c>, a
    ///     250 ms busy timeout bounds the statements, and no Polly retry stretches either (the shape of
    ///     <c>exclusive_writing.a_writer_that_cannot_get_the_lock_in_time_gets_a_stream_locked_exception</c>).
    ///     <see cref="SessionOptions.Timeout" /> alone does not bound the wait at <c>BEGIN IMMEDIATE</c>.
    /// </summary>
    public override IDocumentSession OpenSessionThatGivesUpOnLocksQuickly()
    {
        _impatientStore ??= DocumentStore.For(options =>
        {
            ConfigureStore(options, CurrentConfig
                    ?? throw new InvalidOperationException("ConfigureAsync must run before a session is opened."),
                new SqliteConnectionStringBuilder(_database!.ConnectionString) { DefaultTimeout = 1 }.ToString());
            options.PragmaSettings.BusyTimeout = 250;
            options.ConfigurePolly(_ => { });
        });

        return _impatientStore.LightweightSession();
    }

    private async Task DisposeImpatientStoreAsync()
    {
        if (_impatientStore is not null)
        {
            await _impatientStore.DisposeAsync().ConfigureAwait(false);
            _impatientStore = null;
        }
    }

    // ------------------------------------------------------------------ jasperfx#1470 / #1482 / #1493: the daemon

    /// <summary>
    ///     Extended progression is on by default in Fisher 2, and the progression reads hydrate its telemetry and
    ///     failure columns.
    /// </summary>
    public override bool SupportsExtendedProgression => true;

    /// <summary>
    ///     The operation a projection batch queues for its progression (<c>ShardProgressionOperation</c>): an upsert
    ///     guarded by the floor, which fails with <c>ProgressionProgressOutOfOrderException</c> when the row is not at it.
    /// </summary>
    public override async Task CommitProjectionProgressAsync(ShardName shard, long floor, long ceiling,
        CancellationToken token)
    {
        var events = Store.Options.EventGraph;

        await using var session = Store.LightweightSession();
        AsFisherSession(session).QueueOperation(new Fisher.Events.Storage.ShardProgressionOperation(
            events.ProgressionTableName, shard.Identity, floor, ceiling, events.EnableExtendedProgressionTracking));
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     <c>PreviewHighWaterAdvanceAsync</c> and <c>AdvanceHighWaterMarkToLatestAsync</c> (fisher#470).
    /// </summary>
    public override bool SupportsHighWaterAdvance => true;

    public override async Task DeleteStreamEventRowsAsync(Guid streamId, CancellationToken token)
    {
        await using var connection = new SqliteConnection(_database!.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"delete from {Store.Options.EventGraph.EventsTableName} where stream_id = @id";
        command.Parameters.AddWithValue("@id", streamId.ToString());
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public override async Task WriteHighWaterMarkAsync(long mark, CancellationToken token)
    {
        await using var connection = new SqliteConnection(_database!.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            insert into {Store.Options.EventGraph.ProgressionTableName} (name, last_seq_id, last_updated)
            values (@name, @mark, {Fisher.Storage.SqliteTimestamp.NowExpression})
            on conflict(name) do update set last_seq_id = @mark, last_updated = {Fisher.Storage.SqliteTimestamp.NowExpression}
            """;
        command.Parameters.AddWithValue("@name", ShardState.HighWaterMark);
        command.Parameters.AddWithValue("@mark", mark);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     A session reports <c>LastAppendedPosition</c> after its commit.
    /// </summary>
    public override bool SupportsReadYourWrites => true;

    /// <summary>
    ///     The daemon builds a projection batch again through the store's resilience pipeline (jasperfx#1256), which
    ///     retries a <c>SQLITE_BUSY</c>, <c>SQLITE_LOCKED</c> or <c>SQLITE_PROTOCOL</c> <see cref="SqliteException" />.
    /// </summary>
    public override bool SupportsTransientBatchRetry => true;

    public override Exception CreateTransientBatchBuildException()
        => new SqliteException("database is locked (the compliance suite's transient failure)", 5);

    /// <summary>The default pipeline's five retries (<c>FisherResilienceDefaults</c>).</summary>
    public override int DaemonBatchRetryAttempts => 5;

    /// <summary>
    ///     A real <see cref="SqliteException" /> for a column that does not exist (<c>SQLITE_ERROR</c>), which the
    ///     daemon must not retry, raised by running the statement.
    /// </summary>
    public override bool SupportsPermanentDatabaseErrors => true;

    public override Exception CreatePermanentDatabaseException()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "select no_such_column from sqlite_master";
        try
        {
            command.ExecuteNonQuery();
        }
        catch (SqliteException e)
        {
            return e;
        }

        throw new InvalidOperationException("Expected SQLite to refuse a column that does not exist");
    }

    /// <summary>
    ///     <c>AddAsyncDaemon(Disabled)</c> and <c>AddAsyncDaemon(ExternallyManaged)</c> register no coordinator.
    /// </summary>
    public override bool SupportsCoordinatorHostDaemonModes => true;

    /// <summary>
    ///     False, a divergence: <c>AddAsyncDaemon(DaemonMode.HotCold)</c> is refused (fisher#20). Leadership failover
    ///     means several nodes sharing one database, and a Fisher store is a file.
    /// </summary>
    public override bool SupportsHotColdCoordinatorHosts => false;

    /// <summary>
    ///     marten#5056's twin: a repeated <c>AddAsyncDaemon</c> registers one coordinator per store.
    /// </summary>
    public override bool SupportsRepeatedDaemonRegistration => true;

    /// <summary>
    ///     The ancillary store gets the suite's configuration, and the host opens sessions on it.
    /// </summary>
    public override bool SupportsAncillaryCoordinatorSessions => true;

    /// <summary>
    ///     False, a gap: Fisher's coordinator (<c>FisherDaemonHostedService</c>) does not derive from JasperFx's
    ///     <c>ProjectionCoordinatorBase</c> and runs no health check, so nothing restarts a paused shard on its own.
    /// </summary>
    public override bool SupportsCoordinatorPausedShardRestart => false;

    /// <summary>
    ///     The registrar replays <c>ComplianceSubscription.StartsFromPresent</c> onto
    ///     <c>Options.SubscribeFromPresent()</c>.
    /// </summary>
    public override bool SupportsSubscriptionStartFromPresent => true;
}
