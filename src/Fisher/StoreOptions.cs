using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Fisher.Events;
using Fisher.Serialization;
using Fisher.Storage;
using JasperFx;
using JasperFx.MultiTenancy;
using JasperFx.Events;
using JasperFx.Events.Upcasting;
using JasperFx.Events.Daemon;
using JasperFx.Events.Fetching;
using JasperFx.Events.Tags;
using Polly;
using Weasel.Core.MultiTenancy;
using Weasel.Core;

namespace Fisher;

/// <summary>
///     Configuration options for a Fisher <see cref="DocumentStore" />.
/// </summary>
public class StoreOptions
{
    public const int DefaultTimeout = 30;

    private AutoCreate? _autoCreate;
    private string _connectionString = string.Empty;
    private string _databaseSchemaName = FisherTableNaming.DefaultSchemaName;
    private string? _eventModelName;
    private Serialization.ISerializer? _serializer;

    public StoreOptions()
    {
        Storage.Vectors.VectorFunctions.Register(Functions);
        Linq.DecimalAggregates.Register(Functions);
        EventGraph = new EventGraph(this);
        Events.EventGraph = EventGraph;
        Projections = new Fisher.Projections.FisherProjectionOptions(EventGraph);

        // fisher#652 / marten#6003, a Fisher 2.0 default: a failing async projection identity is parked and the
        // shard goes on. A projection that can't park (event and flat-table projections, composites, multi-stream
        // projections grouped by delegate without the slice index) pauses instead. RestoreV1Defaults() puts skip back.
        Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
        Projections.Errors.SerializationErrors = ProjectionErrorAction.Park;

        Schema = new DocumentSchema(this);

        // Before the pipeline: AddFisherDefaults closes its OnRetry over these options and reads
        // OpenTelemetry when a retry actually happens, so it has to exist by then.
        OpenTelemetry = new Services.OpenTelemetryOptions();

        ResiliencePipeline = new ResiliencePipelineBuilder().AddFisherDefaults(this).Build();
    }

    /// <summary>
    ///     Fisher's OpenTelemetry meter and the counters this store publishes (fisher#208).
    /// </summary>
    /// <remarks>
    ///     Everything on it is opt-in and nothing is created until it is asked for. An application
    ///     subscribes with <c>AddMeter("Fisher")</c>, matching the <c>Fisher</c> <c>ActivitySource</c>.
    /// </remarks>
    public Services.OpenTelemetryOptions OpenTelemetry { get; }

    /// <summary>
    ///     Document type registration, mirroring Marten's <c>StoreOptions.Schema</c>. Registering a
    ///     type here is what lets its table be created up front rather than on first use.
    /// </summary>
    public DocumentSchema Schema { get; }

    /// <summary>
    ///     The event graph configuration and registry. Created at construction time so projections can
    ///     register event types during configuration.
    /// </summary>
    public EventGraph EventGraph { get; }

    /// <summary>
    ///     Projection registration, the live aggregator cache, and the registry of aggregate types
    ///     discovered from source-generated evolvers.
    /// </summary>
    public Fisher.Projections.FisherProjectionOptions Projections { get; }

    /// <summary>
    ///     The connection string to the SQLite database, e.g. <c>Data Source=app.db</c>.
    /// </summary>
    public string ConnectionString
    {
        get => _connectionString;
        set => _connectionString = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    ///     Supply the connection string to the SQLite database. Provided for API parity with Marten's
    ///     <c>StoreOptions.Connection(string)</c> — equivalent to setting <see cref="ConnectionString" />.
    /// </summary>
    public void Connection(string connectionString) => ConnectionString = connectionString;

    /// <summary>
    ///     The logical schema name for this store's tables. Defaults to <c>main</c>.
    /// </summary>
    /// <remarks>
    ///     SQLite has no schemas, so unlike Marten and Polecat this does not qualify anything. It is
    ///     folded into the table name prefix instead — see <see cref="FisherTableNaming" />. Two stores
    ///     over the same database file with different values here do not collide.
    /// </remarks>
    public string DatabaseSchemaName
    {
        get => _databaseSchemaName;
        set => _databaseSchemaName = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    ///     The name every store-level surface uses for "not named" — see <see cref="StoreName" />.
    /// </summary>
    public const string DefaultStoreName = "Main";

    /// <summary>
    ///     A logical name for this store, used to build a distinct <see cref="IEventStore" /> identity and
    ///     <see cref="IEventStore.Subject" /> so multiple Fisher stores in one application are
    ///     distinguishable. Defaults to <see cref="DefaultStoreName" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>fisher#279 — this now means what it said.</b> The identity was built from
    ///         <see cref="DatabaseSchemaName" /> and the subject from the database uri, so the one property
    ///         documented as making stores distinguishable reached neither. Two stores over one file were
    ///         indistinguishable to any consumer keying on subject, which is what CritterWatch does for
    ///         every explorer read and for its shard progression ids.
    ///     </para>
    ///     <para>
    ///         An ancillary store defaults to its marker type's name rather than to
    ///         <see cref="DefaultStoreName" />, whichever <c>AddFisherStore&lt;T&gt;</c> overload registered
    ///         it. That is what makes the default distinguishable from the primary's.
    ///     </para>
    /// </remarks>
    public string StoreName { get; set; } = DefaultStoreName;

    /// <summary>
    ///     Name of the Event Model that this store's projections contribute their derived slices to.
    ///     Leave null and the store contributes to the model named after the running service
    ///     (<c>JasperFxOptions.ServiceName</c>), which is the name every other contributor to a canvas
    ///     defaults to as well — see fisher#280, and fisher#284 for why that agreement needed a fix
    ///     upstream in Wolverine 6.38.0 before it was true.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Most hosts should leave this alone.</b> The default follows the service name, so a
    ///         Wolverine application and its store land on one canvas with nothing said — which is
    ///         what fisher#271 was really about. Set it when a store is genuinely its own bounded
    ///         context, as each module's store is in a modular monolith, or to match a host that
    ///         passes something other than its service name to <c>AddEventModel</c>.
    ///     </para>
    ///     <para>
    ///         Slices merge by model name, so a store on a <em>different</em> name from the host's
    ///         declarations assembles <b>two</b> models rather than one richer one — which surfaces as
    ///         "expected exactly one assembled model" and names neither Fisher nor the line that
    ///         caused it (fisher#271).
    ///     </para>
    ///     <para>
    ///         <b>This lives here rather than as a parameter on <c>AddFisher</c> (fisher#276)</b>, so
    ///         that naming a model never changes a public method signature — an optional argument binds
    ///         at the call site, so adding one breaks binary compatibility for any assembly that is not
    ///         recompiled. Marten and Polecat spell it the same way, which is the other half of the
    ///         point: store-agnostic docs and samples read alike across the three.
    ///     </para>
    ///     <para>
    ///         It is read when the Event Model is <em>assembled</em>, not when the store is registered,
    ///         so it does not matter whether <c>AddEventModel</c> runs before or after
    ///         <c>AddFisher</c>. The 1.8.0 parameter could not offer that — it captured a name at
    ///         registration time, which is why it came with an ordering caveat this does not have.
    ///     </para>
    /// </remarks>
    public string? EventModelName
    {
        get => _eventModelName;
        set
        {
            // An empty string is a legal model name that reproduces the very bug this setting
            // prevents, with a blank where the name should be. Null is how you say "the default".
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "The Event Model name cannot be empty or whitespace. Leave it null to contribute to the default model.",
                    nameof(value));
            }

            _eventModelName = value;
        }
    }

    /// <summary>
    ///     Whether Fisher should create or update database schema objects at runtime. Defaults to
    ///     <see cref="AutoCreate.CreateOrUpdate" /> for development convenience.
    /// </summary>
    public AutoCreate AutoCreateSchemaObjects
    {
        get => _autoCreate ?? AutoCreate.CreateOrUpdate;
        set => _autoCreate = value;
    }

    /// <summary>
    ///     Default command timeout in seconds.
    /// </summary>
    public int CommandTimeout { get; set; } = DefaultTimeout;

    /// <summary>
    ///     The Hi-Lo settings applied to any document type with an <c>int</c> or <c>long</c> identity
    ///     that has no <see cref="DocumentMapping.HiloSettings" /> of its own.
    /// </summary>
    public Weasel.Core.Sequences.HiloSettings HiloSequenceDefaults { get; } = new();

    /// <summary>
    ///     Event store configuration.
    /// </summary>
    public EventStoreOptions Events { get; } = new();

    /// <summary>
    ///     Apply the host-level <see cref="JasperFxOptions" /> to this store, so a switch thrown once for
    ///     the application reaches every Critter Stack store in it (fisher#141).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="JasperFxOptions.EnableAdvancedTracking" /> is documented as telling <em>all</em>
    ///         Critter Stack tools to opt into advanced tracking, and is what a CritterWatch host sets.
    ///         Fisher had <see cref="EventStoreOptions.EnableExtendedProgressionTracking" /> and no way
    ///         for that switch to reach it, so a host lighting up Marten and Polecat left its Fisher
    ///         stores reporting
    ///         nothing — and the absence of monitoring data is indistinguishable from having none to
    ///         report, which is why this was silent.
    ///     </para>
    ///     <para>
    ///         <b>One-way.</b> A false <see cref="JasperFxOptions.EnableAdvancedTracking" /> is the
    ///         default rather than a statement, so it must not turn <em>off</em> a store that asked for
    ///         extended tracking in its own configuration. The host opt-in can only add.
    ///     </para>
    ///     <para>
    ///         Called from one place — <c>FisherServiceCollectionExtensions.Configured</c>, which every
    ///         registration path already funnels through, primary and ancillary alike. Marten and Polecat
    ///         each call their equivalent at two sites because their two paths are separate; the single
    ///         choke point here is what makes "and the ancillary stores too" true by construction rather
    ///         than by remembering.
    ///     </para>
    /// </remarks>
    internal void ReadJasperFxOptions(JasperFxOptions? options)
    {
        if (options is null) return;

        if (options.EnableAdvancedTracking)
        {
            Events.EnableExtendedProgressionTracking = true;
        }

        // fisher#142. Buffered rather than logged here, because options construction is not where a
        // logger belongs; FisherServiceCollectionExtensions.Configured logs it immediately after this
        // returns. ??= so the first non-null value wins and a later null cannot clobber it.
        ApplicationAssemblyReuseWarning ??= options.ApplicationAssemblyReuseWarning;
    }

    /// <summary>
    ///     JasperFx's GH-3521 warning that this host adopted an application assembly pinned by an
    ///     earlier host in the same process, buffered on its way to the log.
    /// </summary>
    /// <remarks>
    ///     JasperFx only detects the condition and says plainly that consumers surface it. It bites a
    ///     test harness that stands up several Critter Stack hosts across different assemblies, where a
    ///     later implicit host silently scans the first host's assembly — order-dependent, and it
    ///     presents as a type this host registered simply not being discovered.
    /// </remarks>
    internal string? ApplicationAssemblyReuseWarning { get; set; }

    /// <summary>
    ///     Settings for the async projection daemon.
    /// </summary>
    public DaemonSettings DaemonSettings { get; } = new();

    /// <summary>
    ///     The concurrent-connection ceiling this store assumes, used to derive
    ///     <see cref="JasperFx.Events.IEventStore.MaxConcurrentRebuildsPerDatabase" /> when that is not
    ///     configured explicitly.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <strong>This is not a connection-string setting, and that is the divergence.</strong>
    ///         Marten and Polecat derive the rebuild cap from a real pool ceiling — Npgsql's and
    ///         SqlClient's <c>Max Pool Size</c> keyword. <c>Microsoft.Data.Sqlite</c> has no such
    ///         keyword; its <c>SqliteConnectionStringBuilder</c> exposes only a boolean
    ///         <c>Pooling</c>. So Fisher carries the ceiling as a store option instead, and nothing
    ///         folds it into the connection string.
    ///     </para>
    ///     <para>
    ///         The default of 8 is chosen for the cap it produces, not as a pooling recommendation:
    ///         <c>max(1, 8 / 8)</c> is 1, and one is the honest answer for SQLite. Writers serialize at
    ///         the file level, so concurrent rebuild cells contend for the same write lock rather than
    ///         running in parallel. Raise it only against a measurement.
    ///     </para>
    /// </remarks>
    public int MaxPoolSize { get; set; } = 8;

    /// <summary>
    ///     Get or set the serializer. Defaults to Fisher's System.Text.Json <see cref="Serializer" />.
    /// </summary>
    public Serialization.ISerializer Serializer
    {
        get => _serializer ??= new Serializer();
        set => _serializer = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    ///     PRAGMA settings applied to every connection this store opens. Defaults to Weasel's
    ///     general-purpose profile (WAL journaling, NORMAL synchronous, 64MB cache).
    /// </summary>
    /// <remarks>
    ///     WAL matters more here than a tuning knob normally would: it is what lets Fisher's async
    ///     daemon read while a session writes, which under SQLite's default rollback journal would
    ///     block.
    /// </remarks>
    public Weasel.Sqlite.SqlitePragmaSettings PragmaSettings { get; set; }
        = Weasel.Sqlite.SqlitePragmaSettings.Default;

    /// <summary>
    ///     Whether connections wait for the write lock through Fisher's 1 ms busy handler rather than
    ///     SQLite's default schedule (fisher#547, <see cref="Storage.SqliteBusyHandler" />). Internal and
    ///     always on; the benchmarks turn it off to measure other handlers against it.
    /// </summary>
    internal bool UseFixedSleepBusyHandler { get; set; } = true;

    /// <summary>
    ///     Application-defined SQLite functions registered on every connection the store opens
    ///     (weasel#588). Fisher registers <c>fi_vector_distance</c> here for vector search; add your
    ///     own and they are on every connection too, tenants included. Functions live on the
    ///     connection, never in the file, which is why this is a store setting and not a schema
    ///     object — and why a function registered anywhere else is on some connections and not
    ///     others.
    /// </summary>
    public Weasel.Sqlite.Functions.SqliteFunctionRegistry Functions { get; } = new();

    /// <summary>
    ///     Set by <c>ApplyAllDatabaseChangesOnStartup()</c>; consumed by the hosted service.
    /// </summary>
    internal bool ShouldApplyChangesOnStartup { get; set; }

    /// <summary>
    ///     Back-reference to the store's database, set during <see cref="DocumentStore" /> construction so
    ///     sessions can expose it through the shared <c>Weasel.Storage.IStorageSession.Database</c> seam.
    /// </summary>
    internal FisherDatabase? StorageDatabase { get; set; }

    /// <summary>
    ///     The Polly resilience pipeline wrapped around all SQL execution. Defaults to retrying the
    ///     transient SQLite busy/locked errors.
    /// </summary>
    internal ResiliencePipeline ResiliencePipeline { get; set; }

    /// <summary>
    ///     Additional tables to be managed by this store alongside Fisher's own schema objects.
    /// </summary>
    public List<ISchemaObject> ExtendedSchemaObjects { get; } = new();

    /// <summary>
    ///     Give each tenant its own SQLite file, rather than a <c>tenant_id</c> column in one
    ///     (fisher#47).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The alternative to conjoined tenancy, not an addition to it — a store picks one, as it
    ///         does on both siblings. See <see cref="Storage.ITenancy" /> for why file-per-tenant is
    ///         arguably SQLite's <em>best</em> tenancy story: a tenant is a file, and tenants write
    ///         concurrently instead of contending for one write lock.
    ///     </para>
    ///     <para>
    ///         Tenants are fixed at configuration time here. For a set that changes while the store is
    ///         running, use <see cref="MultiTenantedDatabasesFrom" /> (fisher#58).
    ///     </para>
    /// </remarks>
    public void MultiTenantedDatabases(Action<Storage.TenantDatabases> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var databases = new Storage.TenantDatabases();
        configure(databases);

        TenantDatabases = databases;
    }

    internal Storage.TenantDatabases? TenantDatabases { get; private set; }

    /// <summary>
    ///     The files more than one tenant shares, stashed here by <see cref="DocumentStore" />'s
    ///     constructor once the tenancy is built (fisher#257).
    /// </summary>
    /// <remarks>
    ///     Written back onto the options for the same reason <see cref="StorageDatabase" /> is: a
    ///     session holds the options and the database but not the store, and the guard's per-type
    ///     checkpoint runs from the session's table provisioning. Empty for every store that is not
    ///     sharded, which is what keeps that checkpoint a field read and a count.
    /// </remarks>
    internal IReadOnlyList<Storage.SharedTenantFile> SharedTenantFiles { get; set; } = [];

    /// <summary>
    ///     The store's tenancy, stashed here by <see cref="DocumentStore" />'s constructor (fisher#415).
    /// </summary>
    /// <remarks>
    ///     For the same reason as <see cref="SharedTenantFiles" />: a session holds the options and its
    ///     database but not the store, and <c>ForTenant</c> has to ask which file a tenant lives in and how
    ///     the tenancy spells it. Null only on options no store has been built from.
    /// </remarks>
    internal Storage.ITenancy? Tenancy { get; set; }

    /// <summary>
    ///     A database file per tenant, with the set of tenants asked for rather than declared
    ///     (fisher#58).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A tenant that did not exist when the store was built resolves anyway, and its file and
    ///         schema are created the first time anything connects to it — which is only a reasonable
    ///         offer because provisioning here is a file plus a migration rather than a
    ///         <c>CREATE DATABASE</c>.
    ///     </para>
    ///     <para>
    ///         <see cref="Storage.DirectoryTenantSource" /> is the convention form and needs no
    ///         registration step at all; <see cref="Storage.InMemoryTenantSource" /> is for an
    ///         application pushing its own tenants table in. A source reading that table directly is an
    ///         application's to write — <see cref="Storage.ITenantSource" /> is two members so that it
    ///         can be.
    ///     </para>
    /// </remarks>
    public void MultiTenantedDatabasesFrom(Storage.ITenantSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        TenantSource = source;
    }

    /// <inheritdoc cref="MultiTenantedDatabasesFrom(Storage.ITenantSource)" />
    /// <param name="directory">Where the tenant files live, named <c>&lt;tenantId&gt;.db</c>.</param>
    public void MultiTenantedDatabasesInDirectory(string directory)
        => MultiTenantedDatabasesFrom(new Storage.DirectoryTenantSource(directory));

    /// <summary>
    ///     A database file per tenant, with the tenant set held in a <b>registry database</b> and
    ///     editable at runtime (fisher#213). Marten's master-table tenancy, for a store whose tenants
    ///     are files.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The durable form of <see cref="MultiTenantedDatabasesFrom" />: one small SQLite database
    ///         holds a <c>fi_tenants</c> table naming every tenant and where its data lives, so the set
    ///         survives a restart, is shared across processes, and can be added to, suspended, resumed
    ///         and removed while the store runs. <see cref="Storage.DirectoryTenantSource" /> is the
    ///         convention form and resolves any tenant id at all;
    ///         <see cref="Storage.InMemoryTenantSource" /> lives in one process's memory. This is the
    ///         one that is a record.
    ///     </para>
    ///     <para>
    ///         The returned <see cref="Storage.MasterTableTenantSource" /> is the runtime handle —
    ///         <c>AddTenantAsync</c>, <c>SuspendTenantAsync</c>, <c>ResumeTenantAsync</c>,
    ///         <c>ForgetTenantAsync</c>. Keep it, or reach it later through
    ///         <see cref="Storage.DynamicTenancy.Source" />.
    ///     </para>
    ///     <para>
    ///         <b>Forgetting a tenant removes its registry row and never its file.</b> See
    ///         <see cref="Storage.MasterTableTenantSource" /> and <see cref="Storage.ITenantSource" />
    ///         for why Fisher deprovisions and does not delete.
    ///     </para>
    /// </remarks>
    /// <param name="configure">
    ///     The registry's own <c>ConnectionString</c> or <c>DataSource</c>, plus the shared knobs —
    ///     <c>SchemaName</c>, <c>AutoCreate</c> and <c>SeedDatabases</c> for tenants that should exist
    ///     from the first start.
    /// </param>
    public Storage.MasterTableTenantSource MultiTenantedDatabasesInRegistry(
        Action<MasterTableTenancyOptions<Weasel.Sqlite.SqliteDataSource>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var tenancyOptions =
            new MasterTableTenancyOptions<Weasel.Sqlite.SqliteDataSource>(Weasel.Sqlite.SqliteProvider
                .Instance);
        configure(tenancyOptions);

        var source = new Storage.MasterTableTenantSource(this, tenancyOptions);
        MultiTenantedDatabasesFrom(source);

        return source;
    }

    /// <inheritdoc cref="MultiTenantedDatabasesInRegistry(Action{MasterTableTenancyOptions{Weasel.Sqlite.SqliteDataSource}})" />
    /// <param name="connectionString">The registry database's connection string.</param>
    public Storage.MasterTableTenantSource MultiTenantedDatabasesInRegistry(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return MultiTenantedDatabasesInRegistry(x => x.ConnectionString = connectionString);
    }

    internal Storage.ITenantSource? TenantSource { get; private set; }

    /// <summary>
    ///     Configuration applied to every document mapping as it is created (fisher#39).
    /// </summary>
    /// <remarks>
    ///     The weakest of the four configuration layers — policy, then metadata interface, then schema
    ///     attribute, then <c>Schema.For&lt;T&gt;()</c>. See <see cref="Storage.StorePolicies" />.
    /// </remarks>
    public Storage.StorePolicies Policies { get; } = new();

    /// <summary>
    ///     Data seeded at startup, after the schema has been applied (fisher#39).
    /// </summary>
    /// <remarks>
    ///     Run by <c>AddFisher</c>'s hosted services. Building a store by hand runs nothing — there is
    ///     no startup to hang it off — which is why <see cref="IInitialData" /> says the seeders belong
    ///     in a hosted application.
    /// </remarks>
    public InitialDataCollection InitialData { get; } = new();

    /// <summary>
    ///     Unit-of-work hooks applied to every session this store opens (fisher#32).
    /// </summary>
    /// <remarks>
    ///     A session runs these first and then any on its own <see cref="SessionOptions.Listeners" />.
    ///     Read once per session and cached, so adding one after a session is open does not reach it.
    /// </remarks>
    public IList<IDocumentSessionListener> Listeners { get; } = new List<IDocumentSessionListener>();

    private IFisherLogger _logger = NulloFisherLogger.Flyweight;

    /// <summary>
    ///     The logger every session this store opens records its SQL through (fisher#207).
    /// </summary>
    /// <remarks>
    ///     Never null. A store nobody attached a logger to holds <see cref="NulloFisherLogger" />, whose
    ///     sessions answer <see cref="IFisherSessionLogger.Enabled" /> false and are therefore never
    ///     asked for anything.
    /// </remarks>
    public IFisherLogger Logger() => _logger;

    /// <summary>
    ///     Attach a logger to this store. Mirrors Marten's <c>StoreOptions.Logger(IMartenLogger)</c>.
    /// </summary>
    /// <remarks>
    ///     <c>AddFisher</c> attaches a <see cref="DefaultFisherLogger" /> over the container's
    ///     <c>ILogger</c> when nothing has been attached here, so calling this is how an application
    ///     overrides that rather than how it turns logging on.
    /// </remarks>
    public void Logger(IFisherLogger logger)
        => _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    private Weasel.Core.Migrations.IMigrationLogger _migrationLogger =
        new Weasel.Core.Migrations.DefaultMigrationLogger();

    /// <summary>
    ///     Where every database this store manages writes its migration DDL, tenant databases included
    ///     (fisher#757). Defaults to Weasel's <see cref="Weasel.Core.Migrations.DefaultMigrationLogger" />
    ///     over the console.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Marten's <c>StoreOptions</c> is the migration logger for every database it builds; this is
    ///         the same reach. It is a property holding a logger rather than <c>StoreOptions</c>
    ///         implementing the interface, because every Weasel provider checks for
    ///         <c>DefaultMigrationLogger</c> to decide whether a failed statement rethrows, and the
    ///         default has to stay that type so failure semantics do not change.
    ///     </para>
    ///     <para>
    ///         <b>Read when a database is built.</b> Every database the store starts with takes it then, and
    ///         so does a tenant database that appears at runtime, which is the one an application cannot
    ///         reach any other way. Setting a database's own <c>MigrationLogger</c> afterwards still
    ///         replaces it for that database only.
    ///     </para>
    ///     <para>
    ///         A logger whose <c>OnFailure</c> does not throw is honoured by an explicit apply, as Weasel
    ///         defines it, but not by the schema Fisher creates on first use: there a failed statement
    ///         still throws after the logger has seen it (fisher#758), so a table that was never created
    ///         is never remembered as ensured.
    ///     </para>
    /// </remarks>
    public Weasel.Core.Migrations.IMigrationLogger MigrationLogger
    {
        get => _migrationLogger;
        set => _migrationLogger = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    ///     Whether the logger <c>AddFisher</c> attaches writes the <em>values</em> bound to a command's
    ///     parameters. Defaults to <c>false</c>, which is a deliberate divergence from Marten.
    /// </summary>
    /// <remarks>
    ///     Read only when <c>AddFisher</c> builds the default logger — see
    ///     <see cref="DefaultFisherLogger.LogParameterValues" /> for the reasoning and for why a logger
    ///     attached through <see cref="Logger(IFisherLogger)" /> decides this for itself.
    /// </remarks>
    public bool LogSqlParameterValues { get; set; }

    /// <summary>
    ///     The host's logger factory, which a projection daemon built without a logger of its own logs
    ///     through (fisher#658). Mirrors Marten's <c>StoreOptions.LogFactory</c>.
    /// </summary>
    /// <remarks>
    ///     <c>AddFisher</c> sets it from the container. Wolverine-managed projection distribution builds
    ///     each daemon through <c>IEventStore.BuildProjectionDaemonAsync(DatabaseId)</c>, which has no
    ///     logger parameter, so without this the daemon and every agent on it logged into
    ///     <c>NullLogger</c>: no identity access line at startup, no parked identity, no
    ///     <c>ParkedLimitReachedException</c>. A store built with <c>DocumentStore.For(...)</c> has no
    ///     container and leaves it null, and its daemons stay silent unless they are handed a logger.
    /// </remarks>
    internal Microsoft.Extensions.Logging.ILoggerFactory? LogFactory { get; set; }

    /// <summary>
    ///     Put back every default that Fisher 2.0 changed from Fisher 1 (fisher#621, following Marten
    ///     10's <c>RestoreV9Defaults()</c>). The single opt-out for the 2.0 default changes: call it
    ///     first and add your own overrides afterward.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Every 2.0 default change is restored here and listed in the "Upgrading from Fisher 1 to
    ///     Fisher 2" section of the migration guide; <c>restore_v1_defaults</c> pins each one.
    ///     Restored settings:
    ///     <list type="bullet">
    ///       <item><see cref="EventStoreOptions.EnableSideEffectsOnInlineProjections" /> &rarr; <c>false</c></item>
    ///       <item>The <c>fisher.events.appended</c> counter &rarr; off until <c>OpenTelemetry.TrackEventCounters()</c></item>
    ///       <item>
    ///         System.Text.Json's <c>AllowOutOfOrderMetadataProperties</c> &rarr; <c>false</c> on Fisher's
    ///         own <see cref="Serialization.Serializer" />. Applied when the store is built, so it
    ///         overrides a value set in <see cref="ConfigureSerialization" />.
    ///       </item>
    ///       <item>
    ///         <c>Projections.Errors.ApplyErrors</c> and <c>Projections.Errors.SerializationErrors</c> &rarr;
    ///         <c>Skip</c> (Fisher 2.0 parks a failing identity, or pauses where it can't, fisher#652)
    ///       </item>
    ///       <item>
    ///         <see cref="EventStoreOptions.EnableExtendedProgressionTracking" /> &rarr; <c>false</c>
    ///         (fisher#664, following marten#5763). The progression columns stay in the schema either
    ///         way; this only stops the daemon writing them.
    ///       </item>
    ///       <item>
    ///         <c>GateSideEffectsBehindPriorVersion</c> &rarr; <c>false</c> on every registered
    ///         projection (JasperFx 3.0 turned it on, jasperfx#1075). JasperFx has no store-wide
    ///         switch, so this is applied when the store is built and overrides a projection's own
    ///         value; to keep the gate on for one projection, do not call this method.
    ///       </item>
    ///       <item>
    ///         <see cref="EventStoreOptions.AutoDiscoverTagTypes" /> &rarr; <c>false</c> (fisher#721,
    ///         jasperfx#1349). Fisher 1 only knew the tag types registered with <c>RegisterTagType</c>.
    ///       </item>
    ///     </list>
    ///     </para>
    ///     <para>
    ///     Event metadata and the document metadata columns are not listed because Fisher 2.0 kept their
    ///     Fisher 1 defaults (fisher#682, following marten#6144): all off, so there is nothing to restore, and a
    ///     setting turned on before this call stays on.
    ///     </para>
    /// </remarks>
    public void RestoreV1Defaults()
    {
        Events.EnableSideEffectsOnInlineProjections = false;
        Events.EnableExtendedProgressionTracking = false;
        OpenTelemetry.EventCountersByDefault = false;
        Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        Projections.Errors.SerializationErrors = ProjectionErrorAction.Skip;
        Events.AutoDiscoverTagTypes = false;
        _restoreV1AtBuild = true;
    }

    /// <summary>
    ///     Whether every document table gets the <c>correlation_id</c>, <c>causation_id</c>,
    ///     <c>last_modified_by</c> and <c>headers</c> metadata columns without being asked (fisher#621).
    ///     Off: Fisher 2.0 turned it on for a while and went back to opt-in before release (fisher#682,
    ///     following marten#6144), because the four columns cost every document write and every projection
    ///     rebuild. A type turns them on through <c>Schema.For&lt;T&gt;().Metadata(...)</c>, an attribute,
    ///     <c>ITracked</c> or a policy. Read when a document's table is built, not when its mapping is
    ///     created, so the order of configuration does not matter.
    /// </summary>
    internal bool EnableDocumentMetadataByDefault { get; set; }

    private bool _restoreV1AtBuild;

    /// <summary>
    ///     The parts of <see cref="RestoreV1Defaults" /> that can only be applied once the configuration
    ///     is final: the serializer may be replaced and projections registered after the call.
    /// </summary>
    internal void ApplyRestoredV1Defaults()
    {
        if (!_restoreV1AtBuild) return;

        if (Serializer is Serialization.Serializer { Options.IsReadOnly: false } serializer)
        {
            serializer.Options.AllowOutOfOrderMetadataProperties = false;
        }

        foreach (var projection in Projections.All.OfType<JasperFx.Events.Projections.ProjectionBase>())
        {
            projection.GateSideEffectsBehindPriorVersion = false;
        }
    }

    /// <summary>
    ///     Replace the default Polly resilience pipeline with a custom one.
    /// </summary>
    public void ConfigurePolly(Action<ResiliencePipelineBuilder> configure)
    {
        var builder = new ResiliencePipelineBuilder();
        configure(builder);
        ResiliencePipeline = builder.Build();
    }

    /// <summary>
    ///     Extend the default Polly resilience pipeline. The default transient retry is applied first,
    ///     then your additions.
    /// </summary>
    public void ExtendPolly(Action<ResiliencePipelineBuilder> configure)
    {
        var builder = new ResiliencePipelineBuilder();
        builder.AddFisherDefaults(this);
        configure(builder);
        ResiliencePipeline = builder.Build();
    }

    /// <summary>
    ///     Configure the serialization settings for the document store.
    /// </summary>
    public void ConfigureSerialization(
        EnumStorage enumStorage = EnumStorage.AsInteger,
        Casing casing = Casing.CamelCase,
        CollectionStorage collectionStorage = CollectionStorage.Default,
        NonPublicMembersStorage nonPublicMembersStorage = NonPublicMembersStorage.Default,
        Action<JsonSerializerOptions>? configure = null)
    {
        var serializer = new Serializer
        {
            Casing = casing,
            EnumStorage = enumStorage,
            CollectionStorage = collectionStorage,
            NonPublicMembersStorage = nonPublicMembersStorage
        };

        configure?.Invoke(serializer.Options);
        Serializer = serializer;
    }

    /// <summary>
    ///     Register a strong-typed identifier — a wrapper around a single <see cref="Guid" />,
    ///     <c>string</c>, <c>int</c> or <c>long</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Fisher discovers these on its own, so calling this is never required.</b> It exists
    ///         because Marten's <c>StoreOptions.RegisterValueType&lt;T&gt;()</c> does and Polecat gained
    ///         one in polecat#459, and store configuration ought to be portable: a shared block that
    ///         reads <c>opts.RegisterValueType&lt;AlertId&gt;()</c> on two stores should not have to drop
    ///         the line for the third and explain the omission in a comment (fisher#75).
    ///     </para>
    ///     <para>
    ///         It is not quite a no-op, and the difference is what makes it worth having rather than
    ///         merely accepting. Discovery has to treat "not a wrapper" as the ordinary answer, because
    ///         it is asked about every candidate identity member of every type. Naming a type here is an
    ///         <em>assertion</em> that it is one, so the same answer becomes a configuration error and is
    ///         reported at configuration time — rather than surfacing much later as "has no identity
    ///         member" from a place that cannot mention the wrapper.
    ///     </para>
    /// </remarks>
    /// <typeparam name="TValueType">The wrapper, e.g. <c>readonly record struct OrderId(Guid Value)</c>.</typeparam>
    /// <returns>The resolved shape, matching Marten's and Polecat's return type.</returns>
    /// <exception cref="JasperFx.Core.Reflection.InvalidValueTypeException">
    ///     <typeparamref name="TValueType" /> is not a usable wrapper, or wraps something Fisher cannot
    ///     store as an identity.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A store has already been built from these options (fisher#762).
    /// </exception>
    public JasperFx.Core.Reflection.ValueTypeInfo RegisterValueType<TValueType>() where TValueType : notnull
    {
        // Refused by the Type overload too, but before anything is written here (fisher#762).
        assertValueTypesOpen(typeof(TValueType));

        var info = RegisterValueType(typeof(TValueType));

        // The converter closed statically while the wrapper type is still a generic argument, so a
        // Native AOT image never has to close it by reflection (fisher#386). The Type overload cannot,
        // and is reflective.
        _valueTypeConverters[typeof(TValueType)] =
            () => new Serialization.ValueTypeJsonConverter<TValueType>(info);

        return info;
    }

    private readonly Dictionary<Type, Func<System.Text.Json.Serialization.JsonConverter>> _valueTypeConverters = new();

    /// <summary>
    ///     Register a strong-typed identifier by <see cref="Type" />. See
    ///     <see cref="RegisterValueType{TValueType}" /> for why this exists.
    /// </summary>
    /// <exception cref="JasperFx.Core.Reflection.InvalidValueTypeException">
    ///     <paramref name="type" /> is not a usable wrapper, or wraps something Fisher cannot store as
    ///     an identity.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A store has already been built from these options (fisher#762).
    /// </exception>
    public JasperFx.Core.Reflection.ValueTypeInfo RegisterValueType(Type type)
    {
        assertValueTypesOpen(type);

        var info = Storage.StrongTypedId.Register(type);
        _valueTypes[type] = info;
        return info;
    }

    private readonly Dictionary<Type, JasperFx.Core.Reflection.ValueTypeInfo> _valueTypes = new();

    // fisher#762. Set when a store is built from these options, after which _valueTypes and _valueTypeConverters are
    // read concurrently and never written.
    private volatile bool _valueTypesClosed;

    /// <summary>
    ///     Refuse a value type registered after a store was built from these options (fisher#762).
    /// </summary>
    /// <remarks>
    ///     The serializer's converter factory and LINQ's member factory hold the registered value types by
    ///     reference, and read them on every serialization and query from any thread. A registration that
    ///     late would mutate a <c>Dictionary</c> under those reads; and if it got past them it would still have
    ///     no effect on the store already built, whose JSON options go read-only at its first serialization. Refused, so it says
    ///     so, rather than half-applied.
    /// </remarks>
    private void assertValueTypesOpen(Type type)
    {
        if (_valueTypesClosed)
        {
            throw new InvalidOperationException(
                $"Cannot register the value type '{type.Name}': a DocumentStore has already been built from these "
                + "StoreOptions, and its serializer and LINQ support read the registered value types from then on. "
                + "Register value types in the store's configuration, before the store is built.");
        }
    }

    /// <summary>
    ///     The wrappers this store was told about by <see cref="RegisterValueType(Type)" />, keyed by
    ///     the wrapper type — what serializes them as their primitive and what LINQ unwraps (fisher#356).
    /// </summary>
    internal IReadOnlyDictionary<Type, JasperFx.Core.Reflection.ValueTypeInfo> RegisteredValueTypes
        => _valueTypes;

    /// <summary>
    ///     Put the registered wrappers' converter into the serializer's options, once the configuration
    ///     is final (fisher#356).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Here rather than in <see cref="RegisterValueType(Type)" />, because the serializer can be
    ///         replaced after a type is registered — <see cref="ConfigureSerialization" /> builds a new
    ///         one — and a converter added to the old one would silently go with it.
    ///     </para>
    ///     <para>
    ///         Only a System.Text.Json serializer can take it. A custom <see cref="Serialization.ISerializer" />
    ///         decides its own JSON shape, and a wrapper it writes as an object keeps the LINQ limitation
    ///         this exists to remove.
    ///     </para>
    /// </remarks>
    internal void ApplyValueTypeConverters()
    {
        // fisher#762: the configuration is final here, and from now on these are read without a lock.
        _valueTypesClosed = true;

        if (_valueTypes.Count == 0 || Serializer is not Weasel.Core.SystemTextJsonSerializer stj)
        {
            return;
        }

        if (stj.Options.Converters.OfType<Serialization.ValueTypeJsonConverterFactory>().Any())
        {
            return;
        }

        if (stj.Options.IsReadOnly)
        {
            throw new InvalidOperationException(
                "Registered value types (" + string.Join(", ", _valueTypes.Keys.Select(x => x.Name))
                + ") cannot be serialized as their primitive values, because the serializer's "
                + "JsonSerializerOptions were already used and are now read-only. Give this store a "
                + "serializer whose options no other code has serialized with.");
        }

        stj.Options.Converters.Add(new Serialization.ValueTypeJsonConverterFactory(_valueTypes, _valueTypeConverters));
    }

    /// <summary>
    ///     Port of marten#6351: once the configuration is final, wrap the serializer's resolver so
    ///     <see cref="JasperFx.IBinaryDocument.BinaryData" /> stays out of the JSON, whatever replaced it since the
    ///     serializer was built. Weasel's <c>SystemTextJsonSerializer</c> keeps it out in its constructors and its
    ///     <c>Configure()</c> (weasel#956); this catches what those cannot see, a resolver replaced straight on
    ///     <c>serializer.Options</c> (<see cref="ConfigureSerialization" />'s configure action, or
    ///     <c>NonPublicMembersStorage</c>). <c>ExcludeFrom</c> is idempotent. A custom
    ///     <see cref="Serialization.ISerializer" /> is its own business, and the docs say so.
    /// </summary>
    internal void ExcludeBinaryDataFromJson()
    {
        if (Serializer is Weasel.Core.SystemTextJsonSerializer stj)
        {
            Weasel.Core.BinaryDocumentTypeInfoResolver.ExcludeFrom(stj.Options);
        }
    }

    internal void AssertValid()
    {
        // Under database-per-tenant there is no store-level connection string to set: every tenant
        // names its own file, and a store-level one would be a database nothing writes to (fisher#47).
        if (string.IsNullOrWhiteSpace(_connectionString) && TenantDatabases is null && TenantSource is null)
        {
            throw new InvalidOperationException(
                "A connection string must be configured. Set StoreOptions.ConnectionString, or name a "
                + "database per tenant with MultiTenantedDatabases(...) or MultiTenantedDatabasesFrom(...).");
        }
    }
}

/// <summary>
///     Configuration specific to the event store.
/// </summary>
public class EventStoreOptions : IEventStoreInstrumentation
{
    internal EventGraph? EventGraph { get; set; }

    /// <summary>
    ///     Controls whether streams are identified by Guid or string. Defaults to
    ///     <see cref="StreamIdentity.AsGuid" />.
    /// </summary>
    public StreamIdentity StreamIdentity { get; set; } = StreamIdentity.AsGuid;

    /// <summary>
    ///     Controls the tenancy style for the event store. Defaults to <see cref="TenancyStyle.Single" />.
    /// </summary>
    public TenancyStyle TenancyStyle { get; set; } = TenancyStyle.Single;

    /// <summary>
    ///     Override the schema name for event store tables. When null, uses
    ///     <see cref="StoreOptions.DatabaseSchemaName" />.
    /// </summary>
    public string? DatabaseSchemaName { get; set; }

    /// <summary>
    ///     Write and read correlation id metadata on events. Off by default (fisher#682): when on, every append
    ///     writes a value to the <c>correlation_id</c> column and event reads populate it. The column itself always
    ///     exists, whatever this flag says (fisher#664), so changing the flag between runs needs no
    ///     schema change. See <see cref="EnableAllEventMetadata" />.
    /// </summary>
    public bool EnableCorrelationId { get; set; }

    /// <summary>
    ///     Write and read causation id metadata on events. Off by default (fisher#682): when on, every append
    ///     writes a value to the <c>causation_id</c> column and event reads populate it. The column itself always
    ///     exists, whatever this flag says (fisher#664), so changing the flag between runs needs no
    ///     schema change. See <see cref="EnableAllEventMetadata" />.
    /// </summary>
    public bool EnableCausationId { get; set; }

    /// <summary>
    ///     Write and read custom headers metadata on events. Off by default (fisher#682): when on, every append
    ///     writes a value to the <c>headers</c> column and event reads populate it. The column itself always
    ///     exists, whatever this flag says (fisher#664), so changing the flag between runs needs no
    ///     schema change. See <see cref="EnableAllEventMetadata" />.
    /// </summary>
    public bool EnableHeaders { get; set; }

    /// <summary>
    ///     Write and read the user / last-modified-by metadata on events, persisted to the
    ///     <c>user_name</c> column. Off by default (fisher#682). The column always exists, whatever this flag
    ///     says (fisher#664). See <see cref="EnableAllEventMetadata" />.
    /// </summary>
    public bool EnableUserName { get; set; }

    /// <summary>
    ///     Enable all optional event metadata: <see cref="EnableCorrelationId" />,
    ///     <see cref="EnableCausationId" />, <see cref="EnableHeaders" /> and
    ///     <see cref="EnableUserName" />. That includes the user name, so the session's
    ///     <c>LastModifiedBy</c> is stored on every appended event. The same set as Marten's
    ///     <c>Events.MetadataConfig.EnableAll()</c>. The four columns on <c>fi_events</c> are always
    ///     created (fisher#664); the flags decide only whether Fisher writes and reads them, so this can be
    ///     called before or after the tables exist. All four are off by default (fisher#682, following
    ///     marten#6144): writing them costs every append. Turn them on for CritterWatch, whose event query filters on
    ///     correlation id, causation id and user name, and for tracing a Wolverine conversation to the
    ///     events it appended.
    /// </summary>
    public void EnableAllEventMetadata()
    {
        EnableCorrelationId = true;
        EnableCausationId = true;
        EnableHeaders = true;
        EnableUserName = true;
    }

    /// <summary>
    ///     The store-wide fallback serializer for event types marked
    ///     <see cref="JasperFx.Events.BinaryEventAttribute" /> (fisher#93). Null — the default —
    ///     means every such type must name its own serializer through
    ///     <see cref="UseBinarySerializer{TEvent}" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Not a schema decision.</b> <c>fi_events.data_binary</c> is always present, so
    ///         turning a single event type binary is an in-place change on a live store with no
    ///         migration of existing event data, and turning it back off is equally safe: reads
    ///         dispatch per row on whether that column is null, not on the type's current setting.
    ///     </para>
    ///     <para>
    ///         Fisher ships no implementation — see
    ///         <see cref="JasperFx.Events.IEventBinarySerializer" />. A binary encoding is a choice
    ///         with real consequences for schema evolution, and picking one would be Fisher deciding
    ///         how the application's data ages. The seam is here; the encoding is yours. Because the
    ///         interface lives in <c>JasperFx.Events</c>, one implementation serves Fisher, Marten
    ///         and Polecat alike.
    ///     </para>
    /// </remarks>
    public IEventBinarySerializer? DefaultBinarySerializer
    {
        get => EventGraph!.DefaultBinarySerializer;
        set => EventGraph!.DefaultBinarySerializer = value;
    }

    /// <summary>
    ///     Store this one event type's body through <paramref name="serializer" /> rather than as JSON
    ///     text (fisher#93), whether or not it carries
    ///     <see cref="JasperFx.Events.BinaryEventAttribute" />.
    /// </summary>
    /// <remarks>
    ///     Beats the attribute plus <see cref="DefaultBinarySerializer" />, and is the route for an
    ///     event type whose source you do not own.
    /// </remarks>
    public EventStoreOptions UseBinarySerializer<TEvent>(IEventBinarySerializer serializer)
        where TEvent : notnull
    {
        EventGraph!.UseBinarySerializer<TEvent>(serializer);
        return this;
    }

    /// <summary>
    ///     Event upcasting: how an old stored event schema is reinterpreted as the current CLR event
    ///     type on every read path (fisher#191).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The registry, the transformation shape and the <c>IEventUpcaster</c> bases are all
    ///         JasperFx's (<c>JasperFx.Events.Upcasting</c>, jasperfx#752) — Fisher supplies the read
    ///         path and one <c>IUpcastPayload</c> adapter over its own reader and serializer, the same
    ///         division as the async daemon. So an upcast registration ports between the three stores
    ///         unchanged, which is the whole reason the contract was lifted.
    ///     </para>
    ///     <para>
    ///         Forwarded from <see cref="Fisher.Events.EventGraph" /> rather than declared here, the
    ///         same shape <see cref="DefaultBinarySerializer" /> takes: the graph is the
    ///         <c>EventRegistry</c> the shared contract hangs off, and this is where a Fisher
    ///         application configures its event store.
    ///     </para>
    ///     <para>
    ///         <b>Registering a transformation is what makes its source name authoritative on read</b>
    ///         (marten#4680): a stored <c>dotnet_type</c> hint pointing at the old CLR type does not
    ///         shadow it, so the old type staying in the codebase — and even being appended typed —
    ///         does not divide the store's history into rows that upcast and rows that do not.
    ///     </para>
    ///     <example>
    ///         <code>
    ///         options.Events.Upcasters.Upcast&lt;CartOpenedV1, CartInitialized&gt;(
    ///             old =&gt; new CartInitialized(old.CartId, old.ClientId, "Opened"));
    ///         </code>
    ///     </example>
    /// </remarks>
    public UpcastingRegistry Upcasters => EventGraph!.Upcasters;

    /// <summary>
    ///     Keep recently fetched snapshots of <typeparamref name="T" /> in a node-local cache, so that a
    ///     later <c>FetchForWriting&lt;T&gt;</c> folds only the events after the cached one rather than
    ///     the stream's whole history (fisher#97 / jasperfx#674). <b>Off for every aggregate type by
    ///     default.</b>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>The cached snapshot is only ever a baseline.</b> The stream's version and every event
    ///         after the cached one are still read on every call, and the optimistic concurrency
    ///         assertion on append is untouched — so a stale entry costs a larger delta fold, never a
    ///         wrong aggregate and never a suppressed concurrency failure.
    ///     </para>
    ///     <para>
    ///         <b>Worth more here than the same option is on Marten or Polecat.</b> There the cache
    ///         removes a snapshot <em>load</em>; Fisher's <c>FetchForWriting</c> folds the stream on
    ///         every call by design, so what a hit removes is the fold itself. That also makes it per
    ///         aggregate type rather than store-wide: the win is proportional to how often one stream is
    ///         fetched for writing, so it is real on a hot aggregate and only overhead on one written
    ///         once.
    ///     </para>
    ///     <para>
    ///         The cache is node-local and deliberately incoherent between processes, which is sound for
    ///         exactly the reason above. Supply your own implementation — or a size limit for the
    ///         default bounded one — through <see cref="AggregateWriteCaching" />.
    ///     </para>
    /// </remarks>
    public EventStoreOptions CacheAggregatesForWriting<T>(int sizeLimit = 1000) where T : class
    {
        EventGraph!.CacheAggregatesForWriting<T>(sizeLimit);
        return this;
    }

    /// <summary>
    ///     The <c>FetchForWriting</c> snapshot cache's own configuration — which types are enrolled, the
    ///     default cache's size limit, and the seam for supplying a cache of your own.
    /// </summary>
    /// <inheritdoc cref="CacheAggregatesForWriting{T}" />
    public AggregateWriteCacheOptions AggregateWriteCaching => EventGraph!.AggregateWriteCaching;

    /// <summary>
    ///     Run inline projections' side effects when an inline projection is applied during
    ///     <c>SaveChangesAsync</c>. On by default since Fisher 2.0 (fisher#621), so an application
    ///     whose inline projections raise events or publish messages now runs them, inside every
    ///     <c>SaveChangesAsync</c> that touches the projection and in its transaction. The store logs a
    ///     warning at startup naming each inline projection that overrides <c>RaiseSideEffects()</c>
    ///     (fisher#682). <see cref="StoreOptions.RestoreV1Defaults" /> turns it off.
    /// </summary>
    public bool EnableSideEffectsOnInlineProjections { get; set; } = true;

    /// <summary>
    ///     Have the async daemon write the extended columns of the event progression table (heartbeat,
    ///     agent status, pause reason, node, the shard's failure and parked count) for monitoring tools.
    ///     On by default since Fisher 2.0 (fisher#664, following marten#5763);
    ///     <see cref="StoreOptions.RestoreV1Defaults" /> turns it off.
    /// </summary>
    /// <remarks>
    ///     The columns are created whatever this says. Only whether the daemon writes and reads them
    ///     follows the flag, so two stores over one file with different settings don't drop each other's
    ///     columns.
    /// </remarks>
    public bool EnableExtendedProgressionTracking { get; set; } = true;

    /// <summary>
    ///     How often an idle high-water agent re-stamps <c>last_updated</c> on its progression row to
    ///     show its poll loop is still cycling. Five seconds by default; zero or less turns it off.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         fisher#60. The mark's <c>last_updated</c> otherwise moves only when the mark
    ///         <em>advances</em>, so a quiet store is indistinguishable from a dead daemon and the
    ///         high-water health check has nothing but the sequence-gap heuristic to go on. This is what
    ///         makes the column an honest liveness signal, and it needs no extra column and no dependency
    ///         on <see cref="EnableExtendedProgressionTracking" /> — which does not help here anyway, as
    ///         JasperFx's progression writer drops high-water states outright.
    ///     </para>
    ///     <para>
    ///         <b>It is a periodic write, and on SQLite that means the file's one write lock.</b> Small
    ///         and brief, but the reason it is throttled rather than done on every poll: at the daemon's
    ///         default one-second idle cadence an otherwise read-only store would become a permanent
    ///         1 Hz writer. Keep it comfortably below the health check's staleness threshold — the
    ///         defaults are five seconds against thirty.
    ///     </para>
    /// </remarks>
    public TimeSpan HighWaterLivenessInterval { get; set; } = TimeSpan.FromSeconds(5);

    bool IEventStoreInstrumentation.ExtendedProgressionEnabled
    {
        get => EnableExtendedProgressionTracking;
        set => EnableExtendedProgressionTracking = value;
    }

    /// <summary>
    ///     Optional observer invoked best-effort after each successful commit with the events appended in
    ///     that unit of work.
    /// </summary>
    public Action<IReadOnlyList<IEvent>>? AppendObserver { get; set; }

    /// <summary>
    ///     Where a projection's side-effect messages go. Defaults to a no-op that drops them.
    /// </summary>
    /// <remarks>
    ///     Fisher itself has no message bus and no outbox table, so the default
    ///     <c>NulloMessageOutbox</c> discards every published message rather than throwing. Replace this
    ///     with a bus integration's implementation to give <c>PublishMessage</c> somewhere to go — the
    ///     batch it vends chooses its own delivery guarantee through
    ///     <see cref="Events.Messaging.IMessageBatch.BeforeCommitAsync" /> (transactional) or
    ///     <see cref="Events.Messaging.IMessageBatch.AfterCommitAsync" /> (post-commit).
    /// </remarks>
    public Events.Messaging.IMessageOutbox MessageOutbox { get; set; }
        = Events.Messaging.NulloMessageOutbox.Instance;

    /// <summary>
    ///     Pre-register an event type. Not strictly necessary — event types are registered on the fly as
    ///     they are appended — but pre-registration lets the async daemon resolve an event type name
    ///     before that process has ever appended one.
    /// </summary>
    public void AddEventType<TEvent>() where TEvent : notnull => EventGraph!.AddEventType(typeof(TEvent));

    /// <inheritdoc cref="AddEventType{TEvent}" />
    public void AddEventType(Type eventType) => EventGraph!.AddEventType(eventType);

    /// <inheritdoc cref="AddEventType{TEvent}" />
    public void AddEventTypes(IEnumerable<Type> eventTypes)
    {
        foreach (var eventType in eventTypes)
        {
            EventGraph!.AddEventType(eventType);
        }
    }

    /// <summary>
    ///     Register a tag type for Dynamic Consistency Boundary (DCB) support with an explicit table
    ///     suffix.
    /// </summary>
    /// <remarks>
    ///     Infers the tag's inner primitive by reflection. A trimmed or Native AOT application registers
    ///     through <see cref="RegisterTagType{TTag, TInner}(Func{TTag, TInner}, string?)" /> instead.
    /// </remarks>
    [RequiresUnreferencedCode(Fisher.Events.EventGraph.TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(Fisher.Events.EventGraph.TagTypeInferenceDynamicCode)]
    public ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
        => EventGraph!.RegisterTagType<TTag>(tableSuffix);

    /// <inheritdoc cref="RegisterTagType{TTag}(string)" />
    [RequiresUnreferencedCode(Fisher.Events.EventGraph.TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(Fisher.Events.EventGraph.TagTypeInferenceDynamicCode)]
    public ITagTypeRegistration RegisterTagType<TTag>() where TTag : notnull
        => EventGraph!.RegisterTagType<TTag>();

    /// <inheritdoc cref="EventGraph.RegisterTagType{TTag, TInner}(Func{TTag, TInner}, string?)" />
    public ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper, string? tableSuffix = null)
        where TTag : notnull
        => EventGraph!.RegisterTagType(unwrapper, tableSuffix);

    /// <summary>
    ///     Whether the strong-typed identity of each aggregate projection is registered as a DCB tag type when the
    ///     store is built, so a projection keyed by, say, <c>TicketId</c> can be queried by that tag without
    ///     <see cref="RegisterTagType{TTag}()" /> (fisher#721, jasperfx#1349). On by default, as in Marten.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An explicit registration wins over a discovered one, and a primitive identity (<c>Guid</c>,
    ///         <c>string</c>, <c>int</c>, <c>long</c>, <c>short</c>) is never a tag. A discovered tag type is a tag
    ///         table like any other, named with the same snake_case suffix an explicit registration gets, and the
    ///         ordinary migration creates it. A projection identity discovery cannot register (under Native AOT, or
    ///         with trimmed members) is logged with the <c>RegisterTagType&lt;TTag, TInner&gt;</c> line that
    ///         replaces it, and never stops the store.
    ///     </para>
    ///     <para>
    ///         Fisher 1 did not discover tag types; <see cref="StoreOptions.RestoreV1Defaults" /> turns this off.
    ///     </para>
    /// </remarks>
    public bool AutoDiscoverTagTypes
    {
        get => EventGraph!.AutoDiscoverTagTypes;
        set => EventGraph!.AutoDiscoverTagTypes = value;
    }

    /// <summary>
    ///     Derive a DCB tag from an event's own data, wherever the event is built (fisher#716, jasperfx#1343).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Applies to ordinary appends, <c>StartStream</c>, boundary appends and aggregate handlers alike.
    ///         A rule declared on a base type or interface reaches every event assignable to it, and several
    ///         rules may contribute different tag types to one event. Return <c>null</c> to leave the event
    ///         untagged.
    ///     </para>
    ///     <para>
    ///         A tag type already on the event is left alone, so a rule never fights an explicit
    ///         <c>WithTag</c> or a <c>[DcbTag]</c> member. The tag type a rule produces must be registered
    ///         with <see cref="RegisterTagType{TTag}(string)" />; an unregistered one is refused when the event
    ///         is built. Forwarded to JasperFx's <see cref="JasperFx.Events.EventRegistry.TagWith{TEvent}" />,
    ///         the same rules Marten and Polecat apply.
    ///     </para>
    /// </remarks>
    public EventStoreOptions TagWith<TEvent>(Func<TEvent, object?> rule) where TEvent : notnull
    {
        EventGraph!.TagWith(rule);
        return this;
    }

    /// <summary>
    ///     Derive a DCB tag of type <typeparamref name="TTag" /> from an event's own data (fisher#724,
    ///     jasperfx#1356). Prefer it to <see cref="TagWith{TEvent}" />: it tags exactly the same way, and it also
    ///     records the tag type on the rule, so an Event Model can report the tag and
    ///     <c>EventRegistry.TagTypesFromRules</c> can list it without running the rule.
    /// </summary>
    /// <remarks>
    ///     Return <c>null</c> to leave the event untagged. This overload is for a reference-type tag; a
    ///     <see langword="struct" /> tag type binds to its <see cref="Nullable{T}" /> sibling. Forwarded to
    ///     JasperFx's typed <c>EventRegistry.TagWith&lt;TEvent, TTag&gt;</c>, the same rules Marten and Polecat
    ///     apply.
    /// </remarks>
    public EventStoreOptions TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : class
    {
        EventGraph!.TagWith<TEvent, TTag>(rule);
        return this;
    }

    /// <summary>
    ///     Derive a DCB tag of the <see langword="struct" /> type <typeparamref name="TTag" /> from an event's own
    ///     data, recording the tag type on the rule exactly as the reference-type overload does (fisher#724,
    ///     jasperfx#1356). Return <c>null</c> to leave the event untagged.
    /// </summary>
    public EventStoreOptions TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : struct
    {
        EventGraph!.TagWith<TEvent, TTag>(rule);
        return this;
    }

    /// <summary>
    ///     Derive every DCB tag an event carries from one store-wide rule (fisher#716, jasperfx#1343). Return
    ///     null or an empty sequence to add nothing.
    /// </summary>
    /// <remarks>
    ///     Runs after the <see cref="TagWith{TEvent}" /> rules registered before it, in registration order,
    ///     with the same rule for a tag type already on the event. Forwarded to JasperFx's
    ///     <see cref="JasperFx.Events.EventRegistry.TagEventsBy" />.
    /// </remarks>
    public EventStoreOptions TagEventsBy(Func<object, IEnumerable<object>?> tagger)
    {
        EventGraph!.TagEventsBy(tagger);
        return this;
    }

    /// <summary>
    ///     The registered tag rules. See <see cref="TagWith{TEvent}" /> and <see cref="TagEventsBy" />.
    /// </summary>
    public IReadOnlyList<JasperFx.Events.Tags.IEventTagRule> TagRules => EventGraph!.TagRules;

    /// <summary>
    ///     Register a transform that a stored-event rewrite (<see cref="JasperFx.Events.EventRewriteDefinition" />)
    ///     can name, to change events read as <typeparamref name="T" /> before the rewrite writes them back
    ///     (jasperfx#1215).
    /// </summary>
    /// <remarks>
    ///     This rewrites history. Projections, natural keys and tags built from the old events are not updated.
    /// </remarks>
    public void AddRewriteTransform<T>(string name, Func<T, T> transform) where T : class
        => EventGraph!.AddRewriteTransform(name, transform);

    /// <inheritdoc cref="EventGraph.AddMaskingRuleForProtectedInformation{T}(Action{T})" />
    public void AddMaskingRuleForProtectedInformation<T>(Action<T> masking) where T : notnull
        => EventGraph!.AddMaskingRuleForProtectedInformation(masking);

    /// <inheritdoc cref="EventGraph.AddMaskingRuleForProtectedInformation{T}(Func{T,T})" />
    public void AddMaskingRuleForProtectedInformation<T>(Func<T, T> masking) where T : notnull
        => EventGraph!.AddMaskingRuleForProtectedInformation(masking);
}
