using Fisher.AspNetCore.Daemon;
using Fisher.Events;
using Fisher.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fisher.Tests.Compliance;

/// <summary>
///     Fisher's implementation of the cross-store event sourcing compliance seam, closing it over
///     Fisher's <c>IDocumentSession</c> / <c>IQuerySession</c> pair.
/// </summary>
/// <remarks>
///     <para>
///         Members Fisher cannot honour yet throw rather than returning something plausible. The
///         fixture is abstract in every member, so a suite that never calls one is unaffected — which
///         is what lets Fisher enroll suite by suite instead of waiting for the whole surface.
///     </para>
///     <para>
///         Isolation is per fixture instance, and xUnit builds one per test: each gets its own
///         throwaway SQLite file. That is the SQLite analogue of Polecat's per-test schema name —
///         <c>ComplianceStoreConfig.SchemaName</c> still flows through to
///         <c>StoreOptions.DatabaseSchemaName</c>, where it folds into the table prefix.
///     </para>
/// </remarks>
public partial class FisherComplianceFixture : EventStoreComplianceFixture<IDocumentSession, IQuerySession>
{
    private TemporaryDatabase? _database;
    private DocumentStore? _store;

    /// <summary>
    ///     One throwaway file per <em>logical</em> database name a suite asked for (jasperfx#810), kept
    ///     across reconfigurations exactly as <see cref="_database" /> is.
    /// </summary>
    /// <remarks>
    ///     Keyed by the logical name rather than by tenant, which is what makes the sharded arm
    ///     expressible: two tenants naming one logical database get one file, and the suite's whole
    ///     gap-2 question — does a tenant-scoped read filter by tenant as well as picking the file —
    ///     only exists because they do.
    /// </remarks>
    private readonly Dictionary<string, TemporaryDatabase> _tenantDatabases =
        new(StringComparer.OrdinalIgnoreCase);

    private DocumentStore Store => _store
        ?? throw new InvalidOperationException("The compliance store has not been configured yet.");

    protected override async Task BuildStoreAsync(ComplianceStoreConfig config)
    {
        await DisposeStoreAsync().ConfigureAwait(false);

        // ⚠️ ONE file per fixture, kept across reconfigurations — not one per ConfigureAsync.
        //
        // A suite that reconfigures mid-test and expects to READ WHAT THE PREVIOUS CONFIGURATION
        // WROTE cannot work otherwise, and UpcastingCompliance is built entirely on that shape: it
        // writes rows through a "legacy" store that has never heard of the transformation, then hands
        // the schema to the upcasting store to read back. That is the honest reproduction of the
        // migration story, and against a fresh file per call it reads an empty database — six facts
        // failing with "should have single item but had 0", which is what found this (fisher#191).
        //
        // Both siblings get this for free: one server, and the schema name is the isolation. Fisher's
        // isolation is the FIXTURE — xUnit builds one per test — and the schema name folds into the
        // table prefix, so two configurations naming different schemas still cannot see each other
        // inside one file. Every suite that changes something structural (stream identity, conjoined
        // tenancy) already changes SchemaName with it, which is what makes sharing the file safe:
        // reconfiguring within one schema name only ever adds event types and projections.
        _database ??= TemporaryDatabase.Create(config.SchemaName ?? "compliance");

        foreach (var name in config.TenantDatabases.Values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_tenantDatabases.ContainsKey(name))
            {
                _tenantDatabases[name] = TemporaryDatabase.Create(name);
            }
        }

        _store = DocumentStore.For(options => ConfigureStore(options, config, _database.ConnectionString));

        // Fisher applies schema changes explicitly, as Polecat does, rather than lazily on first use.
        await Store.ApplyAllConfiguredChangesToDatabaseAsync(Cancellation).ConfigureAwait(false);
    }

    /// <summary>
    ///     The store options for <paramref name="config" /> over <paramref name="connectionString" />, factored out of
    ///     <see cref="BuildStoreAsync" /> so a second store over the same file (jasperfx#1469's
    ///     <see cref="OpenSessionThatGivesUpOnLocksQuickly" />) is configured exactly like the first.
    /// </summary>
    private void ConfigureStore(StoreOptions options, ComplianceStoreConfig config, string connectionString)
    {
        options.ConnectionString = connectionString;
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.DatabaseSchemaName = (config.SchemaName ?? "compliance").ToLowerInvariant();

        // jasperfx#810 — a store backed by more than one database. Fisher's is the cheapest
        // database-per-tenant of the three stores, because a tenant is a FILE: provisioning one is
        // a file plus a migration rather than a CREATE DATABASE, which is what makes the arms
        // runnable here with no infrastructure at all.
        //
        // The store-level ConnectionString above stays set and is ignored under this tenancy —
        // there is no store-level file. Leaving it assigned rather than conditionally skipping it
        // keeps one construction path.
        if (config.TenantDatabases.Count > 0)
        {
            options.MultiTenantedDatabases(databases =>
            {
                foreach (var (tenantId, name) in config.TenantDatabases)
                {
                    databases.AddTenant(tenantId, _tenantDatabases[name].ConnectionString);
                }
            });
        }

        if (config.StreamIdentity.HasValue)
        {
            options.Events.StreamIdentity = config.StreamIdentity.Value;
        }

        // The suites turn each metadata column on through the config below and expect the rest
        // off, which was Fisher 1's default. Fisher 2.0 turns all four on (fisher#621).
        options.Events.EnableCorrelationId = false;
        options.Events.EnableCausationId = false;
        options.Events.EnableUserName = false;
        options.Events.EnableHeaders = false;

        if (config.EnableCorrelationTracking)
        {
            options.Events.EnableCorrelationId = true;
            options.Events.EnableCausationId = true;
        }

        // Opt-in like correlation, and a schema decision the same way: user_name only exists on
        // fi_events when this was on when the schema was built (jasperfx#737 — the event query
        // suite filters on the column).
        if (config.EnableUserNameTracking)
        {
            options.Events.EnableUserName = true;
        }

        if (config.EnableHeaders)
        {
            options.Events.EnableHeaders = true;
        }

        // marten#5887: the DCB append condition facts race saves against each other. Fisher
        // serializes writers rather than deadlocking, but a retry that commits hides any failure
        // just as well, so the facts that ask for no retries get none.
        if (config.DisableWriteRetries)
        {
            options.ConfigurePolly(_ => { });
        }

        // Conjoined event tenancy is a schema decision, not a runtime one — StreamsTable and
        // EventsTable read TenancyStyle when they build their columns and their primary key — so
        // it has to be set before ApplyAllConfiguredChangesToDatabaseAsync below.
        if (config.ConjoinedEventTenancy)
        {
            options.Events.TenancyStyle = JasperFx.MultiTenancy.TenancyStyle.Conjoined;

            // jasperfx#898 / marten#5343: conjoined EVENTS are not enough once the configuration
            // also registers a snapshot. A snapshot document keyed on the stream id alone holds one
            // row for a stream id that two tenants both wrote, so the second tenant's projection
            // OVERWRITES the first tenant's snapshot -- no error appending, no error reading, and
            // both tenants then read a document describing the other one's stream. Marten refuses
            // to build such a store ("Tenancy storage style mismatch"); Fisher has no such guard
            // yet (fisher#335, which predicted this fact would be the one to go red and asks
            // whether the answer is a refusal or auto-marking the snapshot document), so until it
            // decides, this line is what a Fisher application configuring conjoined events has to
            // write for itself — Marten's fixture writes the same one, for the same reason
            // (marten#5343).
            //
            // Every conjoined suite before 2.75.0 registered no projection, which is why the
            // pairing had never arisen: inline_and_async_snapshots_of_a_shared_stream_id_stay_isolated_per_tenant
            // is the fact that needs it, and it fails on the INLINE read without this.
            options.Policies.AllDocumentsAreMultiTenanted();
        }

        // jasperfx#1534 (fisher#814): every document conjoined, for one query over every tenant in every database
        if (config.AllDocumentsConjoined)
        {
            options.Policies.AllDocumentsAreMultiTenanted();
        }

        if (config.MaxConcurrentRebuildsPerDatabase.HasValue)
        {
            options.DaemonSettings.MaxConcurrentRebuildsPerDatabase =
                config.MaxConcurrentRebuildsPerDatabase.Value;
        }

        // The suite describes this as "folded into the connection string by the fixture", which is
        // what Marten and Polecat do with Npgsql's / SqlClient's Max Pool Size keyword.
        // Microsoft.Data.Sqlite has no such keyword, so Fisher carries the ceiling as a store
        // option — see StoreOptions.MaxPoolSize.
        if (config.MaxPoolSize.HasValue)
        {
            options.MaxPoolSize = config.MaxPoolSize.Value;
        }

        // jasperfx#893. The EVENT-store twin of DocumentComplianceConfig.CommitListeners, which the
        // document fixture has replayed since jasperfx#679 — the slot had to be duplicated upstream
        // because a listener is registered when the store is BUILT and an event-store fixture had no
        // way to install one. Adapted onto Fisher's own listener type and added to the same
        // Listeners collection every other listener uses, so this is the shipped registration route
        // rather than a test-only one.
        //
        // ⚠️ Not optional, and it does not degrade into a skip. A listener that was never registered
        // never fires, which is indistinguishable from a store that reports nothing — so
        // creating_and_deleting_within_one_batch_reports_no_deletion would pass VACUOUSLY on the very
        // bug it exists to catch. Its control assertion (the commit was reported at all) is what
        // turns that into the failure it should be, and that is the assertion that fails without
        // this loop.
        foreach (var listener in config.CommitListeners)
        {
            options.Listeners.Add(listener.AsSessionListener());
        }

        config.ApplyTo(new FisherComplianceRegistrar(options));

        // fisher#790: the JasperFx 3.35/3.36 store configuration (FisherComplianceFixture.Jfx335.cs)
        ApplyJfx335Options(options, config);
    }

    public override IDocumentSession OpenSession() => Store.LightweightSession();

    public override Task SaveChangesAsync(IDocumentSession session, CancellationToken token)
        => session.SaveChangesAsync(token);

    public override IEventStoreOperations EventsFor(IDocumentSession session) => session.Events;

    public override IEventRegistry Registry => Store.Options.EventGraph;

    public override IEventStore EventStore => Store;

    /// <summary>
    ///     Adapts Fisher's own <see cref="Fisher.Batching.IBatchedQuery" /> to the shared shape. The
    ///     methods already match one for one — only the accessor path differs between stores, which is
    ///     what <see cref="IComplianceBatch" /> exists to bridge.
    /// </summary>
    public override IComplianceBatch CreateBatch(IQuerySession session)
        => new FisherComplianceBatch(session.CreateBatchQuery());

    /// <summary>jasperfx#1466: <see cref="FisherComplianceBatch" /> implements the batched aggregate fetches.</summary>
    public override bool SupportsBatchedAggregateFetching => true;

    private sealed class FisherComplianceBatch : IComplianceBatch
    {
        private readonly Fisher.Batching.IBatchedQuery _batch;

        internal FisherComplianceBatch(Fisher.Batching.IBatchedQuery batch) => _batch = batch;

        public Task<bool> EventsExist(EventTagQuery query) => _batch.EventsExist(query);

        public Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query) where T : class
            => _batch.FetchForWritingByTags<T>(query);

        // jasperfx#1466 (fisher#789): the batched rows of the fetch matrix
        public Task<IEventStream<T>> FetchForWriting<T>(Guid id) where T : class
            => _batch.Events.FetchForWriting<T>(id);

        public Task<IEventStream<T>> FetchForWriting<T>(Guid id, long expectedVersion) where T : class
            => _batch.Events.FetchForWriting<T>(id, expectedVersion);

        public Task<IEventStream<T>> FetchForExclusiveWriting<T>(Guid id) where T : class
            => _batch.Events.FetchForExclusiveWriting<T>(id);

        public Task<T?> FetchLatest<T>(Guid id) where T : class => _batch.Events.FetchLatest<T>(id);

        public Task<IEventStream<T>> FetchForWriting<T>(string key) where T : class
            => _batch.Events.FetchForWriting<T>(key);

        public Task<IEventStream<T>> FetchForWriting<T>(string key, long expectedVersion) where T : class
            => _batch.Events.FetchForWriting<T>(key, expectedVersion);

        public Task<IEventStream<T>> FetchForExclusiveWriting<T>(string key) where T : class
            => _batch.Events.FetchForExclusiveWriting<T>(key);

        public Task<T?> FetchLatest<T>(string key) where T : class => _batch.Events.FetchLatest<T>(key);

        // jasperfx#1472: the batched tag reads
        public Task<IReadOnlyList<IEvent>> QueryByTags(EventTagQuery query) => _batch.QueryByTags(query);

        public Task<T?> AggregateByTags<T>(EventTagQuery query) where T : class => _batch.AggregateByTags<T>(query);

        // JasperFx 3.42 (marten#6412, item 6): a document load in the same batch as the tag reads, forwarded to
        // IBatchedQuery.Load<T> for every id type it has an overload for.
        public Task<T?> Load<T>(object id) where T : class => id switch
        {
            Guid guid => _batch.Load<T>(guid),
            string text => _batch.Load<T>(text),
            int number => _batch.Load<T>(number),
            long number => _batch.Load<T>(number),
            DateOnly date => _batch.Load<T>(date),
            _ => throw new ArgumentOutOfRangeException(nameof(id), id,
                "Fisher's batch loads a document by a Guid, string, int, long or DateOnly id")
        };

        public Task Execute(CancellationToken token = default) => _batch.Execute(token);
    }

    public override IEnumerable<Type> AllAggregateTypes() => Store.Options.Projections.AllAggregateTypes();

    public override Task<T?> LoadDocumentAsync<T>(IQuerySession session, object id, CancellationToken token)
        where T : class
        => id switch
        {
            Guid guid => session.LoadAsync<T>(guid, token),
            string key => session.LoadAsync<T>(key, token),
            int number => session.LoadAsync<T>(number, token),
            long number => session.LoadAsync<T>(number, token),
            // fisher#779 (jasperfx#1458): DcbDateOnlyTagCompliance projects one document per raw DateOnly
            DateOnly => session.LoadAsync<T>(id, token),
            // A strong-typed id wrapper: close the two-parameter overload over it. Reflection because
            // the suite hands the id over as object, and its runtime type is the only thing naming TId.
            _ => (Task<T?>)typeof(IQuerySession)
                .GetMethod(nameof(IQuerySession.LoadAsync), 2, [Type.MakeGenericMethodParameter(1), typeof(CancellationToken)])!
                .MakeGenericMethod(typeof(T), id.GetType())
                .Invoke(session, [id, token])!
        };

    public override void StoreDocument<T>(IDocumentSession session, T document) => session.Store(document);

    /// <summary>
    ///     Run a batch data-masking operation against events already stored.
    /// </summary>
    /// <remarks>
    ///     <see cref="JasperFx.Events.Protected.IEventDataMasking" /> is shared, but the entry point that
    ///     hands one out is not — every store spells it on its own <c>Advanced</c> surface, and those
    ///     share no interface. Fisher's is <see cref="AdvancedOperations.ApplyEventDataMaskingAsync" />,
    ///     and the signature already matches the seam member one for one.
    /// </remarks>
    public override Task ApplyEventDataMaskingAsync(
        Action<JasperFx.Events.Protected.IEventDataMasking> configure, CancellationToken token)
        => Store.Advanced.ApplyEventDataMaskingAsync(configure, token);

    public override string? CorrelationIdFor(IDocumentSession session) => AsFisherSession(session).CorrelationId;

    public override string? CausationIdFor(IDocumentSession session) => AsFisherSession(session).CausationId;

    public override void SetCorrelationId(IDocumentSession session, string? correlationId)
        => AsFisherSession(session).CorrelationId = correlationId;

    /// <summary>
    ///     Fisher spells the seam's "user name (last-modified-by)" as
    ///     <see cref="IDocumentOperations.CurrentUserName" /> — one value stamped onto appended events
    ///     when <c>EnableUserName</c> is on and onto documents whose type enabled the column, the same
    ///     one-source-two-destinations shape as the correlation pair above it.
    /// </summary>
    public override void SetUserName(IDocumentSession session, string? userName)
        => session.CurrentUserName = userName;

    /// <summary>
    ///     Wipe event data between tests.
    /// </summary>
    /// <remarks>
    ///     Called before every test by the suite base, so it cannot throw the way the unsupported
    ///     members below do — hence the null guard rather than the <see cref="Store" /> accessor.
    /// </remarks>
    public override async Task CleanEventDataAsync()
    {
        if (_store is null)
        {
            return;
        }

        await Store.Advanced.Clean.DeleteAllEventDataAsync(Cancellation).ConfigureAwait(false);
    }

    /// <summary>
    ///     Fisher derives live aggregators automatically from self-aggregating types, as Polecat does;
    ///     there is no explicit registration call to make.
    /// </summary>
    public override bool SupportsLiveAggregationRegistration => false;

    public override bool SupportsAsyncDaemon => true;

    /// <summary>
    ///     Fisher's masking pass reads through <c>FetchStreamIncludingArchivedAsync</c> /
    ///     <c>QueryEventsIncludingArchivedAsync</c>, so archived events are erased too (jasperfx#1048).
    /// </summary>
    public override bool SupportsMaskingArchivedEvents => true;

    /// <summary>
    ///     Fisher builds a store over more than one database, so the two multi-database explorer arms
    ///     run rather than skip (jasperfx#810 / fisher#252).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         ⚠️ <b>The seam's own documentation says "Fisher is legitimately false — one file, one
    ///         database", and that is out of date.</b> Fisher has had database-per-tenant since
    ///         fisher#47 and runtime tenants since fisher#58; a tenant IS a file, which makes this the
    ///         cheapest multi-database story of the three stores rather than an absent one — a tenant
    ///         costs a file and a migration, where the siblings need a <c>CREATE DATABASE</c>. That
    ///         stale claim is the same one fisher#240 found written into
    ///         <c>DocumentStore.EventStore.cs</c>, one repository over. Reported as jasperfx#831.
    ///     </para>
    ///     <para>
    ///         Saying true commits to both halves — replaying
    ///         <see cref="ComplianceStoreConfig.TenantDatabases" /> in <see cref="BuildStoreAsync" />
    ///         <em>and</em> implementing <see cref="DatabaseForTenantAsync" />. A fixture that says true
    ///         and replays nothing does not skip: every isolation fact passes vacuously against a
    ///         single-database store, which is the shape these arms exist to stop being tested against.
    ///         <c>the_store_is_genuinely_backed_by_more_than_one_database</c> is the suite's own guard
    ///         on that, and it is the fact to read first if this ever goes red.
    ///     </para>
    /// </remarks>
    public override bool SupportsMultipleDatabases => true;

    /// <summary>
    ///     <c>IEventStore.QueryStreamStatesForAllTenants()</c> and <c>StreamState.TenantId</c>
    ///     (jasperfx#1079): <c>fi_streams</c> with no tenant predicate on a store with one database, refused
    ///     by name on one with several.
    /// </summary>
    public override bool SupportsAllTenantStreamStates => true;

    /// <summary>
    ///     The <see cref="IEventDatabase" /> a tenant's data lives in.
    /// </summary>
    /// <remarks>
    ///     Straight through <see cref="ITenancy.DatabaseFor" />, which is the shipped resolution rather
    ///     than a test-only map — and which <b>throws <c>UnknownTenantException</c> for a tenant it does
    ///     not know</b> rather than falling back to the default file. That refusal is the rule every
    ///     tenant-scoped member on this store follows, and the seam's own remarks ask for it: on a
    ///     multi-database store the wrong database is not a degraded answer but a different one.
    /// </remarks>
    public override ValueTask<IEventDatabase> DatabaseForTenantAsync(string tenantId)
        => ValueTask.FromResult<IEventDatabase>(Store.Tenancy.DatabaseFor(tenantId));

    /// <summary>
    ///     jasperfx#1124 — Fisher switches one open session between tenants with
    ///     <c>session.ForTenant(id)</c>, so a single save carries events for several tenants.
    /// </summary>
    public override bool SupportsSessionTenantSwitching => true;

    /// <summary>
    ///     Fisher's session is not an <c>ITenantedQuerySession&lt;TOperations&gt;</c>: its
    ///     <c>ForTenant</c> returns <see cref="ITenantOperations" />, which the session implements as a
    ///     real <c>FisherSession</c> (fisher#33), so the scope is also an <see cref="IDocumentSession" />.
    /// </summary>
    public override IDocumentSession ForTenant(IDocumentSession session, string tenantId)
        => (IDocumentSession)session.ForTenant(tenantId);

    /// <summary>
    ///     jasperfx#1124 — <b>deliberately left off, and it cannot be on.</b> The fact holds one append open
    ///     and then commits a <em>later</em> event on another stream behind it, to prove the high-water
    ///     detector does not step over the gap. SQLite has one writer per file: an open write transaction
    ///     holds the file's write lock, so the "later" commit simply waits for the held one (the
    ///     connection's busy timeout, then <c>StreamLockedException</c>). Measured: with the seam
    ///     implemented over an enlisted session on a <c>BEGIN IMMEDIATE</c>, the fact ran 3 minutes and
    ///     failed on that lock. The state the fact needs — a sequence allocated, uncommitted, below a
    ///     committed one — cannot exist here, which is the same reason <c>FisherHighWaterDetector</c> has
    ///     no gap-skipping (committed sequences below the mark can never appear later).
    ///     <c>high_water_contiguity_audit</c> is the local pin of that property.
    ///     <para>
    ///         Alternatives checked for fisher#519, none of which help: <b>WAL</b> lets readers run beside
    ///         the writer but still admits exactly one writer; <b>DEFERRED</b> versus <c>IMMEDIATE</c> only
    ///         changes when the lock is taken — a deferred transaction takes it at its first write, which
    ///         is the very write the fact needs held; and <b>a second database file</b> would make the held
    ///         row invisible to the store under test, so the daemon could never project it and the fact
    ///         would assert nothing about this store. The sequence has to be allocated by the store's own
    ///         append, and that allocation is under the file's write lock.
    ///     </para>
    /// </summary>
    public override bool SupportsHoldingAnAppendOpen => false;

    private IProjectionDaemon? _daemon;

    /// <summary>
    ///     Start the async projection daemon for the suite's store.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         One daemon per fixture, kept so <see cref="DisposeAsync" /> can stop it — a suite that started
    ///         a second one would leave the first still polling the same file, which on SQLite means two
    ///         writers contending for one lock and a rebuild racing catch-up.
    ///     </para>
    ///     <para>
    ///         <b>The kept daemon is started again every time</b> (fisher#629). The suite's own
    ///         <c>StopDaemonAsync</c> stops every agent and keeps the daemon, so handing it back as it was left
    ///         a "started" daemon with nothing running. <c>IdentityRebuildCompliance</c> is the first suite to
    ///         stop a daemon mid-fact and start it again, and its waits timed out on a stopped shard.
    ///         <c>StartAllAsync</c> skips an agent that is already running, so a daemon that was never stopped
    ///         is unaffected.
    ///     </para>
    /// </remarks>
    public override async Task<IProjectionDaemon> StartDaemonAsync()
    {
        _daemon ??= await Store.BuildProjectionDaemonAsync().ConfigureAwait(false);
        await _daemon.StartAllAsync().ConfigureAwait(false);

        return _daemon;
    }

    public override Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
        => Store.Database.WaitForNonStaleProjectionDataAsync(timeout);

    /// <summary>
    ///     Read every row of a flat-table projection's table.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The suite hands over the unqualified name the projection was declared with, so the
    ///         schema resolution is the same fold <see cref="Fisher.Storage.FisherTableNaming.UserTableName" />
    ///         applies when the projection creates the table — SQLite has no schemas, so "resolving the
    ///         schema" means prepending it to the name.
    ///     </para>
    ///     <para>
    ///         Values come back through <see cref="System.Data.Common.DbDataReader.GetValue" />, which
    ///         yields exactly the five SQLite storage classes — so an INTEGER column arrives as a
    ///         <c>long</c> and the suite's <c>Convert.ToInt32</c> handles the width, as it says it will.
    ///     </para>
    ///     <para>
    ///         <strong>The one conversion is Guid.</strong> SQL Server has <c>uniqueidentifier</c> and
    ///         PostgreSQL has <c>uuid</c>, so on both siblings the provider hands the suite a
    ///         <see cref="Guid" /> and its <c>Equals(row["id"], streamId)</c> matches. SQLite has no such
    ///         type: Fisher stores a Guid as lowercase canonical text everywhere (the
    ///         <c>SqliteGuidIdentification</c> rule), so something has to convert on the way out, and
    ///         doing it here is the same explicit <c>Guid.Parse</c> <c>FisherEventsRowReader</c> does.
    ///         Matching on the canonical rendering rather than <c>Guid.TryParse</c> alone is what keeps
    ///         it from claiming an ordinary string column that merely happens to hold Guid-shaped text
    ///         in some other casing or format.
    ///     </para>
    /// </remarks>
    public override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryTableAsync(
        string tableName, CancellationToken token)
    {
        var physical = Fisher.Storage.FisherTableNaming.UserTableName(
            Store.Options.DatabaseSchemaName, tableName);

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database!.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"select * from {Weasel.Sqlite.SchemaUtils.QuoteName(physical)}";

        var rows = new List<IReadOnlyDictionary<string, object?>>();

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i, token).ConfigureAwait(false)
                    ? null
                    : AsClrValue(reader.GetValue(i));
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <inheritdoc cref="QueryTableAsync" />
    private static object AsClrValue(object raw)
        => raw is string text && Guid.TryParse(text, out var guid) && guid.ToString() == text
            ? guid
            : raw;

    // ------------------------------------------------------------------
    // 2.64.0 (wave 13) — fisher#184
    // ------------------------------------------------------------------

    /// <summary>
    ///     jasperfx#764 — Fisher maintains the natural key lookup and resolves the shared
    ///     <c>FetchForWriting</c> / <c>FetchForExclusiveWriting</c> / <c>FetchLatest</c> triple through
    ///     it (fisher#40).
    /// </summary>
    /// <remarks>
    ///     The gate guards no seam member: the whole natural key surface is already shared, and what
    ///     varies between stores is only whether the storage half exists. Fisher's does, so this is
    ///     true and the suite is a check on it rather than a specification to build against.
    /// </remarks>
    public override bool SupportsNaturalKeys => true;

    /// <summary>
    ///     fisher#679 — a mapped key (<c>[MappedNaturalKey&lt;T&gt;]</c>) resolves through its source
    ///     projection's lookup, which is what <c>MappedNaturalKeyCompliance</c> and the mapped half of
    ///     <c>NaturalKeyRegistrationCompliance</c> assert.
    /// </summary>
    public override bool SupportsMappedNaturalKeys => true;

    /// <summary>
    ///     Fisher's <c>EventOperations.UnArchiveStream(Guid|string)</c> implement the members
    ///     JasperFx lifted onto the shared <see cref="IEventStoreOperations" /> (jasperfx#1186,
    ///     JasperFx/marten#5476), so the archiving suite's unarchive facts run rather than skipping. The
    ///     suite calls them through <c>EventsFor(session)</c>; the fixture hook it used to call is
    ///     obsolete and Fisher no longer overrides it.
    /// </summary>
    public override bool SupportsUnarchiveStream => true;

    /// <summary>
    ///     Fisher's <c>EventOperations.TombstoneStream(Guid|string)</c> implement the members JasperFx
    ///     2.90.0 lifted onto the shared <see cref="IEventStoreOperations" /> (jasperfx#1014), so the
    ///     tombstoning suite runs rather than skipping. Tag rows go first, because the tag tables carry a
    ///     real foreign key to <c>fi_events</c>; see <c>TombstoneStreamOperation</c>.
    /// </summary>
    public override bool SupportsTombstoneStream => true;

    /// <summary>
    ///     jasperfx#763 — Fisher routes a projection's published side effects through
    ///     <c>StoreOptions.Events.MessageOutbox</c>, whose default drops every message.
    /// </summary>
    /// <remarks>
    ///     <c>NulloMessageOutbox</c> being the intended end state rather than a placeholder (fisher#8,
    ///     closed wontfix) is exactly why the suite has to supply its own recorder: every behavioural
    ///     fact about side effects is vacuously true of a store that dropped them on the floor.
    /// </remarks>
    public override bool SupportsMessageOutbox => true;

    /// <summary>
    ///     jasperfx#917 — the composite builder implements <c>Add(ProjectionBase, int)</c>, so the
    ///     async-daemon half of the jasperfx#886 phantom-deletion facts can put its recording projection in
    ///     stage 2 (fisher#362).
    /// </summary>
    public override bool SupportsAddingProjectionsToComposites => true;

    /// <summary>
    ///     jasperfx#684, fisher#109: Fisher's rebuild teardown asks <c>CompositeProjection.MembersToTearDownAsync</c>
    ///     which members to tear down, and leaves a kept member's documents and progression row as they are.
    /// </summary>
    public override bool SupportsKeepingUnchangedCompositeMembers => true;

    /// <summary>
    ///     jasperfx#924 — <c>AllProjectionProgress</c> carries each progression row's own
    ///     <c>last_updated</c> as <c>ShardState.LastUpdated</c> (fisher#363).
    /// </summary>
    /// <remarks>
    ///     The idle-daemon fact is the one with teeth, and Fisher satisfies it through fisher#60's
    ///     liveness re-stamp rather than anything added here: the high-water agent rewrites the row's
    ///     <c>last_updated</c> on an idle cycle, throttled by <c>HighWaterLivenessInterval</c> (five
    ///     seconds), well inside the fact's wait.
    /// </remarks>
    public override bool SupportsProgressionLastUpdated => true;

    /// <summary>
    ///     The before-commit probe reads committed state over a second connection while the first
    ///     session's write transaction is still open, which on SQLite in WAL mode answers immediately
    ///     rather than blocking.
    /// </summary>
    /// <remarks>
    ///     Safe rather than merely believed safe: this is the same probe fisher#4 settled the commit
    ///     hooks' visibility semantics with, and Fisher's own outbox tests have run it over a separate
    ///     connection since. WAL is on by default through <c>SqlitePragmaSettings.Default</c>, which is
    ///     what lets a reader see the last committed snapshot while a writer holds the file's one write
    ///     lock. Without it a probe that blocked until the commit would deadlock against the hook
    ///     holding the commit open — the hazard the flag exists to let a store decline.
    /// </remarks>
    public override bool SupportsCommitVisibilityProbe => true;

    /// <summary>
    ///     jasperfx#768 — the registrar replays <c>ComplianceSubscription.IncludedEventTypes</c> onto
    ///     Fisher's own subscription options, so a declared allow list reaches the daemon.
    /// </summary>
    /// <remarks>
    ///     The filter has to survive a hop nothing shared can make for it: <c>Projections.Subscribe</c>
    ///     wraps a bare <c>ISubscription</c> in <c>SubscriptionWrapper</c> and the daemon reads filters
    ///     off the <em>wrapper</em>. See <see cref="FisherComplianceRegistrar.Subscribe" />.
    /// </remarks>
    public override bool SupportsSubscriptionEventFilters => true;

    /// <summary>
    ///     jasperfx#809 — projection start floors, in <c>fi_projection_floors</c> (fisher#471).
    /// </summary>
    /// <remarks>
    ///     A table of its own rather than a column on the progression row, because a rebuild deletes
    ///     the progression row and the floor has to survive it — and survive
    ///     <c>DeleteAllEventDataAsync</c>, which is what <c>CleanEventDataAsync</c> calls.
    /// </remarks>
    public override bool SupportsProjectionFloors => true;

    /// <summary>
    ///     jasperfx#1215 / #1222: the event-range marks, in <c>fi_event_range_marks</c>, stored like the projection
    ///     floors so they survive <c>DeleteAllEventDataAsync</c>, which is what <c>CleanEventDataAsync</c> calls.
    /// </summary>
    public override bool SupportsEventRangeMarks => true;

    /// <summary>
    ///     jasperfx#1215 / fisher#643: the stored-event rewrite, over the event-range marks. Each page and its
    ///     cursor are read and written in one <c>BEGIN IMMEDIATE</c> transaction.
    /// </summary>
    public override bool SupportsEventRewrites => true;

    /// <summary>
    ///     jasperfx#1150 — <c>FetchFirstEventTimestampsAfterAsync</c>, the age of the oldest event a
    ///     shard has not processed yet.
    /// </summary>
    /// <remarks>
    ///     One statement over <c>json_each</c> for the whole list, each position a seek on the
    ///     <c>(is_archived, seq_id)</c> index the event loader already pages through. See the remarks on
    ///     <c>FisherDatabase.FetchFirstEventTimestampsAfterAsync</c>.
    /// </remarks>
    public override bool SupportsPendingEventAges => true;

    /// <summary>
    ///     jasperfx#1312 / fisher#700 — <c>CountEventsInRangesAsync</c>, the live events in each sequence range.
    /// </summary>
    /// <remarks>
    ///     The pending event ages' shape: one statement over <c>json_each</c> for the whole list, each range a
    ///     count over the <c>(is_archived, seq_id)</c> index. See the remarks on
    ///     <c>FisherDatabase.CountEventsInRangesAsync</c>.
    /// </remarks>
    public override bool SupportsEventRangeCounts => true;

    /// <summary>
    ///     fisher#736 / jasperfx#1359 — <c>AddFisherAsyncDaemonHealthCheck</c> registers the shared
    ///     <see cref="ProjectionLagHealthCheck" />.
    /// </summary>
    public override bool SupportsProjectionLagHealthCheck => true;

    /// <summary>
    ///     fisher#736 / jasperfx#1359 — the registration <c>AddFisherAsyncDaemonHealthCheck</c> itself adds, read back
    ///     from the health check options, so the suite runs exactly what an application registers. Each call is a new
    ///     registration with its own tracker.
    /// </summary>
    public override HealthCheckRegistration ProjectionLagHealthCheckRegistration(
        ProjectionLagHealthCheckSettings settings)
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck(settings.MaxEventLag, settings.MaxSameLagTime);

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single();
    }

    /// <summary>
    ///     fisher#706 / jasperfx#1316 — a failed boundary says where it moved: the first event past what it read (its
    ///     sequence and type, from the same statement that detects the violation) and which of the query's tag values
    ///     the events past it carry, read only on the failure path.
    /// </summary>
    public override bool SupportsDcbConflictDetails => true;

    /// <summary>
    ///     fisher#707 / jasperfx#1318 — <c>EventQuery.IncludeTags</c> and <c>QueryByTagsAsync(query, includeTags)</c>
    ///     read every tag of the returned events back, one statement per tag type keyed on the page's sequences.
    /// </summary>
    public override bool SupportsReadingEventTags => true;

    /// <summary>
    ///     jasperfx#1317 — <c>FetchTagValuesAsync</c>, a keyset range scan over the tag table's <c>(value, seq_id)</c>
    ///     primary key joined to its events for the archived flag and the tenant.
    /// </summary>
    public override bool SupportsTagValueListing => true;

    /// <summary>
    ///     fisher#716 / jasperfx#1343 — <c>opts.Events.TagWith</c> / <c>TagEventsBy</c> are the shared
    ///     <c>EventRegistry</c> rules, applied by <c>EventRegistry.ApplyEventTags</c>, which
    ///     <c>EventGraph.BuildEvent</c> calls for new data and already built events alike.
    /// </summary>
    public override bool SupportsTagRules => true;

    /// <summary>
    ///     fisher#716 / jasperfx#1342 — <c>[DcbTag]</c> members, applied with the explicit tags and the rules in
    ///     <c>EventRegistry.ApplyEventTags</c>.
    /// </summary>
    public override bool SupportsSharedTagSources => true;

    /// <summary>
    ///     fisher#721 / jasperfx#1349 — a strong-typed projection identity is registered as a tag type when the store
    ///     is built (<c>EventRegistry.DiscoverTagTypesFrom</c>, called from <c>DocumentStore</c>'s constructor), so
    ///     it can be queried by that tag without <c>RegisterTagType</c>. <c>Events.AutoDiscoverTagTypes</c> is on by
    ///     default, as in Marten.
    /// </summary>
    public override bool SupportsTagTypeDiscovery => true;

    /// <summary>
    ///     fisher#721 / jasperfx#1350 — a query session's <c>Events</c> is the full <c>EventOperations</c>, so the
    ///     read-only tag queries answer through a plain query session with no Fisher change.
    /// </summary>
    public override bool SupportsTagQueriesThroughQuerySession => true;

    /// <summary>
    ///     fisher#710 / jasperfx#1322 — the store-agnostic single-stream rebuild, forwarding to
    ///     <c>Advanced.RebuildSingleStreamAsync&lt;T&gt;</c> after the contract's refusals.
    /// </summary>
    public override bool SupportsSingleStreamRebuild => true;

    /// <summary>
    ///     jasperfx#1419. Fisher's DCB boundary is the shared <c>EventBoundary&lt;T&gt;</c>, which routes by stream-identity
    ///     tags, and <c>DocumentStore</c> validates them through <c>ProjectionGraph.AssertValidity</c> when it is built.
    /// </summary>
    public override bool SupportsStreamIdentityTags => true;

    /// <summary>
    ///     jasperfx#1420. <c>Fisher.Projections.SingleTagProjection</c> in both identity forms, and <c>Snapshot&lt;T&gt;()</c>
    ///     of an <c>[AggregateByTag]</c> document, top-level and in a composite.
    /// </summary>
    public override bool SupportsSingleTagProjections => true;

    /// <summary>
    ///     fisher#779 (jasperfx#1453). DateOnly DCB tag values in a TEXT tag column holding <c>TagValueCodec</c>'s
    ///     <c>yyyy-MM-dd</c>, read back through <c>TagValueCodec.Parse</c> as the tag type.
    /// </summary>
    public override bool SupportsDateOnlyTags => true;

    /// <summary>
    ///     jasperfx#1451. <c>EventGraph</c> overrides <c>KnownEventTypes()</c> with its own event mappings, so the type of a
    ///     <c>[DcbTag]</c> member on an event registered with <c>AddEventType</c> is registered as a tag type.
    /// </summary>
    public override bool SupportsDcbTagMemberDiscovery => true;

    /// <summary>
    ///     jasperfx#1420. <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c>, which <c>IEventStore.RebuildSingleTagAsync</c>
    ///     forwards to. <c>SupportsIdentityLessTagDocuments</c> stays false, a divergence rather than a gap: every Fisher
    ///     document needs an identity member, so an <c>[AggregateByTag]</c> document is keyed by its own <c>Id</c>, as in
    ///     Marten and Polecat.
    /// </summary>
    public override bool SupportsSingleTagRebuild => true;

    /// <summary>
    ///     fisher#42 — Fisher subclasses JasperFx's projection scenario harness and exposes it on
    ///     <c>Advanced.EventProjectionScenarioAsync</c>.
    /// </summary>
    public override bool SupportsProjectionScenario => true;

    /// <summary>
    ///     fisher#678 / jasperfx#1282 — <c>RegisteredAggregateTypes</c> and <c>FetchAggregateStreamStatsAsync</c>,
    ///     read from <c>fi_streams</c> alone in one command.
    /// </summary>
    public override bool SupportsAggregateStreamStats => true;

    /// <summary>
    ///     fisher#629 / jasperfx#1201 — the per-identity rebuild seams: the store's re-fold loader,
    ///     <c>FisherProjectionStorage.HardDeleteById</c>, and a projection batch that records progression for
    ///     an empty range <c>(C, C]</c>.
    /// </summary>
    public override bool SupportsIdentityRebuild => true;

    /// <summary>
    ///     fisher#629 — the registrar maps a projected document type soft-deleted, through
    ///     <c>Schema.For&lt;T&gt;().SoftDeleted()</c>.
    /// </summary>
    public override bool SupportsSoftDeletedProjectionDocuments => true;

    /// <summary>
    ///     fisher#652 / marten#6003: <c>fi_parked_identities</c>, written and deleted in the projection batch's
    ///     transaction, the parked-identity reads on <c>FisherDatabase</c>, and every identity event source.
    /// </summary>
    public override bool SupportsParkedIdentities => true;

    /// <summary>
    ///     fisher#652: <see cref="MakeEventUnreadableAsync" /> overwrites the stored body with text that isn't JSON,
    ///     which is what a real unreadable event looks like to the loaders.
    /// </summary>
    public override bool SupportsUnreadableEvents => true;

    /// <inheritdoc cref="SupportsUnreadableEvents" />
    public override async Task MakeEventUnreadableAsync(long sequence)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database!.ConnectionString);
        await connection.OpenAsync(Cancellation).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"update {Store.Options.EventGraph.EventsTableName} set data = '{{not json', data_binary = null where seq_id = @seq";
        command.Parameters.AddWithValue("@seq", sequence);

        var updated = await command.ExecuteNonQueryAsync(Cancellation).ConfigureAwait(false);
        if (updated != 1)
        {
            throw new InvalidOperationException($"No stored event has sequence {sequence}.");
        }
    }

    /// <summary>
    ///     Forwards to Fisher's own documented entry point rather than re-implementing the three lines
    ///     behind it.
    /// </summary>
    /// <remarks>
    ///     The suite's remarks make the reason explicit and it is worth repeating here: inlining
    ///     construct-configure-execute would pass the whole suite while the store's advertised entry
    ///     point was missing or wired to the wrong store. The route is under test as much as the
    ///     harness is.
    /// </remarks>
    public override Task RunProjectionScenarioAsync(
        Action<JasperFx.Events.TestSupport.ProjectionScenario<IDocumentSession, IQuerySession>> configure,
        CancellationToken token)
        => Store.Advanced.EventProjectionScenarioAsync(scenario => configure(scenario), token);

    /// <summary>
    ///     Constructs a scenario without running it, for the one fact the run entry point structurally
    ///     cannot reach — that a scenario's steps are consumed by its first run.
    /// </summary>
    /// <remarks>
    ///     <see cref="Fisher.Events.TestSupport.ProjectionScenario" />'s constructor is internal, since a
    ///     scenario only means anything against a store; <c>Fisher.Tests</c> has
    ///     <c>InternalsVisibleTo</c>, so the fixture can reach it where an application could not.
    /// </remarks>
    public override JasperFx.Events.TestSupport.ProjectionScenario<IDocumentSession, IQuerySession>
        CreateProjectionScenario() => new Fisher.Events.TestSupport.ProjectionScenario(Store);

    /// <summary>
    ///     jasperfx#752 — Fisher routes every read path through <c>EventRegistry.Upcasters</c> and
    ///     implements <c>IUpcastPayload</c> over its own row reader and serializer (fisher#191).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The one gate that shipped closed, because the contract was defined ahead of any store
    ///         implementing it. Fisher is the first to flip it.
    ///     </para>
    ///     <para>
    ///         The only part of the contract a store may decline is the raw-JSON accessor, and Fisher
    ///         cannot need to: its <c>data</c> column holds exactly the text System.Text.Json wrote, so
    ///         <c>AsJsonDocument</c> is a parse of a string already in hand. Marten's is optional
    ///         because its serializer is configurable.
    ///     </para>
    /// </remarks>
    public override bool SupportsUpcasting => true;

    /// <summary>
    ///     fisher#37 / polecat#370 — Fisher ships <see cref="Fisher.Batching.FetchStreamStatePlan" /> and
    ///     <see cref="Fisher.Batching.FetchStreamPlan" />, each implementing both the standalone and the
    ///     batched plan interface.
    /// </summary>
    public override bool SupportsStreamQueryPlans => true;

    /// <inheritdoc cref="SupportsStreamQueryPlans" />
    public override Task<StreamState?> FetchStreamStateByPlanAsync(
        IQuerySession session, object streamIdentity, bool batched, CancellationToken token)
    {
        var plan = streamIdentity switch
        {
            Guid streamId => new Fisher.Batching.FetchStreamStatePlan(streamId),
            string streamKey => new Fisher.Batching.FetchStreamStatePlan(streamKey),
            _ => throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                $"Fisher has no stream identity of type {streamIdentity.GetType().FullName}")
        };

        return batched
            ? RunBatchedAsync(session, plan.Fetch, token)
            : plan.Fetch(session, token);
    }

    /// <inheritdoc cref="SupportsStreamQueryPlans" />
    public override Task<IReadOnlyList<IEvent>> FetchStreamByPlanAsync(
        IQuerySession session, object streamIdentity, long version, bool batched, CancellationToken token)
    {
        var plan = streamIdentity switch
        {
            Guid streamId => new Fisher.Batching.FetchStreamPlan(streamId, version),
            string streamKey => new Fisher.Batching.FetchStreamPlan(streamKey, version),
            _ => throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                $"Fisher has no stream identity of type {streamIdentity.GetType().FullName}")
        };

        return batched
            ? RunBatchedAsync(session, plan.Fetch, token)
            : plan.Fetch(session, token);
    }

    /// <summary>
    ///     Run one plan through <see cref="Fisher.Batching.IBatchedQuery" /> — enqueue it, execute the
    ///     batch, then await the item's own task.
    /// </summary>
    /// <remarks>
    ///     The two-step await is the batch's contract rather than ceremony: an item's task is completed
    ///     or faulted by <c>Execute</c>, so awaiting it before executing would hang.
    /// </remarks>
    private static async Task<T> RunBatchedAsync<T>(IQuerySession session,
        Func<Fisher.Batching.IBatchedQuery, Task<T>> enqueue, CancellationToken token)
    {
        var batch = session.CreateBatchQuery();
        var item = enqueue(batch);

        await batch.Execute(token).ConfigureAwait(false);

        return await item.ConfigureAwait(false);
    }

    /// <summary>
    ///     fisher#716 — Fisher's <c>LinqExtensions.HasTag</c> marker, translated by <c>HasTagParser</c> over the
    ///     <c>EventMemberFactory</c> that every event predicate (<c>QueryEventsAsync</c>, <c>AssignTagWhere</c>,
    ///     <c>QueryRawEvents()</c>) already runs through.
    /// </summary>
    /// <remarks>
    ///     Until fisher#716 this was declined on the grounds that Fisher had no event queryable. It had the part that
    ///     carries the weight all along: one predicate over <see cref="IEvent" />, translated by the shared
    ///     <c>WhereClauseParser</c>. The marker only needed a parser that renders the tag sub-select
    ///     <c>QueryByTagsAsync</c> already uses.
    /// </remarks>
    public override bool SupportsHasTagLinqPredicates => true;

    /// <summary>
    ///     fisher#716 — one predicate, one <c>Where()</c>, through the session's own <c>QueryEventsAsync</c>, so the
    ///     session's tenant scopes it as the suite's conjoined fact expects.
    /// </summary>
    public override Task<IReadOnlyList<IEvent>> QueryRawEventsAsync(IQuerySession session,
        System.Linq.Expressions.Expression<Func<IEvent, bool>> filter, CancellationToken token)
        => session.Events.QueryEventsAsync(filter, token);

    /// <inheritdoc cref="SupportsHasTagLinqPredicates" />
    public override System.Linq.Expressions.Expression<Func<IEvent, bool>> HasTagFilter<TTag>(TTag value)
        => e => e.HasTag(value);

    /// <summary>
    ///     Left false for the same structural reason as <see cref="SupportsHasTagLinqPredicates" />:
    ///     <c>AggregateToAsync</c> and <c>AggregateToManyAsync</c> are terminators over
    ///     <c>QueryAllRawEvents()</c>, which Fisher does not have.
    /// </summary>
    /// <remarks>
    ///     Fisher answers the same questions through <c>AggregateStreamAsync</c> and
    ///     <c>AggregateByTagsAsync</c>; what it cannot offer is the cross-stream LINQ query those
    ///     operators terminate.
    /// </remarks>
    public override bool SupportsAggregateToLinqOperators => false;

    /// <summary>
    ///     Fisher has ancillary store registration (<c>AddFisherStore&lt;T&gt;</c>, fisher#46) and its
    ///     daemon registration produces an <see cref="IProjectionCoordinator{T}" /> keyed on the marker.
    /// </summary>
    public override bool SupportsAncillaryCoordinators => true;

    /// <inheritdoc cref="SupportsAncillaryCoordinators" />
    public override IProjectionCoordinator AncillaryCoordinatorFrom(IServiceProvider services)
        => services.GetRequiredService<IProjectionCoordinator<IComplianceAncillaryStore>>();

    /// <summary>
    ///     jasperfx#732 — build and start a host registering Fisher the documented way, so the suite can
    ///     observe whether that registration produces a reachable coordinator.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>This is the suite fisher#138 is the reason for</b>, so the registration here has to be
    ///         exactly what the documentation tells an application to write — <c>AddFisher(...)</c> plus
    ///         <c>AddAsyncDaemon()</c> — rather than anything the fixture could arrange for itself.
    ///     </para>
    ///     <para>
    ///         The hosted store points at the fixture's own throwaway file and folds in the same
    ///         <c>DatabaseSchemaName</c>, which on SQLite <em>is</em> the isolation boundary between two
    ///         logical stores in one file — so the per-test <c>CleanEventDataAsync</c> reaches the hosted
    ///         store's rows too. The schema is applied already, by the fixture's own store; the
    ///         registration still asks for it, because the ancillary store below has a file of its own
    ///         that nothing else has migrated.
    ///     </para>
    ///     <para>
    ///         The ancillary store gets a <em>second</em> file rather than a second schema name in the
    ///         same one. That is the shape fisher#46 exists for and the one that gets two concurrent
    ///         writers out of SQLite, and it also keeps the two daemons off one write lock — two daemons
    ///         over one file is precisely what the same-instance fact next door is guarding against.
    ///     </para>
    /// </remarks>
    protected override Task<IComplianceCoordinatorHost<IDocumentSession>> StartCoordinatorHostAsync(
        ComplianceStoreConfig config, bool includeAncillaryStore)
        => StartCoordinatorHostAsync(config,
            new ComplianceCoordinatorHostOptions { IncludeAncillaryStore = includeAncillaryStore });

    /// <summary>
    ///     jasperfx#1493: the same host, with the daemon mode, the repeated registration and the fast coordinator loop
    ///     <paramref name="hostOptions" /> asks for. See <see cref="SupportsCoordinatorHostDaemonModes" /> and its
    ///     neighbours in FisherComplianceFixture.Jfx335.cs for what Fisher honours.
    /// </summary>
    protected override async Task<IComplianceCoordinatorHost<IDocumentSession>> StartCoordinatorHostAsync(
        ComplianceStoreConfig config, ComplianceCoordinatorHostOptions hostOptions)
    {
        var includeAncillaryStore = hostOptions.IncludeAncillaryStore;
        var schemaName = (config.SchemaName ?? "compliance").ToLowerInvariant();
        var connectionString = _database!.ConnectionString;

        TemporaryDatabase? ancillaryDatabase = includeAncillaryStore
            ? TemporaryDatabase.Create($"{schemaName}-ancillary")
            : null;

        var builder = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                // fisher#814 / jasperfx#1493: the suite's capture provider, beside whatever the host logs to
                if (hostOptions.LoggerProvider is { } provider)
                {
                    logging.AddProvider(provider);
                }
            })
            .ConfigureServices(services =>
            {
                var primary = services.AddFisher(options =>
                    {
                        options.ConnectionString = connectionString;
                        options.AutoCreateSchemaObjects = AutoCreate.All;
                        options.DatabaseSchemaName = schemaName;

                        config.ApplyTo(new FisherComplianceRegistrar(options));
                        ApplyHostedDaemonTimings(options.Projections, hostOptions);
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .AddAsyncDaemon(hostOptions.Mode);

                if (hostOptions.RegisterDaemonTwice)
                {
                    primary.AddAsyncDaemon(hostOptions.Mode);
                }

                if (ancillaryDatabase is not null)
                {
                    var ancillary = services.AddFisherStore<IComplianceAncillaryStore>(options =>
                        {
                            options.ConnectionString = ancillaryDatabase.ConnectionString;
                            options.AutoCreateSchemaObjects = AutoCreate.All;

                            config.ApplyTo(new FisherComplianceRegistrar(options));
                            ApplyHostedDaemonTimings(options.Projections, hostOptions);
                        })
                        .ApplyAllDatabaseChangesOnStartup()
                        .AddAsyncDaemon(hostOptions.Mode);

                    if (hostOptions.RegisterDaemonTwice)
                    {
                        ancillary.AddAsyncDaemon(hostOptions.Mode);
                    }
                }
            });

        var host = await builder.StartAsync(Cancellation).ConfigureAwait(false);

        return new FisherCoordinatorHost(host, ancillaryDatabase, Cancellation);
    }

    /// <inheritdoc cref="StartCoordinatorHostAsync" />
    private sealed class FisherCoordinatorHost : IComplianceCoordinatorHost<IDocumentSession>
    {
        private readonly IHost _host;
        private readonly TemporaryDatabase? _ancillaryDatabase;
        private readonly CancellationToken _token;

        internal FisherCoordinatorHost(IHost host, TemporaryDatabase? ancillaryDatabase, CancellationToken token)
        {
            _host = host;
            _ancillaryDatabase = ancillaryDatabase;
            _token = token;
        }

        public IServiceProvider Services => _host.Services;

        public IDocumentSession OpenSession()
            => _host.Services.GetRequiredService<IDocumentStore>().LightweightSession();

        /// <summary>jasperfx#1493: a session on the hosted ancillary store.</summary>
        public IDocumentSession OpenAncillarySession()
            => _host.Services.GetRequiredService<IComplianceAncillaryStore>().LightweightSession();

        /// <summary>
        ///     The hosted store as <see cref="IEventStore" /> — jasperfx#818's seam member, and the one
        ///     store in the suite set with a genuinely reachable running daemon.
        /// </summary>
        /// <remarks>
        ///     <para>
        ///         <b>The cast is what makes this worth a member at all.</b> Fisher implements
        ///         <see cref="IEventStore" /> <em>explicitly</em> (fisher#45), so it is not on
        ///         <see cref="IDocumentStore" /> and a consumer reaches it by casting — which is also why
        ///         a generic suite cannot resolve it out of <see cref="Services" />: no store registers
        ///         itself under the shared interface, each registers its own <c>IDocumentStore</c>.
        ///     </para>
        ///     <para>
        ///         Resolved through the container rather than closed over the fixture's own store on
        ///         purpose: the fixture's is built by hand and has no coordinator, which is exactly the
        ///         case <c>ShardStatusState.Unknown</c> describes, so answering with it would make the
        ///         daemon-visible half of the contract untestable.
        ///     </para>
        /// </remarks>
        public IEventStore EventStore => (IEventStore)_host.Services.GetRequiredService<IDocumentStore>();

        /// <remarks>
        ///     <c>IHost.Dispose</c> alone does not call <c>StopAsync</c>, so an abandoned host would
        ///     leave its daemon polling the fixture's file into the next test — two writers on one file,
        ///     which on SQLite is the difference between a passing suite and an intermittent one.
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync(_token).ConfigureAwait(false);
            _host.Dispose();

            _ancillaryDatabase?.Dispose();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await DisposeStoreAsync().ConfigureAwait(false);

        DisposeDatabase();
    }

    private async Task DisposeStoreAsync()
    {
        await DisposeImpatientStoreAsync().ConfigureAwait(false);

        if (_daemon is not null)
        {
            // Stopped before the store, because the daemon's shards hold sessions against the database
            // the store is about to dispose.
            await _daemon.StopAllAsync().ConfigureAwait(false);
            _daemon.Dispose();
            _daemon = null;
        }

        if (_store is not null)
        {
            await _store.DisposeAsync().ConfigureAwait(false);
            _store = null;
        }
    }

    /// <summary>
    ///     Drop the fixture's throwaway file, once, at the end.
    /// </summary>
    /// <remarks>
    ///     Separate from <see cref="DisposeStoreAsync" /> because that one runs on every
    ///     reconfiguration and the file has to outlive them — see <see cref="BuildStoreAsync" />.
    /// </remarks>
    private void DisposeDatabase()
    {
        _database?.Dispose();
        _database = null;

        foreach (var database in _tenantDatabases.Values)
        {
            database.Dispose();
        }

        _tenantDatabases.Clear();
    }

    private static Fisher.Internal.FisherSession AsFisherSession(IDocumentSession session)
        => (Fisher.Internal.FisherSession)session;

    /// <summary>
    ///     Translates the store-neutral configuration into Fisher's own options.
    /// </summary>
    internal class FisherComplianceRegistrar : IComplianceStoreRegistrar
    {
        private readonly StoreOptions _options;

        public FisherComplianceRegistrar(StoreOptions options)
        {
            _options = options;
        }

        public void AddEventType(Type eventType) => _options.Events.AddEventType(eventType);

        public ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
            => _options.Events.RegisterTagType<TTag>(tableSuffix);

        /// <summary>jasperfx#1472: the explicit, trim and AOT safe registration.</summary>
        public ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper, string tableSuffix)
            where TTag : notnull where TInner : notnull
            => _options.Events.RegisterTagType(unwrapper, tableSuffix);

        /// <summary>
        ///     fisher#716 / jasperfx#1343 — through Fisher's public <c>opts.Events.TagWith</c>, which forwards to
        ///     the shared <c>EventRegistry</c> rules.
        /// </summary>
        public void TagWith<TEvent>(Func<TEvent, object?> rule) where TEvent : notnull
            => _options.Events.TagWith(rule);

        /// <summary>
        ///     fisher#724 / jasperfx#1356 — the typed rule, which records its tag type, through Fisher's public
        ///     <c>opts.Events.TagWith&lt;TEvent, TTag&gt;</c>.
        /// </summary>
        public void TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : class
            => _options.Events.TagWith<TEvent, TTag>(rule);

        /// <inheritdoc cref="TagWith{TEvent}" />
        public void TagEventsBy(Func<object, IEnumerable<object>?> tagger)
            => _options.Events.TagEventsBy(tagger);

        /// <summary>
        ///     fisher#721 / jasperfx#1349 — through Fisher's public <c>opts.Events.AutoDiscoverTagTypes</c>. Already on
        ///     by default; set here so the discovery facts do not depend on the default.
        /// </summary>
        public void AutoDiscoverTagTypes() => _options.Events.AutoDiscoverTagTypes = true;

        /// <summary>
        ///     fisher#93 — a binary serializer for one event type.
        /// </summary>
        public void UseBinarySerializer<TEvent>(JasperFx.Events.IEventBinarySerializer serializer)
            where TEvent : notnull
            => _options.Events.UseBinarySerializer<TEvent>(serializer);

        /// <inheritdoc cref="UseBinarySerializer{TEvent}" />
        public void SetDefaultBinarySerializer(JasperFx.Events.IEventBinarySerializer serializer)
            => _options.Events.DefaultBinarySerializer = serializer;

        /// <inheritdoc cref="FisherComplianceFixture.SupportsLiveAggregationRegistration" />
        public void LiveAggregation<TDoc>() where TDoc : notnull
        {
        }

        /// <summary>
        ///     fisher#97 — enroll an aggregate type in the second-level <c>FetchForWriting</c> snapshot
        ///     cache, using the cache instance the suite supplied so it can see what the store did with
        ///     it.
        /// </summary>
        /// <remarks>
        ///     Both halves are on JasperFx's own <c>EventRegistry</c>, which <c>EventGraph</c> derives
        ///     from, so this is the two lines the shared registrar's remarks predict. The suite supplies
        ///     the instance rather than reading the store's own because every behavioural fact about
        ///     caching is vacuously true of a store that ignored the opt-in — an uncached fetch being
        ///     correct by construction — so the hit count is the only thing that separates the two.
        /// </remarks>
        public void CacheAggregatesForWriting<TDoc>(JasperFx.Events.Fetching.IAggregateWriteCache cache)
            where TDoc : class
        {
            _options.Events.AggregateWriteCaching.Cache = cache;
            _options.Events.CacheAggregatesForWriting<TDoc>();
        }

        /// <summary>
        ///     Delegates to <c>StoreOptions.RegisterValueType&lt;T&gt;()</c> (fisher#75).
        /// </summary>
        /// <remarks>
        ///     Fisher still discovers strong-typed identifiers from their shape, so nothing depends on
        ///     the call — it was a no-op here until the store had one to delegate to. Delegating rather
        ///     than staying empty is what makes the seam honest: the suite now exercises the same
        ///     method a consumer would call, and a wrapper the store cannot actually resolve fails
        ///     inside the suite rather than passing on a stub.
        /// </remarks>
        /// <seealso cref="Fisher.Storage.StrongTypedId" />
        public void RegisterValueType<TValue>() where TValue : notnull
            => _options.RegisterValueType<TValue>();

        /// <summary>
        ///     Register a mutating masking rule — the in-place form, for an event whose protected
        ///     members are settable.
        /// </summary>
        /// <remarks>
        ///     Every store spells this on its own event options rather than on a shared interface,
        ///     which is why the seam carries it. Fisher's is
        ///     <see cref="Fisher.Events.EventGraph.AddMaskingRuleForProtectedInformation{T}(Action{T})" />,
        ///     and the two signatures match exactly — including the contravariant reach, which falls
        ///     out of <c>IEvent&lt;out T&gt;</c> being covariant.
        /// </remarks>
        public void AddMaskingRule<TEvent>(Action<TEvent> rule) where TEvent : notnull
            => _options.Events.AddMaskingRuleForProtectedInformation(rule);

        /// <summary>jasperfx#1215: a named transform for the stored-event rewrite facts.</summary>
        public void AddRewriteTransform<TEvent>(string name, Func<TEvent, TEvent> transform) where TEvent : class
            => _options.Events.AddRewriteTransform(name, transform);

        /// <summary>
        ///     Register a replacing masking rule — the functional form, which is what a <c>record</c>
        ///     with init-only members needs.
        /// </summary>
        /// <inheritdoc cref="AddMaskingRule{TEvent}(Action{TEvent})" path="/remarks" />
        public void AddMaskingRule<TEvent>(Func<TEvent, TEvent> rule) where TEvent : notnull
            => _options.Events.AddMaskingRuleForProtectedInformation(rule);

        public void Snapshot<TDoc>(SnapshotLifecycle lifecycle) where TDoc : notnull
            => _options.Projections.Snapshot<TDoc>(lifecycle);

        /// <summary>
        ///     fisher#629 — store a projected document type soft-deleted, for the per-identity rebuild facts.
        /// </summary>
        public void SoftDeleted<TDoc>() where TDoc : notnull
            => _options.Schema.For<TDoc>().SoftDeleted();

        public void AddProjection(ProjectionBase projection, ProjectionLifecycle lifecycle)
            => _options.Projections.Add(projection, lifecycle);

        /// <summary>
        ///     jasperfx#1420: Fisher's own single-tag projection, constructed bare, so the document folds itself.
        /// </summary>
        public void AddSingleTagProjection<TDoc, TTag, TId>(ProjectionLifecycle lifecycle)
            where TDoc : notnull where TTag : notnull where TId : notnull
            => _options.Projections.Add(new Fisher.Projections.SingleTagProjection<TDoc, TTag, TId>(), lifecycle);

        /// <summary>
        ///     jasperfx#725 — build a composite projection and populate its stages, enrolling
        ///     <c>CompositeProjectionCompliance</c>.
        /// </summary>
        /// <remarks>
        ///     The seam exists because a composite cannot be constructed by a suite at all:
        ///     <see cref="Fisher.Projections.FisherCompositeProjection" /> keeps its constructor
        ///     internal, needing the store's options, so one only comes into being through
        ///     <c>Projections.CompositeProjectionFor(name, configure)</c> — whose <c>configure</c> is
        ///     typed to Fisher's own subclass. This is the forward-plus-adapter the shared registrar's
        ///     remarks predict, and the adapter carries the one member the suite needs
        ///     (<c>Snapshot&lt;T&gt;(stageNumber)</c>), which all three stores spell identically.
        /// </remarks>
        public void AddCompositeProjection(string name, Action<IComplianceCompositeBuilder> configure)
            => _options.Projections.CompositeProjectionFor(name,
                composite => configure(new ComplianceCompositeBuilder(composite)));

        /// <inheritdoc cref="AddCompositeProjection" />
        private sealed class ComplianceCompositeBuilder : IComplianceCompositeBuilder
        {
            private readonly FisherCompositeProjection _composite;

            internal ComplianceCompositeBuilder(FisherCompositeProjection composite)
                => _composite = composite;

            public void Snapshot<TDoc>(int stageNumber) where TDoc : notnull
                => _composite.Snapshot<TDoc>(stageNumber);

            /// <remarks>
            ///     fisher#362 / jasperfx#917. The cast is total in practice — every projection a suite
            ///     hands over derives from Fisher's own bases through the global aliases, and those are
            ///     all <c>IProjectionSource</c>s over Fisher's session pair — and it goes to the
            ///     <c>IProjectionSource</c> overload rather than the bare-<c>IProjection</c> one, which
            ///     would wrap an already-configured projection and lose its published types.
            /// </remarks>
            public void Add(ProjectionBase projection, int stageNumber)
                => _composite.Add((IProjectionSource<IDocumentSession, IQuerySession>)projection, stageNumber);

            /// <summary>fisher#109 / jasperfx#684. The upstream member has a throwing default.</summary>
            public void KeepUnchangedMembers() => _composite.KeepUnchangedMembers = true;

            /// <summary>fisher#814 / jasperfx#1527: Fisher's own single-tag projection, bare, in a composite stage.</summary>
            public void AddSingleTagProjection<TDoc, TTag, TId>(int stageNumber)
                where TDoc : notnull where TTag : notnull where TId : notnull
                => _composite.Add(new Fisher.Projections.SingleTagProjection<TDoc, TTag, TId>(), stageNumber);
        }

        /// <summary>
        ///     Register the shared compliance subscription with Fisher's async daemon.
        /// </summary>
        /// <remarks>
        ///     The name is pinned rather than left to default. Fisher's <c>SubscriptionWrapper</c>
        ///     happens to take the subscription's short type name, which is already
        ///     <see cref="ComplianceSubscription.SubscriptionName" /> — but progression is keyed on
        ///     that string, so a store must not have it depend on a naming convention it could
        ///     reasonably change.
        /// </remarks>
        public void Subscribe(ComplianceSubscription subscription)
            => _options.Projections.Subscribe(subscription, options =>
            {
                options.Name = ComplianceSubscription.SubscriptionName;

                // jasperfx#768 — the allow list has to be replayed onto the wrapper, because that is
                // what the daemon reads filters from. `Projections.Subscribe` wraps a bare
                // ISubscription in SubscriptionWrapper and the wrapper copies nothing across, so a
                // filter declared on the subscription object alone would be silently ignored — the
                // subscription would be handed every event and the suite's filter fact would fail
                // rather than the registration failing.
                foreach (var eventType in subscription.IncludedEventTypes)
                {
                    options.IncludeType(eventType);
                }

                // jasperfx#1493: the start position lives on the wrapper's options, so it is replayed too
                if (subscription.StartsFromPresent)
                {
                    options.Options.SubscribeFromPresent();
                }
            });

        /// <summary>
        ///     jasperfx#763 — install the suite's recording outbox as the store's message outbox.
        /// </summary>
        /// <remarks>
        ///     One assignment, because <c>NulloMessageOutbox</c> is a default rather than a branch:
        ///     nothing in Fisher asks whether an outbox is "real", so replacing it is the whole of what
        ///     a bus integration does too.
        /// </remarks>
        public void UseMessageOutbox(RecordingMessageOutbox outbox)
            => _options.Events.MessageOutbox = outbox;

        /// <summary>
        ///     jasperfx#752 — register one event upcast transformation (fisher#191).
        /// </summary>
        /// <remarks>
        ///     One member covers every registration shape, because
        ///     <see cref="JasperFx.Events.Upcasting.UpcastTransformation" /> is the carrier all of them
        ///     funnel into — so this is the whole of Fisher's registration seam, and it is exactly the
        ///     call an application makes through <c>StoreOptions.Events.Upcasters</c>. Registering the
        ///     transformation's target event type is deliberately <em>not</em> done here:
        ///     <c>DocumentStore</c>'s constructor sweeps <c>AllTransformations</c> for that, so a store
        ///     configured through the shared JasperFx surface gets it too rather than only one
        ///     configured through this seam.
        /// </remarks>
        public void Upcast(JasperFx.Events.Upcasting.UpcastTransformation transformation)
            => _options.Events.Upcasters.Register(transformation);
    }
}

/// <summary>
///     The marker for the ancillary store <c>ProjectionCoordinatorCompliance</c>'s one gated fact
///     registers (fisher#46).
/// </summary>
/// <remarks>
///     A marker type cannot be shared: <c>AddFisherStore&lt;T&gt;</c> constrains it to
///     <see cref="IDocumentStore" />, and every product constrains its own to its own store interface —
///     which is why the suite reaches the ancillary coordinator through
///     <see cref="FisherComplianceFixture.AncillaryCoordinatorFrom" /> rather than by naming a type.
/// </remarks>
public interface IComplianceAncillaryStore : IDocumentStore;
