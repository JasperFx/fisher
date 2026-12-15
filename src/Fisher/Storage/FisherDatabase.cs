using System.Collections.Concurrent;
using System.Data.Common;
using Fisher.Events;
using Fisher.Events.Schema;
using Fisher.Storage.Sequences;
using JasperFx.Descriptors;
using Microsoft.Data.Sqlite;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Sqlite;

namespace Fisher.Storage;

/// <summary>
///     Manages a Fisher store's SQLite database: schema lifecycle through Weasel, and the neutral
///     connection surface the shared closed-shape storage runtime reads through.
/// </summary>
/// <remarks>
///     <para>
///         Connections come from a single <see cref="SqliteDataSource" /> rather than being newed up
///         per call. That is not just pooling hygiene — the data source is what applies Fisher's
///         PRAGMA settings (WAL in particular) to every connection, and for an in-memory database it
///         also holds the keep-alive connection without which the database is destroyed the moment
///         the last connection closes.
///     </para>
/// </remarks>
public partial class FisherDatabase : SqliteDatabase, Weasel.Storage.IStorageDatabase, IDatabase, IAsyncDisposable,
    IDisposable
{
    private readonly SqliteDataSource _dataSource;
    private readonly EventGraph _events;
    private readonly StoreOptions _options;

    public FisherDatabase(StoreOptions options)
        : this(options, options.ConnectionString, "Fisher")
    {
    }

    internal FisherDatabase(StoreOptions options, string connectionString, string identifier,
        string? tenantId = null)
        : base(
            // fisher#757: the store's logger, so a tenant database, including one that appears at
            // runtime, writes its DDL where the application pointed the store.
            options.MigrationLogger,
            options.AutoCreateSchemaObjects,
            new SqliteMigrator(),
            identifier,
            connectionString)
    {
        _options = options;
        _events = options.EventGraph;
        // fisher#576: every open of this file's pool is serialized, to keep Microsoft.Data.Sqlite's pool
        // from handing one native connection to two sessions. See SerializedOpenDataSource.
        _dataSource = new SerializedOpenDataSource(connectionString, options.PragmaSettings, options.Functions,
            fixedSleepBusyHandler: options.UseFixedSleepBusyHandler);
        _tenantId = tenantId;
    }

    private string? _tenantId;

    /// <summary>
    ///     The tenant whose data this file holds, under database-per-tenant; null otherwise.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         What the daemon needs and could not previously ask for (fisher#57). A shard's work is
    ///         addressed by <em>database</em> — that is what the <c>IEventDatabase</c> parameters
    ///         throughout <c>DocumentStore.Daemon.cs</c> carry — but every session, document write and
    ///         event append is stamped with a <em>tenant</em>. This is the one place the two are tied
    ///         together, so a batch opened for a database writes as the tenant that database belongs to.
    ///     </para>
    ///     <para>
    ///         Null rather than the default tenant id under <see cref="DefaultTenancy" />, deliberately:
    ///         there the database says nothing about tenancy — a conjoined store's tenant is a column
    ///         value and a single-tenant store has none — so answering "default" would be a claim rather
    ///         than a fact, and the daemon would start overriding a session's tenant with it.
    ///     </para>
    ///     <para>
    ///         <b>Null once a second tenant shares the file under <see cref="DynamicTenancy" /></b> (fisher#737). A
    ///         dynamic tenant's database starts out as that tenant's, and when another tenant registers over the
    ///         same file it joins this database rather than getting its own. See <see cref="ShareAmongTenants" />.
    ///     </para>
    /// </remarks>
    internal string? TenantId => Volatile.Read(ref _tenantId);

    /// <summary>
    ///     Stop claiming a tenant of this file's own, because more than one tenant's rows are in it (fisher#737).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Only <see cref="DynamicTenancy" /> calls this, when a second tenant joins a file a database already
    ///         serves. <see cref="SeparateDatabaseTenancy" /> knows every tenant when it builds the database, so it
    ///         builds a shared file with no tenant from the start.
    ///     </para>
    ///     <para>
    ///         <b>One way only.</b> A file that has held two tenants' rows keeps them after one of the tenants is
    ///         suspended, so going back to the remaining tenant's id would have the daemon stamp the other
    ///         tenant's events as its own. Read on every use rather than captured, so a daemon already running
    ///         over this database sees the change on its next batch.
    ///     </para>
    /// </remarks>
    internal void ShareAmongTenants() => Volatile.Write(ref _tenantId, null);

    /// <summary>
    ///     The lock whoever writes Weasel's <see cref="Weasel.Core.Migrations.DatabaseBase{T}.TenantIds" /> after
    ///     construction holds while writing it, so <see cref="Describe" /> can copy the list under the same one
    ///     (fisher#761).
    /// </summary>
    /// <remarks>
    ///     <see cref="DynamicTenancy" />'s registration lock, set when it builds the database; it adds and removes
    ///     tenants as they resolve and are revoked. Null for every other database, whose tenant ids are written
    ///     while it is built and never again.
    /// </remarks>
    internal object? TenantIdsLock { get; init; }

    /// <summary>
    ///     Weasel's descriptor, with the tenant ids copied under <see cref="TenantIdsLock" /> (fisher#761).
    /// </summary>
    /// <remarks>
    ///     Weasel 10.0.1 copies the live <c>List&lt;string&gt;</c>, and <see cref="DynamicTenancy" /> writes it under
    ///     its own lock while the daemon's database poll (<c>DescribeDatabasesAsync</c>) and the event store's usage
    ///     read it on other threads, so the copy could throw or come out torn: a tenant twice, a null, one missing.
    ///     The base is called under the lock rather than reimplemented, so the descriptor stays Weasel's. This goes
    ///     when weasel#941's snapshot ships and Fisher moves onto it (fisher#763).
    /// </remarks>
    public override DatabaseDescriptor Describe()
    {
        // Null while Weasel's constructor calls this, before the initializer has run; nothing else can see the
        // database yet.
        var gate = TenantIdsLock;
        if (gate is null)
        {
            return base.Describe();
        }

        lock (gate)
        {
            return base.Describe();
        }
    }

    internal EventGraph Events => _events;

    /// <summary>
    ///     The PRAGMA-applying data source every connection to this database comes from.
    /// </summary>
    internal SqliteDataSource DataSource => _dataSource;

    public override IFeatureSchema[] BuildFeatureSchemas()
    {
        var schemas = new List<IFeatureSchema> { new EventStoreFeatureSchema(_events, _options.Projections.NaturalKeys) };

        var mappings = _options.Schema.AllMappings();

        // One feature per registered document type, so a migration touches only the tables whose
        // document types actually changed. Types that were never registered are absent by design —
        // nothing knows they exist until something asks to store one.
        schemas.AddRange(mappings.Select(mapping => new DocumentFeatureSchema(mapping)));

        // Only when something actually needs a Hi-Lo allocation. See HiloFeatureSchema for why the
        // sequence does not depend on this having run.
        if (mappings.Any(x => x.IdType == typeof(int) || x.IdType == typeof(long)))
        {
            schemas.Add(new HiloFeatureSchema(_options.DatabaseSchemaName));
        }

        // A flat table has no document mapping to be discovered through — the projection itself owns
        // the table definition, which is complete by the time it was registered.
        schemas.AddRange(_options.Projections.All
            .OfType<Projections.Flattened.FlatTableProjection>()
            .Select(x => new Projections.Flattened.FlatTableFeatureSchema(x)));

        return schemas.ToArray();
    }

    /// <summary>
    ///     The feature behind a storage type, for Weasel's own <c>EnsureStorageExistsAsync</c> and
    ///     <c>CreateMigrationAsync(Type)</c>, which a caller holding the Weasel base type reaches (fisher#574).
    /// </summary>
    /// <remarks>
    ///     <see cref="JasperFx.Events.IEvent" /> and <see cref="JasperFx.Events.StreamAction" /> name the event store, as they do for
    ///     <see cref="EnsureStorageExistsAsync" />; anything else is matched on the feature's storage type,
    ///     which for a document is the document type. Weasel's default answers null, which its callers
    ///     report as an unknown feature.
    /// </remarks>
    public override IFeatureSchema? FindFeature(Type featureType)
    {
        var features = BuildFeatureSchemas();

        if (featureType == typeof(JasperFx.Events.IEvent) || featureType == typeof(JasperFx.Events.StreamAction))
        {
            return features.OfType<EventStoreFeatureSchema>().FirstOrDefault();
        }

        return features.FirstOrDefault(x => x.StorageType == featureType);
    }

    /// <summary>
    ///     Open and return a connection with this store's PRAGMAs already applied.
    /// </summary>
    internal async ValueTask<SqliteConnection> OpenConnectionAsync(CancellationToken token = default)
    {
        if (MigratesOnFirstUse)
        {
            await EnsureMigratedAsync(token).ConfigureAwait(false);
        }

        return (SqliteConnection)await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Whether this database migrates itself the first time anything opens a connection to it
    ///     (fisher#58).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Set only for a tenant database that appeared at runtime, where there was no
    ///         <c>ApplyAllConfiguredChangesToDatabaseAsync</c> at startup to have created its tables — a
    ///         tenant that shows up after the store was built has, by definition, missed it.
    ///     </para>
    ///     <para>
    ///         <b>Hung off the connection rather than off tenant resolution, because resolution is
    ///         synchronous and a migration is not.</b> <see cref="ITenancy.DatabaseFor" /> is reached from
    ///         <c>OpenSession</c>, which has no <c>await</c> to offer; opening a connection is the first
    ///         genuinely asynchronous thing that happens to a new tenant's file, and it happens before
    ///         any statement can run against it. Blocking on the migration inside <c>DatabaseFor</c>
    ///         would have been sync-over-async on the session path.
    ///     </para>
    /// </remarks>
    internal bool MigratesOnFirstUse { get; init; }

    private Task? _firstUseMigration;
    private readonly SemaphoreSlim _firstUseGate = new(1, 1);

    // fisher#461: there is no re-entrancy guard here any more. The migration runs through Weasel's own
    // connection factory, which never calls back into OpenConnectionAsync, so nothing recurses and
    // the gate above is the only thing needed. A static AsyncLocal flag used to suppress the check
    // for every database in the flow, which was broader than the problem it guarded.

    private async Task EnsureMigratedAsync(CancellationToken token)
    {
        if (_firstUseMigration?.IsCompletedSuccessfully == true)
        {
            return;
        }

        await _firstUseGate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            if (_firstUseMigration?.IsCompletedSuccessfully == true)
            {
                return;
            }

            // Not cached until it succeeds: a migration that failed must be retried by the next caller
            // rather than remembered as done, or one transient failure leaves the tenant permanently
            // unusable with nothing to say why.
            _firstUseMigration = ApplyAllConfiguredChangesToDatabaseAsync(ct: token);

            await _firstUseMigration.ConfigureAwait(false);
        }
        finally
        {
            _firstUseGate.Release();
        }
    }

    private readonly ConcurrentDictionary<Type, Task> _ensuredDocumentTables = new();
    private ClosedShape.DocumentProviderRegistry? _providers;
    private SequenceFactory? _sequences;

    // fisher#762. Taken only while _providers or _sequences is first created, so two first readers build one.
    private object? _lazyLock;

    /// <summary>
    ///     Create this document type's table if it is not known to exist yet.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Snapshot types are registered by projection configuration, which can run after the schema
    ///         was last applied, so the inline projection path cannot assume its table is already there.
    ///         The set of types already handled is cached because the check would otherwise run on every
    ///         commit.
    ///     </para>
    ///     <para>
    ///         <b>Under <c>AutoCreate.None</c> this checks and declines instead of creating</b>
    ///         (fisher#81). Weasel's <c>ApplyAllConfiguredChangesToDatabaseAsync</c> deliberately
    ///         upgrades <c>None</c> to <c>CreateOrUpdate</c>, because that call <em>is</em> the explicit
    ///         "apply it" — correct for the call as Weasel means it, and wrong for a path whose whole
    ///         point is that it fires implicitly, on the first write (and since fisher#74 the first
    ///         read) of a document type. So a store configured "the schema is not yours to change" was
    ///         still issuing DDL from inside a session, while <c>HiloSequence</c> checked the same
    ///         setting and declined — the store disagreeing with itself.
    ///     </para>
    ///     <para>
    ///         <b>An existing table is not an error.</b> A store deploying this way applies its schema
    ///         out of band, so the overwhelmingly common case is that the table is already there; only a
    ///         genuinely missing one is refused, and the message names the type rather than leaving
    ///         SQLite to say <c>no such table</c> about a name the caller never wrote.
    ///     </para>
    ///     <para>
    ///         <b>The type is uncached when the check fails</b>, for the reason the first-use migration
    ///         above is not cached until it succeeds: remembering a type as handled after refusing it
    ///         would make the second call through this path silently succeed, and the failure would then
    ///         surface as <c>no such table</c> from wherever the caller went next.
    ///     </para>
    ///     <para>
    ///         <b>Only this type's own schema objects are diffed, not the whole configuration</b>
    ///         (fisher#174). This used to call <c>ApplyAllConfiguredChangesToDatabaseAsync</c>, which
    ///         re-introspects every object the store knows about — so warming up T document types ran T
    ///         whole-database migrations, and migration #k already contained every object from 1..k−1.
    ///         Measured at ~2.4 ms per type for 20 types and ~3.4 ms for 32, the superlinear shape that
    ///         O(T × objects) predicts, and paid on the read path as well as the write one since
    ///         fisher#74 — a cold application that only <em>queries</em> thirty types paid all of it.
    ///         Polecat's <c>DocumentTableEnsurer</c> already handed one <c>DocumentTable</c> to
    ///         <c>SchemaMigration.DetermineAsync</c>; this is the same, and still goes through Weasel's
    ///         migration path rather than emitting DDL beside it.
    ///     </para>
    ///     <para>
    ///         <b>The cache holds the in-flight task, not just the type</b>, so a second caller for the
    ///         same type waits for the first one's migration instead of returning as though it were
    ///         done. The old <c>HashSet.Add</c> returning false was read as "already ensured" when it in
    ///         fact meant "somebody else is ensuring it right now" — so under a parallel cold start the
    ///         second caller went straight on to write against a table that did not exist yet. That is
    ///         a narrow race (both callers have to miss within one migration) and it fails as
    ///         <c>no such table</c>, a long way from here.
    ///     </para>
    /// </remarks>
    internal Task EnsureDocumentTableAsync(Type documentType, CancellationToken token)
    {
        // The overwhelmingly common case, and worth keeping allocation-free: the type was ensured by
        // an earlier unit of work and there is nothing to await.
        if (_ensuredDocumentTables.TryGetValue(documentType, out var ensured) && ensured.IsCompletedSuccessfully)
        {
            return Task.CompletedTask;
        }

        return ensureDocumentTableAsync(documentType, token);
    }

    private async Task ensureDocumentTableAsync(Type documentType, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();

            if (_ensuredDocumentTables.TryGetValue(documentType, out var inflight))
            {
                if (inflight.IsCompletedSuccessfully)
                {
                    return;
                }

                try
                {
                    // WaitAsync so that this caller's own cancellation is honoured while it waits on
                    // somebody else's migration — the migration itself runs on whichever token started
                    // it, and abandoning the wait must not abandon the work.
                    await inflight.WaitAsync(token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // The caller that owned the migration was cancelled and this one was not, so its
                    // cancellation is not an answer to our question. Drop the dead entry if it is
                    // somehow still there and take the work on ourselves.
                    _ensuredDocumentTables.TryRemove(new KeyValuePair<Type, Task>(documentType, inflight));
                    continue;
                }
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_ensuredDocumentTables.TryAdd(documentType, completion.Task))
            {
                // Lost the race to another caller; go round and wait on theirs.
                continue;
            }

            try
            {
                await applyDocumentSchemaAsync(documentType, token).ConfigureAwait(false);
                completion.SetResult();
                return;
            }
            catch (Exception e)
            {
                // Uncached before the waiters are released, so the next caller through here retries
                // rather than finding a faulted entry to trip over.
                _ensuredDocumentTables.TryRemove(new KeyValuePair<Type, Task>(documentType, completion.Task));
                completion.SetException(e);

                // Reading Exception marks the fault observed: a migration that nobody happened to be
                // waiting on must not surface later as an unobserved task exception.
                _ = completion.Task.Exception;

                throw;
            }
        }
    }

    /// <summary>
    ///     Apply the schema objects one document type needs, and only those.
    /// </summary>
    private async Task applyDocumentSchemaAsync(Type documentType, CancellationToken token)
    {
        // Asking for the mapping is what creates it for a type nothing has registered, which is the
        // case this whole path exists for.
        var mapping = _options.Schema.MappingFor(documentType);

        if (AutoCreate == JasperFx.AutoCreate.None)
        {
            await AssertDocumentTableExistsAsync(documentType, mapping.TableName.Name, token)
                .ConfigureAwait(false);

            // fisher#422: the index too, or a table applied without it passes this check and the first
            // Search(...) fails with a raw `no such table` about a name the caller never wrote.
            if (mapping.FullTextIndex is not null)
            {
                await AssertDocumentTableExistsAsync(documentType,
                    FullText.FullTextSchema.TableNameFor(mapping).Name, token).ConfigureAwait(false);
            }

            return;
        }

        // The same objects the full migration's DocumentFeatureSchema creates for the type, from the same
        // method (fisher#422) — this path used to build its own list, and left the full-text index out.
        var objects = new List<ISchemaObject>(DocumentFeatureSchema.ObjectsFor(mapping));

        // The same condition BuildFeatureSchemas uses to include the Hi-Lo feature. HiloSequence
        // creates the table for itself — an id is assigned at Store, long before any commit-time
        // schema work — so this is only here to keep the set of objects this path creates the same as
        // the set the full migration would have created for the type.
        if (mapping.IdType == typeof(int) || mapping.IdType == typeof(long))
        {
            objects.Add(new HiloTable(_options.DatabaseSchemaName));
        }

        await using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

        var migration = await SchemaMigration
            .DetermineAsync(conn, Migrator, token, objects.ToArray()).ConfigureAwait(false);

        if (migration.Difference == SchemaPatchDifference.None)
        {
            return;
        }

        // fisher#758: fatal whatever the logger, or a swallowed CREATE would be cached as ensured above.
        await Migrator.ApplyAllAsync(conn, migration, AutoCreate, FirstUseMigrationLogger.For(MigrationLogger), token)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Under <c>AutoCreate.None</c>, check that a document type's table is already there and say
    ///     which type is missing if it is not.
    /// </summary>
    private async Task AssertDocumentTableExistsAsync(Type documentType, string tableName,
        CancellationToken token)
    {
        await using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

        await using var command = conn.CreateCommand();
        command.CommandText = "select 1 from sqlite_master where type = 'table' and name = $name";
        command.Parameters.AddWithValue("$name", tableName);

        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException(
                $"There is no table '{tableName}' for document type {documentType.FullName}. This store is "
                + "configured AutoCreate.None, so Fisher will not create one on demand — register the type "
                + "with StoreOptions.Schema.For<T>() and apply the configuration with "
                + "ApplyAllConfiguredChangesToDatabaseAsync (or the generated DDL) before using it. A type "
                + "registered only by projection configuration needs the schema re-applied after that "
                + "registration.");
        }
    }

    /// <summary>
    ///     Apply every configured schema change to this database, and then trust it: the first append and the
    ///     first write of each configured document type skip their own check (polecat#1095).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="EnsureEventStorageAsync" /> and <see cref="EnsureDocumentTableAsync" /> keep flags of
    ///         their own, and Weasel's apply sets neither, so after a startup apply the first save diffed the same
    ///         tables against <c>sqlite_master</c> again. Polecat had the same gap. The apply creates exactly the
    ///         objects those two would (the event store feature, and <c>DocumentFeatureSchema.ObjectsFor</c> for
    ///         each mapping), so once it returns there is nothing left for them to check.
    ///     </para>
    ///     <para>
    ///         Only the mappings that existed when the apply started are marked: a type registered while it ran was
    ///         not in it. Hides Weasel's method and re-implements <see cref="IDatabase" />'s, so the store, the
    ///         hosted startup, <c>resources setup</c> and <c>db-apply</c> all come through here. Without a global
    ///         lock Weasel always applies, so a returned apply is a completed one.
    ///     </para>
    ///     <para>
    ///         <b>Unless the logger may have swallowed a failure</b> (fisher#758). Weasel rethrows a failed statement
    ///         only for a <see cref="DefaultMigrationLogger" />; another logger gets <c>OnFailure</c> and the apply
    ///         carries on, which is Weasel's contract for an explicit apply and is left alone here. So when such a
    ///         logger saw an apply that changed something, nothing is marked, and the first use of each object
    ///         checks it on its own path, where a failure is fatal. A runtime tenant's first-use migration comes
    ///         through here too.
    ///     </para>
    /// </remarks>
    public new async Task<SchemaPatchDifference> ApplyAllConfiguredChangesToDatabaseAsync(
        JasperFx.AutoCreate? @override = null, ReconnectionOptions? reconnectionOptions = null,
        CancellationToken ct = default)
    {
        var documentTypes = _options.Schema.AllMappings().Select(x => x.DocumentType).ToArray();

        // fisher#758: only a DefaultMigrationLogger makes Weasel rethrow a failed statement. Any other logger
        // may have swallowed one, so a returned apply that changed something does not prove that nothing failed.
        var failuresThrow = MigrationLogger is DefaultMigrationLogger;

        var difference = await base.ApplyAllConfiguredChangesToDatabaseAsync(@override, reconnectionOptions, ct)
            .ConfigureAwait(false);

        if (!failuresThrow && difference != SchemaPatchDifference.None)
        {
            return difference;
        }

        _eventStorageEnsured = true;
        foreach (var documentType in documentTypes)
        {
            _ensuredDocumentTables.TryAdd(documentType, Task.CompletedTask);
        }

        return difference;
    }

    Task<SchemaPatchDifference> IDatabase.ApplyAllConfiguredChangesToDatabaseAsync(JasperFx.AutoCreate? @override,
        ReconnectionOptions? reconnectionOptions, CancellationToken ct)
        => ApplyAllConfiguredChangesToDatabaseAsync(@override, reconnectionOptions, ct);

    /// <summary>
    ///     Forget which document tables are known to exist, so the next write re-checks.
    /// </summary>
    /// <remarks>
    ///     Only <c>Advanced.Clean.CompletelyRemoveAllAsync</c> needs this: dropping the tables makes
    ///     the cache above wrong in the one direction that matters — it would let a write skip the
    ///     migration and target a table that is no longer there.
    /// </remarks>
    internal void ForgetEnsuredTables()
    {
        _ensuredDocumentTables.Clear();
        _eventStorageEnsured = false;
    }

    private volatile bool _eventStorageEnsured;
    private readonly SemaphoreSlim _eventStorageGate = new(1, 1);

    /// <summary>
    ///     Create the event store's tables if they are not known to exist yet (fisher#333).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Document tables have been created on first use since fisher#74; the event tables were
    ///         created only by an explicit migration. So on a fresh file the first append — under any
    ///         <c>AutoCreate</c>, <c>All</c> included — failed with <c>no such table: fi_streams</c>,
    ///         while a document read on the same store worked. Worse than a plain failure, because the
    ///         on-demand document path creates enough tables that a fresh file <em>looks</em>
    ///         provisioned, which is how a CritterWatch console failed every message it handled.
    ///     </para>
    ///     <para>
    ///         <b>The same rules as <see cref="EnsureDocumentTableAsync" />, one feature over.</b> Only
    ///         the event store's own schema objects are diffed, not the whole configuration; nothing is
    ///         remembered until it succeeds; and under <c>AutoCreate.None</c> this checks and declines
    ///         rather than creating (fisher#81), naming the call that applies the schema rather than
    ///         leaving SQLite to name a table.
    ///     </para>
    ///     <para>
    ///         A flag rather than a per-type cache, because the event store is one feature: its tables
    ///         are created together by the full migration too.
    ///     </para>
    /// </remarks>
    internal Task EnsureEventStorageAsync(CancellationToken token)
        => _eventStorageEnsured ? Task.CompletedTask : ensureEventStorageAsync(token);

    private async Task ensureEventStorageAsync(CancellationToken token)
    {
        await _eventStorageGate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            if (_eventStorageEnsured)
            {
                return;
            }

            if (AutoCreate == JasperFx.AutoCreate.None)
            {
                await AssertEventStorageExistsAsync(token).ConfigureAwait(false);
            }
            else
            {
                var objects = new EventStoreFeatureSchema(_events, _options.Projections.NaturalKeys).Objects;

                await using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

                var migration = await SchemaMigration
                    .DetermineAsync(conn, Migrator, token, objects).ConfigureAwait(false);

                if (migration.Difference != SchemaPatchDifference.None)
                {
                    // fisher#758: fatal whatever the logger, or a swallowed CREATE would set the flag below.
                    await Migrator.ApplyAllAsync(conn, migration, AutoCreate, FirstUseMigrationLogger.For(MigrationLogger),
                        token).ConfigureAwait(false);
                }
            }

            _eventStorageEnsured = true;
        }
        finally
        {
            _eventStorageGate.Release();
        }
    }

    /// <summary>
    ///     Under <c>AutoCreate.None</c>, check that the event store's tables are already there and say
    ///     what to do if they are not.
    /// </summary>
    private async Task AssertEventStorageExistsAsync(CancellationToken token)
    {
        await using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

        foreach (var table in new Weasel.Sqlite.Tables.Table[] { _events.BuildStreamsTable(), _events.BuildEventsTable() })
        {
            await using var command = conn.CreateCommand();
            command.CommandText = "select 1 from sqlite_master where type = 'table' and name = $name";
            command.Parameters.AddWithValue("$name", table.Identifier.Name);

            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
            {
                throw new InvalidOperationException(MissingEventStorageMessage(table.Identifier.Name,
                    "This store is configured AutoCreate.None, so Fisher will not create it on demand."));
            }
        }
    }

    internal static string MissingEventStorageMessage(string tableName, string reason)
        => $"There is no event store table '{tableName}' in this database. {reason} Apply the schema first — "
           + "ApplyAllDatabaseChangesOnStartup() when registering with AddFisher, or "
           + "store.ApplyAllConfiguredChangesToDatabaseAsync() (or the generated DDL) otherwise.";

    internal Weasel.Storage.IProviderGraph Providers
        => Volatile.Read(ref _providers) ?? LazyInitializer.EnsureInitialized(ref _providers, ref _lazyLock,
            () => new ClosedShape.DocumentProviderRegistry(_options));

    Weasel.Storage.IProviderGraph Weasel.Storage.IStorageDatabase.Providers => Providers;

    /// <summary>
    ///     The Hi-Lo sequence backing this document type's numeric identity — the assignment strategy
    ///     Weasel offers for int and long ids.
    /// </summary>
    public Weasel.Core.Sequences.ISequence SequenceFor(Type documentType)
        => SequenceSource.SequenceFor(documentType);

    /// <summary>
    ///     This store's Hi-Lo sequences, one per logical sequence name.
    /// </summary>
    /// <remarks>
    ///     Created once (fisher#762): two factories would be two Hi-Lo instances per sequence, each reserving a block.
    /// </remarks>
    internal SequenceFactory SequenceSource
        => Volatile.Read(ref _sequences) ?? LazyInitializer.EnsureInitialized(ref _sequences, ref _lazyLock,
            () => new SequenceFactory(_options, _dataSource, this));

    DbConnection Weasel.Storage.IStorageDatabase.CreateStorageConnection() => _dataSource.CreateConnection();

    async Task Weasel.Storage.IStorageDatabase.RunSqlAsync(string sql, CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await _dataSource.DisposeAsync().ConfigureAwait(false);
        ReleasePooledConnections();
    }

    /// <summary>
    ///     Return this database's pooled connections to the operating system (fisher#59).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Disposing the data source does not do this, and that was a real leak.</b>
    ///         <c>SqliteDataSource</c> is a factory rather than a pool — it builds a fresh
    ///         <see cref="SqliteConnection" /> on every open — so the pooling is
    ///         Microsoft.Data.Sqlite's own, held in a <em>process-wide</em> registry keyed by connection
    ///         string and untouched by anything Fisher disposes. Measured: 200 tenant databases resolved
    ///         but never used cost no memory and no file handles at all, while 50 that had been used
    ///         once held <b>3.4 file handles each</b> — the <c>.db</c>, <c>-wal</c> and <c>-shm</c> of one
    ///         pooled connection — and still held them after the store had been disposed.
    ///     </para>
    ///     <para>
    ///         <b>This is <c>ClearPool</c>, not <c>ClearAllPools</c>, and the distinction is the whole
    ///         reason it is safe.</b> The banned one disposes every pooled connection in the process, so
    ///         one store's cleanup takes out another's — which is why the conventions forbid it. This one
    ///         names a connection string and touches only that pool. Verified against
    ///         Microsoft.Data.Sqlite 10.0.9 that a connection <em>currently checked out</em> is unharmed:
    ///         it goes on reading and writing, and is discarded rather than re-pooled when it closes. So
    ///         a session still in flight when its store is disposed keeps working, which is the property
    ///         that would otherwise make this an <c>ObjectDisposedException</c> generator.
    ///     </para>
    ///     <para>
    ///         Two stores over one file share that pool, so disposing one releases the other's
    ///         <em>idle</em> connections too. Harmless — they are reopened on demand — and it is what
    ///         building two stores over one file already means.
    ///     </para>
    ///     <para>
    ///         Under the same lock as every open of this pool (fisher#576): clearing a pool runs the
    ///         same leaked-connection scan an open does, and can reclaim a connection mid-open just the
    ///         same. See <see cref="SerializedOpenDataSource" />.
    ///     </para>
    /// </remarks>
    private void ReleasePooledConnections()
    {
        try
        {
            SerializedOpenDataSource.ClearPool(ConnectionString);
        }
        catch (Exception)
        {
            // A connection string the provider will not even parse cannot have a pool to clear, and
            // failing to tidy up must never be what makes disposal throw.
        }
    }

    /// <summary>
    ///     Synchronous disposal, for a container that disposes synchronously.
    /// </summary>
    /// <remarks>
    ///     <see cref="DisposeAsync" /> is the one to prefer, but it cannot be the only one: a
    ///     <c>ServiceProvider</c> disposed through <c>IDisposable</c> refuses outright to dispose a
    ///     service that offers only <see cref="IAsyncDisposable" />, with "type only implements
    ///     IAsyncDisposable". <c>DbDataSource</c> supplies both, so there is nothing to block on here.
    ///     Marten's <c>IDocumentStore</c> declares both for the same reason.
    /// </remarks>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _dataSource.Dispose();
        ReleasePooledConnections();
    }
}
