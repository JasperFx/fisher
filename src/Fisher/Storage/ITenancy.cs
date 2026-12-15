using JasperFx;
using JasperFx.Descriptors;

namespace Fisher.Storage;

/// <summary>
///     Which database a tenant's data lives in (fisher#47, stage 1).
/// </summary>
/// <remarks>
///     <para>
///         <b>Database-per-tenant is arguably SQLite's best tenancy story rather than its worst.</b>
///         The usual objection — provisioning a database per tenant is heavyweight — inverts here: a
///         tenant is a <em>file</em>. Creating one is a file plus a migration, deleting a tenant is
///         deleting a file, backing one up is copying it, and one tenant's data cannot leak into
///         another's because there is no shared table to leak through.
///     </para>
///     <para>
///         And it answers Fisher's sharpest structural constraint. Under conjoined tenancy every tenant
///         contends for one write lock, because there is one file. Under file-per-tenant they write
///         concurrently — which is the only way a multi-tenant Fisher application scales its write
///         throughput at all. That makes this a performance feature as much as an isolation one, which
///         is not true on either sibling.
///     </para>
///     <para>
///         <b>Conjoined tenancy stays, and stays the default.</b> The two are alternatives, as they are
///         on Marten and Polecat, and a store picks one.
///     </para>
///     <para>
///         <b><c>ATTACH</c> is deliberately not part of this.</b> Attaching would let one connection see
///         several tenants, but an attachment has per-connection lifecycle that must be re-established
///         on every pooled checkout — which is exactly what <see cref="FisherTableNaming" /> exists to
///         avoid.
///     </para>
/// </remarks>
public interface ITenancy : IAsyncDisposable, IDisposable
{
    /// <summary>How many databases this store spans, for monitoring tools.</summary>
    DatabaseCardinality Cardinality { get; }

    /// <summary>
    ///     The database a store-level operation uses when no tenant is named.
    /// </summary>
    FisherDatabase Default { get; }

    /// <summary>The database holding one tenant's data.</summary>
    FisherDatabase DatabaseFor(string tenantId);

    /// <summary>
    ///     The database holding one tenant's data, only if that tenant already exists (fisher#390).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         What every diagnostic, explorer and monitoring path resolves through, where a session
    ///         resolves through <see cref="DatabaseFor" />. The difference matters only under
    ///         <see cref="DynamicTenancy" /> over a source that answers for any id: there
    ///         <see cref="DatabaseFor" /> registers the tenant and its first connection creates the file
    ///         and migrates it, which is the point for a session and a defect for a read-only call.
    ///         An unknown tenant throws <see cref="UnknownTenantException" /> here instead.
    ///     </para>
    ///     <para>
    ///         Default-implemented as <see cref="DatabaseFor" />: the fixed tenancies already refuse an
    ///         unknown id, and this interface is public.
    ///     </para>
    /// </remarks>
    FisherDatabase ExistingDatabaseFor(string tenantId) => DatabaseFor(tenantId);

    /// <summary>
    ///     The spelling of <paramref name="tenantId" /> this tenancy knows the tenant by — what a row is
    ///     stamped with and what a tenant predicate matches (fisher#393).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A tenancy resolves tenant ids case-insensitively, so <c>"ACME"</c> reaches the database
    ///         configured for <c>acme</c>. The rows inside it are stamped and filtered by
    ///         <c>tenant_id</c> under SQLite's case-sensitive default collation, though. So under sharded
    ///         tenancy a session opened as <c>"ACME"</c> wrote rows that a session opened as
    ///         <c>"acme"</c> could not see: a third tenant hiding inside acme's file. Normalising to
    ///         the configured spelling once the lookup has matched keeps "ACME reaches acme" and makes
    ///         it true all the way down.
    ///     </para>
    ///     <para>
    ///         Default-implemented as the id unchanged, which is right for <see cref="DefaultTenancy" />.
    ///         It has no configured set of tenants, so <c>ACME</c> and <c>acme</c> are two tenants there,
    ///         consistently.
    ///     </para>
    /// </remarks>
    string TenantIdFor(string tenantId) => tenantId;

    /// <summary>Every database this store spans.</summary>
    IReadOnlyList<FisherDatabase> AllDatabases();

    /// <summary>
    ///     The files this tenancy has more than one tenant sharing, if any (fisher#257).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Sharded tenancy is the configuration this answers about</b> — several tenants
    ///         co-located in one file, which fisher#252 established works and made
    ///         <see cref="SeparateDatabaseTenancy" /> build one database per <em>file</em> to support.
    ///         It is safe only while everything stored in that file can be told apart by tenant, and
    ///         <see cref="SharedFileTenancyGuard" /> is what holds a store to that.
    ///     </para>
    ///     <para>
    ///         <b>A default interface method returning empty, rather than a member every implementation
    ///         must write.</b> <see cref="ITenancy" /> is public and implementable outside this
    ///         repository, so adding an abstract member would be a breaking change — the same reason
    ///         fisher#172 adapted onto <c>IDatabaseSource</c> rather than widening this interface. The
    ///         empty default is also the safe one: a tenancy Fisher does not know about is read as
    ///         sharing nothing, so the guard refuses nothing it cannot see rather than guessing.
    ///     </para>
    /// </remarks>
    IReadOnlyList<SharedTenantFile> SharedFiles() => [];
}

/// <summary>
///     One database file and the tenants sharing it (fisher#257).
/// </summary>
/// <param name="ConnectionString">
///     The connection string the file is opened with: the first one configured, when the tenants spell the
///     file differently (fisher#726).
/// </param>
/// <param name="TenantIds">Every tenant resolving to it — always more than one, or it is not shared.</param>
public sealed record SharedTenantFile(string ConnectionString, IReadOnlyList<string> TenantIds)
{
    /// <summary>
    ///     The file itself, for a message a reader can act on.
    /// </summary>
    /// <remarks>
    ///     The <c>Data Source</c> rather than the whole connection string: the path is the part that
    ///     identifies the file, and the rest is pragma and pooling noise that makes an error message
    ///     harder to read rather than more precise.
    /// </remarks>
    public string DataSource
    {
        get
        {
            try
            {
                return new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(ConnectionString).DataSource;
            }
            catch (Exception)
            {
                // A connection string Fisher did not parse is still worth naming; the guard's message
                // is better with something in it than with nothing.
                return ConnectionString;
            }
        }
    }
}

/// <summary>
///     One database for every tenant — today's behaviour, and what a store gets unless it says
///     otherwise.
/// </summary>
/// <remarks>
///     Under this tenancy a tenant id is a <em>column value</em> (conjoined) or nothing at all
///     (single-tenant); either way there is one file, and <see cref="DatabaseFor" /> ignores its
///     argument. That is why the daemon's <c>IEventDatabase</c> parameters have always been ignorable.
/// </remarks>
public sealed class DefaultTenancy : ITenancy
{
    private readonly FisherDatabase _database;

    internal DefaultTenancy(StoreOptions options) => _database = new FisherDatabase(options);

    public DatabaseCardinality Cardinality => DatabaseCardinality.Single;

    public FisherDatabase Default => _database;

    public FisherDatabase DatabaseFor(string tenantId) => _database;

    public IReadOnlyList<FisherDatabase> AllDatabases() => [_database];

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    public void Dispose() => _database.Dispose();
}

/// <summary>
///     A database file per tenant, named at configuration time (fisher#47, stage 1).
/// </summary>
/// <remarks>
///     <para>
///         Tenants are fixed when the store is built. Adding, enabling and disabling them at runtime —
///         and the daemon picking a new one up without a restart — is stage 3
///         (<see href="https://github.com/JasperFx/fisher/issues/58">fisher#58</see>); running the
///         async daemon across several databases is stage 2
///         (<see href="https://github.com/JasperFx/fisher/issues/57">fisher#57</see>). <b>A store
///         configured this way and running the daemon projects the default database only</b>, and says
///         so rather than silently projecting one tenant's events into every tenant's documents.
///     </para>
///     <para>
///         <b>Each tenant's file has its own connection pool and its own PRAGMA application</b>, which
///         comes for free from <c>SqliteDataSource</c> — so WAL, busy timeout and foreign-key
///         enforcement are per file with nothing said. The cost is that
///         <see cref="StoreOptions.MaxPoolSize" /> sizes each tenant's pool rather than the store's, and
///         a store with a hundred tenants can hold a hundred pools' worth of connections.
///     </para>
/// </remarks>
public sealed class SeparateDatabaseTenancy : ITenancy
{
    private readonly Dictionary<string, FisherDatabase> _databases;
    private readonly FisherDatabase _default;

    internal SeparateDatabaseTenancy(StoreOptions options, TenantDatabases configured)
    {
        _databases = new Dictionary<string, FisherDatabase>(StringComparer.OrdinalIgnoreCase);
        _spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ⚠️ ONE FisherDatabase PER FILE, not per tenant (fisher#252). Two tenants may name the same
        // connection string — that is *sharded* tenancy, a pool of files with tenants co-located in
        // each, and it is a configuration this class did not originally contemplate because
        // fisher#47's whole framing is "a tenant is a file".
        //
        // Keying on the file rather than the tenant is what makes the shared case correct rather than
        // merely deduplicated, and it fixes three things at once:
        //
        //   - AllDatabases() reports the files there are. A fan-out over it — GetRecentStreamsAsync is
        //     the one that shows — otherwise reads a shared file once per co-located tenant and
        //     returns every stream in it that many times.
        //   - One SqliteDataSource and therefore one connection pool per file, where per-tenant
        //     instances meant N pools over one file. On SQLite a pool is file handles.
        //   - TenantId is null for a shared file, which is the honest answer and is load-bearing:
        //     "the file is the tenant" is true for database-per-tenant and false for sharding, and
        //     every reader that stamps a row with the file's tenant (fisher#240's explorer fan-out)
        //     is already written to defer to the row's own tenant_id column when it is null.
        //
        // So the explorer needed no change for this at all -- see GetRecentStreamsAsync, whose
        // `database.TenantId is null` branch was correct all along and was simply unreachable.
        //
        // fisher#726: "the file" is the database the connection string opens, not its text. Grouped by
        // text, ./tenants/acme.db and tenants/acme.db were two files, so the tenants writing it got a
        // FisherDatabase each and past fisher#257's guard. SqliteDatabaseIdentity has the rules. A file
        // two tenants spell differently is opened with the first spelling configured.
        var byFile = new Dictionary<string, FisherDatabase>(StringComparer.Ordinal);
        var tenantsPerFile = new Dictionary<string, (string ConnectionString, List<string> Tenants)>(
            StringComparer.Ordinal);

        foreach (var (tenantId, connectionString) in configured.Resolve(options))
        {
            var file = SqliteDatabaseIdentity.KeyFor(connectionString);
            if (!tenantsPerFile.TryGetValue(file, out var entry))
            {
                entry = (connectionString, []);
                tenantsPerFile[file] = entry;
            }

            entry.Tenants.Add(tenantId);
        }

        foreach (var (file, (connectionString, tenants)) in tenantsPerFile)
        {
            // A file with exactly one tenant keeps that tenant's id as BOTH its identifier and its
            // TenantId, which is what fisher#57's daemon routing and fisher#240's stream attribution
            // read. A shared file cannot honestly answer either, so it takes a name derived from the
            // tenants that share it and reports no tenant of its own.
            var database = tenants.Count == 1
                ? new FisherDatabase(options, connectionString, tenants[0], tenants[0])
                : new FisherDatabase(options, connectionString,
                    string.Join("+", tenants.OrderBy(x => x, StringComparer.Ordinal)));

            // fisher#698: Weasel's tenant ids are what Describe() copies into the descriptor, and what JasperFx's
            // `projections rebuild/run -t {tenant}` matches a tenant against. Left empty, -t found no database.
            // fisher#763: through Weasel's thread-safe AddTenantId rather than the obsolete TenantIds list.
            foreach (var tenantId in tenants.OrderBy(x => x, StringComparer.Ordinal))
            {
                database.AddTenantId(tenantId);
            }

            byFile[file] = database;

            foreach (var tenantId in tenants)
            {
                _databases[tenantId] = database;
                _spellings[tenantId] = tenantId;
            }
        }

        // The store still needs a database for operations that name no tenant — applying the schema
        // reaches every one of them, but building a store must not fail because nothing has been
        // stored yet. The default tenant's file is it, created like any other.
        _default = _databases.TryGetValue(StorageConstants.DefaultTenantId, out var main)
            ? main
            : byFile.Values.FirstOrDefault()
              ?? throw new InvalidOperationException(
                  "MultiTenantedDatabases was configured with no tenants. Add at least one with "
                  + "AddTenant(tenantId, connectionString) or AddTenants(...), or drop the call and use "
                  + "conjoined tenancy.");

        _files = byFile.Values.ToList();

        _sharedFiles = tenantsPerFile.Values
            .Where(x => x.Tenants.Count > 1)
            .Select(x => new SharedTenantFile(x.ConnectionString,
                x.Tenants.OrderBy(t => t, StringComparer.Ordinal).ToList()))
            .ToList();
    }

    private readonly List<FisherDatabase> _files;
    private readonly List<SharedTenantFile> _sharedFiles;
    private readonly Dictionary<string, string> _spellings;

    /// <inheritdoc cref="ITenancy.TenantIdFor" />
    /// <remarks>The spelling the tenant was configured with, whatever casing the caller used.</remarks>
    public string TenantIdFor(string tenantId)
        => _spellings.TryGetValue(tenantId, out var configured) ? configured : tenantId;

    public DatabaseCardinality Cardinality => DatabaseCardinality.StaticMultiple;

    public FisherDatabase Default => _default;

    /// <remarks>
    ///     <b>An unknown tenant throws rather than falling back to the default.</b> Falling back would
    ///     write one tenant's data into another's file, which is the one failure database-per-tenant
    ///     exists to make impossible — and it would be silent. Stage 3 is what makes a tenant appear
    ///     without a restart; until then the set is what was configured.
    /// </remarks>
    public FisherDatabase DatabaseFor(string tenantId)
        => _databases.TryGetValue(tenantId, out var database)
            ? database
            : throw new UnknownTenantException(tenantId, _databases.Keys);

    /// <remarks>
    ///     <b>The files, not the tenants</b> — see the constructor. Under database-per-tenant the two
    ///     are the same list; under sharding they are not, and a caller fanning out over the tenants
    ///     would read each shared file once per tenant co-located in it.
    /// </remarks>
    public IReadOnlyList<FisherDatabase> AllDatabases() => _files;

    /// <remarks>
    ///     Computed once, from the configured map — the tenant set here is fixed when the store is
    ///     built, so this is exhaustive rather than a snapshot.
    /// </remarks>
    public IReadOnlyList<SharedTenantFile> SharedFiles() => _sharedFiles;

    public async ValueTask DisposeAsync()
    {
        foreach (var database in _files)
        {
            await database.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        foreach (var database in _files)
        {
            database.Dispose();
        }
    }
}

/// <summary>
///     Tenants that come and go while the store is running (fisher#58, stage 3).
/// </summary>
/// <remarks>
///     <para>
///         <b>The shape stage 1 was built towards.</b> <see cref="SeparateDatabaseTenancy" /> takes its
///         tenants at configuration time and refuses everything else; this asks an
///         <see cref="ITenantSource" /> instead, so a tenant that did not exist when the store was built
///         resolves anyway — and its file and schema are created the first time anything connects to it.
///     </para>
///     <para>
///         <b>Viable here in a way it is not on either sibling.</b> Provisioning is a file plus a
///         migration; on PostgreSQL or SQL Server the same act is a CREATE DATABASE, which is why
///         Marten's and Polecat's equivalents lean on a master table an operator populates deliberately.
///     </para>
///     <para>
///         <b>Databases are cached and never evicted, and that is a known bound rather than an
///         oversight.</b> <see cref="StoreOptions.MaxPoolSize" /> sizes <em>each</em> tenant's pool, so a
///         process that has served a thousand tenants holds a thousand pools. Evicting an idle one means
///         disposing a <see cref="FisherDatabase" /> whose connections may still be in use, which is a
///         worse failure than the memory it saves — so it is measured and filed
///         (<see href="https://github.com/JasperFx/fisher/issues/59">fisher#59</see>) rather than
///         guessed at.
///     </para>
///     <para>
///         <b>Held to fisher#257's shared-file guard, at startup and at every registration</b>
///         (fisher#733). Two tenants whose registrations open one SQLite file write one set of tables, so
///         unless the events are conjoined and every document type is <c>MultiTenanted()</c>, nothing in the
///         file tells their rows apart. The file is compared with <see cref="SqliteDatabaseIdentity.KeyFor" />,
///         as <see cref="SeparateDatabaseTenancy" /> compares it, so <c>./a.db</c> and <c>a.db</c> are one
///         file. See <see cref="SharedFiles" /> for where each check runs.
///     </para>
///     <para>
///         <b>One <see cref="FisherDatabase" /> per file, not per tenant</b> (fisher#737), as fisher#252 made
///         <see cref="SeparateDatabaseTenancy" /> build them. Tenants sharing a file share its database, so
///         <see cref="AllDatabases" /> reports the file once, it has one connection pool, and the daemon
///         projects it once. A shared database reports no <see cref="FisherDatabase.TenantId" />, and
///         <see cref="TenantIdFor" /> keeps each tenant's spelling with the tenant instead. Revoking or
///         forgetting a tenant disposes the database only when no other resolved tenant still uses it.
///     </para>
/// </remarks>
public sealed class DynamicTenancy : ITenancy
{
    private readonly StoreOptions _options;
    private readonly ITenantSource _source;

    // Every resolved tenant, with the spelling the source answered with and the database it resolves to. The
    // hot path: DatabaseFor, ExistingDatabaseFor and TenantIdFor read it without a lock. Written only under
    // _registering, so it always agrees with _databasesByKey.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ResolvedTenant> _tenants =
        new(StringComparer.OrdinalIgnoreCase);

    // fisher#733. The tenants whose file this tenancy knows, and the same tenants grouped by file, in the
    // order they became known. Guarded by _registering, which a registration takes only on a cache miss,
    // so DatabaseFor's hot path stays a lock-free read.
    private readonly object _registering = new();
    private readonly Dictionary<string, KnownTenant> _knownTenants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<KnownTenant>> _tenantsByFile = new(StringComparer.Ordinal);
    private IReadOnlyList<SharedTenantFile> _sharedFiles = [];
    private bool _guardingRegistrations;

    // fisher#737. One FisherDatabase per file, with the tenants resolved to it, keyed by databaseKeyFor. Under
    // _registering. _allDatabases is its published snapshot, replaced rather than mutated.
    private readonly Dictionary<string, TenantDatabase> _databasesByKey = new(StringComparer.Ordinal);
    private FisherDatabase[] _allDatabases = [];

    // fisher#737. Files that have held more than one tenant in this process. Under _registering.
    private readonly HashSet<string> _sharedBefore = new(StringComparer.Ordinal);

    // fisher#761. A resolve reads the source outside _registering and registers under it, so a revoke can land in
    // between and the resolve would register the tenant it had just revoked. Every revoke takes the next number
    // and records it against the tenant; a resolve notes the number before it asks the source, and register
    // refuses a registration read before the tenant's last revoke. Written under _registering, read without it
    // only to take that note. One entry per tenant ever revoked in this process.
    private long _revocations;
    private readonly Dictionary<string, long> _revokedAt = new(StringComparer.OrdinalIgnoreCase);

    private sealed record KnownTenant(string TenantId, string FileKey, string ConnectionString);

    private sealed record ResolvedTenant(string TenantId, FisherDatabase Database, string DatabaseKey);

    private sealed class TenantDatabase(FisherDatabase database)
    {
        public FisherDatabase Database { get; } = database;
        public HashSet<string> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal DynamicTenancy(StoreOptions options, ITenantSource source)
    {
        _options = options;
        _source = source;

        // fisher#763: the registry's control-table DDL goes to the store's migration logger, read now that the
        // options are final (see MasterTableTenantSource's constructor).
        if (source is MasterTableTenantSource registry)
        {
            registry.MigrationLogger = options.MigrationLogger;
        }

        // Without this a suspension only takes effect for a tenant nothing has resolved yet, because
        // DatabaseFor answers from the cache below and never asks the source again — see
        // ITenantSource.OnTenantRevoked. Disposed synchronously rather than through
        // ForgetTenantAsync's async path, because a source revokes from a synchronous method; the
        // difference is only that a pooled connection's close is not awaited, and clearing the pool
        // leaves a checked-out connection working either way.
        //
        // fisher#733: a revoked tenant stops counting against the shared-file guard too. Suspended or
        // removed, it is not routable, and resolving it again checks it again.
        //
        // fisher#737: the database is disposed only when this was the last tenant using it. Another tenant
        // in the same file keeps the database, its pool and its daemon.
        source.OnTenantRevoked = tenantId =>
        {
            FisherDatabase? orphaned;
            lock (_registering)
            {
                // fisher#761: before anything else, so a resolve that read the source before this revoke and has
                // not registered yet finds it inside register and asks again.
                _revokedAt[tenantId] = Interlocked.Increment(ref _revocations);

                forget(tenantId);
                release(tenantId, out orphaned);
            }

            orphaned?.Dispose();
        };

        // fisher#733: the tenants a source can list without I/O are known before anything resolves them,
        // so the guard DocumentStore's constructor runs over SharedFiles() sees them as it sees a configured
        // tenant. A registry's control table is read by the first refresh, which registers, and so checks,
        // every tenant in it.
        lock (_registering)
        {
            foreach (var registration in knownWithoutIo(source))
            {
                if (registration.IsActive)
                {
                    know(registration, SqliteDatabaseIdentity.KeyFor(registration.ConnectionString));
                }
            }
        }
    }

    private static IEnumerable<TenantRegistration> knownWithoutIo(ITenantSource source) => source switch
    {
        InMemoryTenantSource inMemory => inMemory.Registrations,
        MasterTableTenantSource registry => registry.SeededRegistrations(),

        // DirectoryTenantSource derives one file per tenant id, and enumerating it is a directory read. A
        // source Fisher does not know has no listing without I/O; its tenants are checked as they register.
        _ => []
    };

    /// <summary>
    ///     The source this tenancy asks. Exposed so an application can reach a source it did not keep a
    ///     reference to — <see cref="MasterTableTenantSource" />'s runtime lifecycle in particular.
    /// </summary>
    public ITenantSource Source => _source;

    public DatabaseCardinality Cardinality => DatabaseCardinality.DynamicMultiple;

    /// <summary>
    ///     The database a store-level operation uses when no tenant is named.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The default tenant's, resolved like any other — there is no store-level file under this
    ///         tenancy, so a store-level connection string would name a database nothing writes to.
    ///     </para>
    ///     <para>
    ///         <b>A source therefore has to be able to answer for the default tenant</b>, and this is
    ///         read while the store is being built rather than lazily, so a source that cannot says so
    ///         at construction instead of at the first store-level operation.
    ///         <see cref="DirectoryTenantSource" /> answers for any tenant id and needs nothing;
    ///         <see cref="InMemoryTenantSource" /> has to have it registered.
    ///     </para>
    /// </remarks>
    public FisherDatabase Default
    {
        get
        {
            while (true)
            {
                var seen = revocationsSeen();
                if (!_source.TryFind(StorageConstants.DefaultTenantId, out var registration))
                {
                    break;
                }

                if (Register(registration, seen) is { } database)
                {
                    return database;
                }
            }

            throw new InvalidOperationException(
                $"This store's ITenantSource does not know the default tenant '{StorageConstants.DefaultTenantId}', "
                + "and a database-per-tenant store has no store-level file to fall back on — so there is "
                + "nothing for an operation that names no tenant to run against. Register it "
                + $"(source.Add(\"{StorageConstants.DefaultTenantId}\", connectionString)), seed it "
                + "under MultiTenantedDatabasesInRegistry(...) with "
                + "SeedDatabases.RegisterDefault(connectionString), or use "
                + "MultiTenantedDatabasesInDirectory(...), whose convention answers for any tenant id.");
        }
    }

    /// <remarks>
    ///     An unknown tenant still throws, and a suspended one throws something different. Falling back
    ///     to another tenant's file is the one failure this tenancy exists to make impossible, and the
    ///     two failures are told apart because "switched off" and "never heard of it" are different
    ///     operational situations.
    /// </remarks>
    public FisherDatabase DatabaseFor(string tenantId)
    {
        while (true)
        {
            if (_tenants.TryGetValue(tenantId, out var cached))
            {
                return cached.Database;
            }

            var seen = revocationsSeen();

            if (!_source.TryFind(tenantId, out var registration))
            {
                throw new UnknownTenantException(tenantId, _tenants.Keys);
            }

            if (!registration.IsActive)
            {
                throw new DisabledTenantException(tenantId);
            }

            // Null when the tenant was revoked after the source answered (fisher#761): ask it again, and it now
            // answers for the revoke.
            if (Register(registration, seen) is { } database)
            {
                return database;
            }
        }
    }

    /// <inheritdoc cref="ITenancy.TenantIdFor" />
    /// <remarks>
    ///     The spelling the tenant was registered under, which is what the source answered with. Its cache is
    ///     case-insensitive, so this is the one spelling every casing of the id shares. Kept with the tenant
    ///     rather than read from its database (fisher#737): a database two tenants share has no tenant of its
    ///     own to read it from, as <see cref="SeparateDatabaseTenancy" /> keeps it for a shared file.
    /// </remarks>
    public string TenantIdFor(string tenantId)
        => _tenants.TryGetValue(tenantId, out var resolved) ? resolved.TenantId : tenantId;

    /// <summary>
    ///     A tenant's database without provisioning one for an id the source has never seen (fisher#390).
    /// </summary>
    /// <remarks>
    ///     A tenant this store has already resolved is answered from the cache, so a tenant a session
    ///     created a moment ago is visible at once. Otherwise the source is asked through
    ///     <see cref="ITenantSource.TryFindExisting" />, which for the directory convention means "the
    ///     file exists". Suspension is honoured exactly as <see cref="DatabaseFor" /> honours it.
    /// </remarks>
    public FisherDatabase ExistingDatabaseFor(string tenantId)
    {
        while (true)
        {
            if (_tenants.TryGetValue(tenantId, out var cached))
            {
                return cached.Database;
            }

            var seen = revocationsSeen();

            if (!_source.TryFindExisting(tenantId, out var registration))
            {
                throw new UnknownTenantException(tenantId, _tenants.Keys);
            }

            if (!registration.IsActive)
            {
                throw new DisabledTenantException(tenantId);
            }

            // As in DatabaseFor (fisher#761).
            if (Register(registration, seen) is { } database)
            {
                return database;
            }
        }
    }

    /// <summary>
    ///     Pull every tenant the source knows about into this store, creating a database for each.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         What the daemon calls to find tenants that have appeared since it started, and what
    ///         <c>AllDatabases</c> reports from. Sessions do not need it — <see cref="DatabaseFor" /> resolves
    ///         a tenant the moment it is asked for.
    ///     </para>
    ///     <para>
    ///         <b>A tenant refused by fisher#257's shared-file guard does not stop the others</b>
    ///         (fisher#733). Every tenant that passes is registered, and then the first refusal is thrown,
    ///         so the caller hears about it: a host's startup fails with it, and the daemon's tenant poll
    ///         logs it every tick until the registration is corrected.
    ///     </para>
    ///     <para>
    ///         A tenant revoked while the source was being listed is skipped rather than registered from the
    ///         stale list (fisher#761). The next refresh registers it if it is active again by then.
    ///     </para>
    /// </remarks>
    public async ValueTask RefreshAsync(CancellationToken token = default)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? firstRefusal = null;

        var seen = revocationsSeen();

        foreach (var registration in await _source.AllAsync(token).ConfigureAwait(false))
        {
            if (registration.IsActive && register(registration, seen, out var refusal) is null)
            {
                firstRefusal ??= refusal;
            }
        }

        firstRefusal?.Throw();
    }

    /// <summary>
    ///     The revoke count to note before asking the source for a registration (fisher#761).
    /// </summary>
    private long revocationsSeen() => Interlocked.Read(ref _revocations);

    /// <returns>The tenant's database, or null when it was revoked after the source answered (fisher#761).</returns>
    private FisherDatabase? Register(TenantRegistration registration, long revocationsSeen)
    {
        var database = register(registration, revocationsSeen, out var refusal);
        refusal?.Throw();

        return database;
    }

    /// <param name="revocationsSeen">
    ///     The revoke count noted before the source was asked for <paramref name="registration" /> (fisher#761).
    /// </param>
    /// <returns>
    ///     The tenant's database; or null with the guard's refusal when it may not have one; or null and no refusal
    ///     when the tenant was revoked after the source answered, so the registration is stale.
    /// </returns>
    private FisherDatabase? register(TenantRegistration registration, long revocationsSeen,
        out System.Runtime.ExceptionServices.ExceptionDispatchInfo? refusal)
    {
        refusal = null;

        if (_tenants.TryGetValue(registration.TenantId, out var cached))
        {
            return cached.Database;
        }

        lock (_registering)
        {
            if (_tenants.TryGetValue(registration.TenantId, out cached))
            {
                return cached.Database;
            }

            // fisher#761: revoked after the source answered. Registering now would bring back a tenant the source
            // has switched off, and nothing would revoke it again.
            if (_revokedAt.TryGetValue(registration.TenantId, out var revokedAt) && revokedAt > revocationsSeen)
            {
                return null;
            }

            var file = SqliteDatabaseIdentity.KeyFor(registration.ConnectionString);

            // fisher#733: checked before the database exists, so a refused tenant never gets one.
            if (_guardingRegistrations && sharedWith(registration, file) is { } shared)
            {
                try
                {
                    SharedFileTenancyGuard.AssertTenantsSharingAFileCanBeToldApart(_options, shared);
                }
                catch (InvalidOperationException e)
                {
                    refusal = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
                    return null;
                }
            }

            // fisher#737: one database per file. A tenant over a file another tenant already resolved joins
            // that tenant's database, so the file has one connection pool, appears once in AllDatabases() and
            // gets one daemon. A private in-memory database stays one per tenant; see databaseKeyFor.
            var key = databaseKeyFor(file, registration.TenantId);
            if (_databasesByKey.TryGetValue(key, out var entry))
            {
                entry.Tenants.Add(registration.TenantId);
                entry.Database.AddTenantId(registration.TenantId);
                entry.Database.ShareAmongTenants();
                _sharedBefore.Add(key);
            }
            else
            {
                entry = new TenantDatabase(buildDatabase(registration, file, key));
                entry.Tenants.Add(registration.TenantId);

                // fisher#698: what the descriptor lists, and what `projections -t {tenant}` matches. fisher#763:
                // Weasel's AddTenantId, which Describe() reads back as a snapshot without this tenancy's lock.
                entry.Database.AddTenantId(registration.TenantId);

                _databasesByKey[key] = entry;
                _allDatabases = _databasesByKey.Values.Select(x => x.Database).ToArray();
            }

            know(registration, file);
            _tenants[registration.TenantId] = new ResolvedTenant(registration.TenantId, entry.Database, key);

            return entry.Database;
        }
    }

    /// <summary>
    ///     Which database a tenant over <paramref name="file" /> resolves to (fisher#737).
    /// </summary>
    /// <remarks>
    ///     The file itself, as <see cref="SeparateDatabaseTenancy" /> groups its tenants, except for a private
    ///     in-memory database. Each <see cref="FisherDatabase" /> holds its own of those, so two tenants over
    ///     <c>:memory:</c> have never shared anything here and still do not.
    /// </remarks>
    private static string databaseKeyFor(string file, string tenantId)
        => SqliteDatabaseIdentity.IsSharedAcrossDatabases(file)
            ? file
            : "tenant:" + tenantId.ToUpperInvariant() + "|" + file;

    /// <summary>
    ///     The database for the first tenant resolved over a file. Under <c>_registering</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>A file with one tenant is that tenant's database</b>, named for it and reporting it as its
    ///         <see cref="FisherDatabase.TenantId" />, as it always was.
    ///     </para>
    ///     <para>
    ///         <b>A file other known tenants also name is built shared</b>, the way
    ///         <see cref="SeparateDatabaseTenancy" /> builds one: named for every tenant known over it, joined
    ///         with <c>+</c>, and with no tenant of its own. That covers the tenants a source lists without I/O
    ///         before any of them resolves. A tenant that only appears later joins the database it finds, which
    ///         then stops claiming a tenant (<see cref="FisherDatabase.ShareAmongTenants" />) and keeps its name,
    ///         because the daemon running over it is keyed by that name.
    ///     </para>
    ///     <para>
    ///         A file that held two tenants earlier in this process is built shared even when only one comes
    ///         back, because the other tenant's rows are still in it.
    ///     </para>
    /// </remarks>
    private FisherDatabase buildDatabase(TenantRegistration registration, string file, string key)
    {
        var sharers = new List<string> { registration.TenantId };
        if (SqliteDatabaseIdentity.IsSharedAcrossDatabases(file) && _tenantsByFile.TryGetValue(file, out var known))
        {
            sharers.AddRange(known.Select(x => x.TenantId)
                .Where(x => !string.Equals(x, registration.TenantId, StringComparison.OrdinalIgnoreCase)));
        }

        // Nothing applied this file's schema at startup, because it may not have existed then.
        if (sharers.Count == 1 && !_sharedBefore.Contains(key))
        {
            return new FisherDatabase(_options, registration.ConnectionString, registration.TenantId,
                registration.TenantId) { MigratesOnFirstUse = true };
        }

        _sharedBefore.Add(key);

        return new FisherDatabase(_options, registration.ConnectionString,
                string.Join("+", sharers.OrderBy(x => x, StringComparer.Ordinal)))
            { MigratesOnFirstUse = true };
    }

    /// <summary>
    ///     Drop a resolved tenant from the cache and from its database's tenants. Under <c>_registering</c>.
    /// </summary>
    /// <param name="orphaned">
    ///     The database, when this was the last tenant using it, for the caller to dispose outside the lock.
    /// </param>
    /// <returns>False when this tenancy had not resolved the tenant.</returns>
    private bool release(string tenantId, out FisherDatabase? orphaned)
    {
        orphaned = null;

        if (!_tenants.TryRemove(tenantId, out var resolved))
        {
            return false;
        }

        var database = _databasesByKey[resolved.DatabaseKey];
        database.Tenants.Remove(tenantId);
        database.Database.RemoveTenantId(tenantId, StringComparison.OrdinalIgnoreCase);

        if (database.Tenants.Count == 0)
        {
            _databasesByKey.Remove(resolved.DatabaseKey);
            _allDatabases = _databasesByKey.Values.Select(x => x.Database).ToArray();
            orphaned = database.Database;
        }

        return true;
    }

    /// <summary>
    ///     The file <paramref name="registration" /> would share, with every tenant sharing it, or null.
    /// </summary>
    private SharedTenantFile? sharedWith(TenantRegistration registration, string file)
    {
        if (!SqliteDatabaseIdentity.IsSharedAcrossDatabases(file)
            || !_tenantsByFile.TryGetValue(file, out var tenants))
        {
            return null;
        }

        var others = tenants
            .Where(x => !string.Equals(x.TenantId, registration.TenantId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return others.Count == 0
            ? null
            : new SharedTenantFile(others[0].ConnectionString,
                others.Select(x => x.TenantId).Append(registration.TenantId)
                    .OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    // Both under _registering.
    private void know(TenantRegistration registration, string file)
    {
        if (_knownTenants.TryGetValue(registration.TenantId, out var known))
        {
            if (known.FileKey == file)
            {
                return;
            }

            forget(registration.TenantId);
        }

        var tenant = new KnownTenant(registration.TenantId, file, registration.ConnectionString);
        _knownTenants[registration.TenantId] = tenant;

        // A private in-memory database is one per FisherDatabase here, so it is shared with nobody.
        if (!SqliteDatabaseIdentity.IsSharedAcrossDatabases(file))
        {
            return;
        }

        if (!_tenantsByFile.TryGetValue(file, out var tenants))
        {
            tenants = [];
            _tenantsByFile[file] = tenants;
        }

        tenants.Add(tenant);

        if (tenants.Count > 1)
        {
            publishSharedFiles();
        }
    }

    private void forget(string tenantId)
    {
        if (!_knownTenants.Remove(tenantId, out var known)
            || !_tenantsByFile.TryGetValue(known.FileKey, out var tenants))
        {
            return;
        }

        var wasShared = tenants.Count > 1;
        tenants.RemoveAll(x => string.Equals(x.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));
        if (tenants.Count == 0)
        {
            _tenantsByFile.Remove(known.FileKey);
        }

        if (wasShared)
        {
            publishSharedFiles();
        }
    }

    // Rebuilt only when a shared file gains or loses a tenant, so registering a tenant with a file of its
    // own, the ordinary case, costs nothing here.
    private void publishSharedFiles()
    {
        _sharedFiles = _tenantsByFile.Values
            .Where(x => x.Count > 1)
            .Select(x => new SharedTenantFile(x[0].ConnectionString,
                x.Select(t => t.TenantId).OrderBy(t => t, StringComparer.Ordinal).ToList()))
            .ToList();

        // What a session reads at table provisioning for a document type mapped after startup.
        _options.SharedTenantFiles = _sharedFiles;
    }

    /// <summary>
    ///     The files shared by the tenants this tenancy knows right now (fisher#733).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>A snapshot, not the whole answer, because the tenant set can change.</b> When the store is
    ///         built it holds the tenants a source lists without I/O (every tenant of an
    ///         <see cref="InMemoryTenantSource" />, a registry's seeded tenants) and the default tenant, and
    ///         <c>DocumentStore</c>'s constructor runs fisher#257's guard over it exactly as it does for
    ///         <see cref="SeparateDatabaseTenancy" />. From then on each tenant is checked as it registers,
    ///         through <see cref="DatabaseFor" />, <see cref="ExistingDatabaseFor" /> or
    ///         <see cref="RefreshAsync" />, against every tenant known by then, and refused with the same
    ///         exception and message before it gets a database. The tenant already using the file keeps it.
    ///     </para>
    ///     <para>
    ///         <b>A tenant counts until it is revoked</b>, suspended or removed from its source.
    ///         <see cref="ForgetTenantAsync" /> releases connections and does not remove a tenant, so a
    ///         forgotten tenant still counts.
    ///     </para>
    /// </remarks>
    public IReadOnlyList<SharedTenantFile> SharedFiles() => _sharedFiles;

    /// <summary>
    ///     Start checking each registration against fisher#257's guard. Called once the store's
    ///     configuration is final and the constructor's own check has passed, since the default tenant is
    ///     registered before either.
    /// </summary>
    internal void GuardRegistrations()
    {
        lock (_registering)
        {
            _guardingRegistrations = true;
        }
    }

    /// <remarks>
    ///     <para>
    ///         Only the tenants this store has actually resolved. <see cref="RefreshAsync" /> is what makes
    ///         that the whole set the source knows about.
    ///     </para>
    ///     <para>
    ///         <b>The files, not the tenants</b> (fisher#737), as <see cref="SeparateDatabaseTenancy" /> reports
    ///         them: two tenants sharing a file are one entry, so a fan-out over this reads the file once and
    ///         the daemon builds one daemon for it.
    ///     </para>
    /// </remarks>
    public IReadOnlyList<FisherDatabase> AllDatabases() => Volatile.Read(ref _allDatabases);

    /// <summary>
    ///     Release a tenant this process is finished with, returning its pooled connections to the
    ///     operating system (fisher#59).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Explicit rather than automatic, and the measurement is why.</b> A tenant resolved but
    ///         never used costs no memory and no file handles — so evicting on idleness would buy
    ///         nothing for the case it was imagined for. What does cost is a tenant that has been
    ///         <em>used</em>: Microsoft.Data.Sqlite keeps a pooled connection per connection string, and
    ///         that is three file handles apiece (<c>.db</c>, <c>-wal</c>, <c>-shm</c>). A process
    ///         serving thousands of tenants over its lifetime accumulates them.
    ///     </para>
    ///     <para>
    ///         A timer cannot know whether a tenant is finished or merely quiet, and re-resolving one is
    ///         nearly free, so the judgement is left with the caller who actually knows — the shape
    ///         fisher#59 called option two. Nothing breaks if it is never called: this is a way to
    ///         return resources early, not a requirement.
    ///     </para>
    ///     <para>
    ///         <b>Safe against a session still using the tenant.</b> Disposal clears that connection
    ///         string's pool, which leaves a checked-out connection working and merely stops it being
    ///         re-pooled — see <see cref="FisherDatabase.Dispose" />. The tenant resolves again on the
    ///         next request; its file and data are untouched, as they are everywhere else here.
    ///     </para>
    ///     <para>
    ///         <b>A file another resolved tenant still uses is left open</b> (fisher#737). The tenant is
    ///         dropped from the cache, and the database, its pool and its daemon stay with the other tenant
    ///         until it is forgotten or revoked too.
    ///     </para>
    /// </remarks>
    /// <returns>False when this store had not resolved that tenant.</returns>
    public async ValueTask<bool> ForgetTenantAsync(string tenantId)
    {
        FisherDatabase? orphaned;
        lock (_registering)
        {
            if (!release(tenantId, out orphaned))
            {
                return false;
            }
        }

        if (orphaned is not null)
        {
            await orphaned.DisposeAsync().ConfigureAwait(false);
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var database in Volatile.Read(ref _allDatabases))
        {
            await database.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        foreach (var database in Volatile.Read(ref _allDatabases))
        {
            database.Dispose();
        }
    }
}

/// <summary>
///     A tenant this store has no database for.
/// </summary>
/// <remarks>
///     <para>
///         <b>Subclasses the shared <see cref="JasperFx.MultiTenancy.UnknownTenantIdException" /></b>
///         (fisher#309). Marten, Polecat and Wolverine all throw that type for this condition, so a
///         store-agnostic <c>catch</c> and a Wolverine
///         <c>OnException&lt;UnknownTenantIdException&gt;()</c> policy — both matched with
///         <c>ex is T</c> — worked on three stores and silently missed on Fisher. Subclassing rather
///         than replacing is the compatible choice, exactly as
///         <see cref="JasperFx.Events.ExistingStreamIdCollisionException" /> records: an existing
///         <c>catch (UnknownTenantException)</c> keeps working and a catch on the shared type starts
///         working.
///     </para>
///     <para>
///         <b>The message is Fisher's and is kept by overriding <see cref="Exception.Message" />,
///         not by a message-taking base constructor</b> — the shared type has none, which is the only
///         reason this is not the usual protected-constructor shape. The wording is worth keeping: it
///         is the most useful one in the stack, where the canonical text states the fact alone
///         (<c>Unknown tenant id '{id}'</c>). jasperfx#874 asks the canonical message to gain a remedy
///         and the known-tenant list, at which point this override can shrink to nothing and this type
///         becomes a name.
///     </para>
///     <para>
///         <see cref="JasperFx.MultiTenancy.UnknownTenantIdException.TenantId" /> comes from the base
///         rather than being declared here — the shared type has carried it since 2.0.0-alpha.7 — so
///         nothing about reading it from a <c>catch</c> block moved.
///     </para>
/// </remarks>
public class UnknownTenantException : JasperFx.MultiTenancy.UnknownTenantIdException
{
    private readonly string _message;

    internal UnknownTenantException(string tenantId, IEnumerable<string> known)
        : base(tenantId)
    {
        _message = $"This store has no database for tenant '{tenantId}'. It knows: "
                   + $"{string.Join(", ", known.OrderBy(x => x, StringComparer.Ordinal))}. A tenant's database "
                   + "is named at configuration time under MultiTenantedDatabases; falling back to another "
                   + "tenant's file would be the one failure database-per-tenant exists to make impossible.";
        HelpLink = Fisher.Exceptions.FisherErrorReference.UnknownTenant;
    }

    /// <summary>
    ///     Fisher's wording, ending with a "See &lt;link&gt;" line naming this exception's page in Fisher's error
    ///     reference (fisher#719).
    /// </summary>
    public override string Message => JasperFx.ExceptionHelpLink.AppendTo(_message, HelpLink);
}

/// <summary>
///     The tenants a <see cref="SeparateDatabaseTenancy" /> spans, and where their files live.
/// </summary>
/// <remarks>
///     <b>Both shapes the issue asked for, with the convention as the default.</b> An explicit
///     connection string per tenant is the flexible form; a directory plus a naming convention is what
///     makes a hundred tenants one line — and is the shape stage 3's dynamic tenants will need, since a
///     tenant that appears at runtime has no configuration line to carry a path.
/// </remarks>
public sealed class TenantDatabases
{
    private readonly Dictionary<string, string> _explicitConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _byConvention = [];

    private string? _directory;

    /// <summary>
    ///     Name a tenant and the SQLite connection string its data lives in.
    /// </summary>
    public TenantDatabases AddTenant(string tenantId, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _explicitConnections[tenantId] = connectionString;
        return this;
    }

    /// <summary>
    ///     Put every tenant's file in one directory, named <c>&lt;tenantId&gt;.db</c>.
    /// </summary>
    /// <remarks>
    ///     The directory is created if it is not there, because a tenancy that required the operator to
    ///     have made a directory would fail at the first write with a message about a file.
    /// </remarks>
    public TenantDatabases InDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = directory;
        return this;
    }

    /// <summary>
    ///     Name tenants whose files follow <see cref="InDirectory" />'s convention.
    /// </summary>
    public TenantDatabases AddTenants(params string[] tenantIds)
    {
        ArgumentNullException.ThrowIfNull(tenantIds);

        _byConvention.AddRange(tenantIds);
        return this;
    }

    internal IEnumerable<(string TenantId, string ConnectionString)> Resolve(StoreOptions options)
    {
        foreach (var pair in _explicitConnections)
        {
            yield return (pair.Key, pair.Value);
        }

        if (_byConvention.Count == 0)
        {
            yield break;
        }

        if (_directory is null)
        {
            throw new InvalidOperationException(
                "AddTenants(...) names tenants whose files follow a directory convention, so "
                + "InDirectory(...) has to say which directory. Use AddTenant(tenantId, connectionString) "
                + "to name a file per tenant instead.");
        }

        Directory.CreateDirectory(_directory);

        foreach (var tenantId in _byConvention.Where(x => !_explicitConnections.ContainsKey(x)))
        {
            // fisher#318 — the same refusal DirectoryTenantSource makes. Configuration is a far less
            // likely source of a hostile id than a request header, but a store that accepted one here
            // and refused it there would be inconsistent about its own rule, and the failure would
            // arrive at whichever call site happened to come second.
            yield return (tenantId, new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = TenantFileName.PathFor(_directory, tenantId)
            }.ToString());
        }
    }
}

/// <summary>
///     A schema migration that succeeded for some tenants and failed for others (fisher#47).
/// </summary>
/// <remarks>
///     <b>Reported rather than swallowed, because a store in mixed versions is the honest outcome and
///     hiding it is not.</b> Migrating a hundred tenant files and stopping at the fortieth leaves sixty
///     unmigrated whatever the exception says; what this adds is that the caller is told which are
///     which, instead of one exception naming whichever tenant happened to fail first.
/// </remarks>
public class TenantMigrationException : AggregateException
{
    internal TenantMigrationException(IReadOnlyList<string> migrated, IReadOnlyDictionary<string, Exception> failures)
        : base(
            $"Schema changes were applied to {migrated.Count} database(s) and failed for "
            + $"{failures.Count}: {string.Join(", ", failures.Keys.OrderBy(x => x, StringComparer.Ordinal))}. "
            + "The store is in mixed versions; the databases listed in Migrated are current.",
            failures.Values)
    {
        Migrated = migrated;
        Failures = failures;
        HelpLink = Fisher.Exceptions.FisherErrorReference.TenantMigration;
    }

    /// <summary>
    ///     Ends with a "See &lt;link&gt;" line naming this exception's page in Fisher's error reference (fisher#719).
    /// </summary>
    public override string Message => JasperFx.ExceptionHelpLink.AppendTo(base.Message, HelpLink);

    /// <summary>The databases the migration completed for.</summary>
    public IReadOnlyList<string> Migrated { get; }

    /// <summary>The databases it failed for, and why.</summary>
    public IReadOnlyDictionary<string, Exception> Failures { get; }
}
