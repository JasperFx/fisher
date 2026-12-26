using Fisher.Events;
using Fisher.Internal;
using Fisher.Storage;
using JasperFx;
using JasperFx.Events;

namespace Fisher;

/// <summary>
///     The root of a Fisher store: owns configuration and the database, and creates sessions.
///     Singleton, thread-safe, and expensive to build — one per application, as in Marten and Polecat.
/// </summary>
/// <remarks>
///     Partial: the <see cref="JasperFx.Events.IEventStore" /> surface — the explorer and diagnostic
///     methods monitoring tools read — lives in <c>DocumentStore.EventStore.cs</c>, implemented
///     explicitly so it does not crowd the store's own API. The store's <em>own</em> API is
///     <see cref="IDocumentStore" />, which this class implements implicitly.
/// </remarks>
public partial class DocumentStore : IDocumentStore
{
    public DocumentStore(StoreOptions options)
    {
        options.AssertValid();

        // wolverine#4986. Process-wide and idempotent: Microsoft.Data.Sqlite reports every failure as
        // non-transient, so without this a shard that lost the write lock is labelled as needing an
        // operator. Every store comes through here, which is why it lives here rather than in AddFisher.
        SqliteTransientFailures.Register();

        Options = options;
        Tenancy = options switch
        {
            // Dynamic first: a source is a strictly later-binding answer than a fixed list, so a store
            // configured with both meant the one that can still change its mind.
            { TenantSource: { } source } => new DynamicTenancy(options, source),
            { TenantDatabases: { } configured } => new SeparateDatabaseTenancy(options, configured),
            _ => new DefaultTenancy(options)
        };

        Database = Tenancy.Default;
        options.StorageDatabase = Database;
        options.SharedTenantFiles = Tenancy.SharedFiles();
        options.Tenancy = Tenancy;

        // Register the self-aggregating types whose evolvers the source generator emitted, so
        // Projections.AllAggregateTypes() reports an aggregate that was never registered by hand.
        // Discovery is by assembly-level [GeneratedEvolver] attribute, and the scan skips framework
        // assemblies, so this is cheap enough to do unconditionally at construction — which is the
        // only place it can happen, since the point is to know about types nobody mentioned.
        options.Projections.DiscoverGeneratedEvolvers(AppDomain.CurrentDomain.GetAssemblies());

        // Every upcast transformation's TARGET event type is registered here (fisher#191), because
        // nothing else will. The old type is usually gone from the codebase — dropping it is the
        // point of an upcast — so no AddEventType, no projection registration and no append ever
        // mentions the new type either; a store that only READS upcast rows would otherwise have no
        // mapping for the type its own transformation produces, and hydration would build one per
        // read rather than once. Done at construction because a transformation may be registered
        // through the shared JasperFx.Events.Upcasting surface, which Fisher does not own a hook in.
        foreach (var transformation in options.EventGraph.Upcasters.AllTransformations)
        {
            options.EventGraph.AddEventType(transformation.EventType);
        }

        // A flat table's physical name folds in the store's logical schema, and this is the first
        // moment that schema is final — the projection and DatabaseSchemaName are usually set in the
        // same configuration lambda, in whichever order the caller wrote them. A composite's members too
        // (fisher#811).
        foreach (var flatTable in options.Projections.AllFlatTableProjections())
        {
            flatTable.ResolveTableName(options.DatabaseSchemaName);
        }

        // fisher#638. A versioned aggregation projection's document gets a table of its own, as on
        // Marten. Here because a projection's Version and the document's alias are both final now, and
        // before anything below reads a table name.
        options.Schema.ApplyProjectionVersions();

        // Every document type configured so far has to have an identity, and this is the first moment
        // that is settled: Schema.For<T>().Identity(x => x.Member) can name one the conventions did
        // not find, so the mapping cannot refuse while it is being created (fisher#218) without making
        // the rescue unreachable for exactly the types it exists for. Refusing here keeps the property
        // that mattered — a document type Fisher cannot store is a configuration-time error naming the
        // type, rather than an InvalidOperationException on somebody's first save.
        options.Schema.AssertEveryMappingHasIdentity();
        options.Schema.AssertForeignKeysCanBeEnforced();

        // fisher#356. The serializer is final here too — ConfigureSerialization replaces it wholesale —
        // and nothing has serialized a document yet.
        options.ApplyValueTypeConverters();
        options.ExcludeBinaryDataFromJson();

        // fisher#621. RestoreV1Defaults() marks what it can only apply now: the serializer can still be
        // replaced and projections registered after the call, and both are final here.
        options.ApplyRestoredV1Defaults();

        // fisher#257. Beside AssertEveryMappingHasIdentity for the same reason: this is the first
        // moment the configuration is final — an IConfigureFisher contribution may have added a
        // document type or turned conjoined tenancy on long after the configuration lambda ran — and
        // a configuration error belongs here rather than on somebody's first save. It covers every
        // type the schema has mapped by now; a type mapped lazily later is caught where its table is
        // provisioned, which is the only place it can be.
        SharedFileTenancyGuard.AssertTenantsSharingAFileCanBeToldApart(options, Tenancy);

        // fisher#733. A dynamic tenancy's tenants keep arriving after this, so from here on it runs the
        // same check for each one it registers.
        (Tenancy as DynamicTenancy)?.GuardRegistrations();

        // fisher#335. Conjoined events projected into a single-tenant document fold two tenants'
        // same-id streams into one row, silently. Here for the same reason as the two checks above:
        // the projection and the document's tenancy may be configured in either order, or by an
        // IConfigureFisher contribution, and only now is the answer final.
        Projections.ProjectionTenancyGuard.AssertAggregateDocumentsMatchEventTenancy(options);

        // fisher#721 / jasperfx#1349. A strong-typed projection identity becomes a tag type, when
        // Events.AutoDiscoverTagTypes is on (the default). Here because the projections are final now (an
        // IConfigureFisher contribution may have added one), before AssertValidity, which refuses
        // IdentityFromTag<TTag>() over an unregistered tag type, and before anything reads EventGraph.TagTypes
        // to build the tag tables. A registration discovery cannot make is logged and never thrown.
        // fisher#776: an identity wrapping a value no tag table can hold is passed over and logged rather than
        // registered, and a tag type registered some other way that no tag table can hold is refused here, not
        // at schema build.
        var tagDiscoveryLogger = options.LogFactory is { } logFactory
            ? Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<DocumentStore>(logFactory)
            : null;
        options.EventGraph.DiscoverTagTypesFrom(
            options.EventGraph.ProjectionsForTagDiscovery(options.Projections.All, tagDiscoveryLogger),
            tagDiscoveryLogger);
        options.EventGraph.AssertTagTypesAreSupported();

        // Builds the async shard registry and fails fast on duplicate projection names.
        options.Projections.AssertValidity(options);

        // fisher#692: after AssertValidity, which resolves the mapped keys this reads.
        options.Projections.AssertNaturalKeysAreNotStreamIdentities();

        // fisher#696: Fisher runs no backfills, so a version-bumped aggregate cannot start from the prior mark.
        options.Projections.AssertNoPriorVersionMarkOnVersionedAggregates();

        // Built once here rather than per session: BuildForInline compiles each projection.
        options.Projections.BuildInlineProjections();

        WarnAboutInlineSideEffects(options);

        // fisher#208. The change-set counters, if any were asked for. Registered here rather than at
        // opt-in time because a Track… call may come from an IConfigureFisher contribution long after
        // the configuration lambda ran, and this is the first moment the set is final — the same
        // reason the flat-table rename above happens here. Conditional, so a store with no counters
        // carries no extra listener at all.
        // Stamped here rather than in StoreOptions' constructor, where the name is not set yet and an
        // IConfigureFisher contribution has not run.
        options.OpenTelemetry.StoreName = options.StoreName;

        // fisher#621: fisher.events.appended is on by default in Fisher 2.0, unless RestoreV1Defaults().
        options.OpenTelemetry.ApplyDefaultInstruments();

        if (options.OpenTelemetry.Applications.Count > 0)
        {
            options.Listeners.Add(new Services.FisherCommitMetrics(options.OpenTelemetry));
        }
    }

    /// <summary>
    ///     Build a store from an inline configuration, mirroring Marten's
    ///     <c>DocumentStore.For(opts =&gt; ...)</c>.
    /// </summary>
    public static DocumentStore For(Action<StoreOptions> configure)
    {
        var options = new StoreOptions();
        configure(options);
        return new DocumentStore(options);
    }

    /// <summary>
    ///     Build a store against a connection string with all defaults.
    /// </summary>
    public static DocumentStore For(string connectionString)
        => For(options => options.ConnectionString = connectionString);

    public StoreOptions Options { get; }

    /// <summary>
    ///     Which database a tenant's data lives in (fisher#47).
    /// </summary>
    /// <remarks>
    ///     <see cref="DefaultTenancy" /> unless the store called
    ///     <see cref="StoreOptions.MultiTenantedDatabases" /> — one file for every tenant, which is what
    ///     conjoined tenancy and single-tenant stores both want.
    /// </remarks>
    public ITenancy Tenancy { get; }

    /// <summary>
    ///     The database a store-level operation uses when no tenant is named.
    /// </summary>
    /// <remarks>
    ///     Under database-per-tenant this is the default tenant's file, and is <em>not</em> every
    ///     tenant's — reach the rest through <see cref="Tenancy" />. Kept as a property because it is
    ///     the answer for every store that is not database-per-tenant, which is nearly all of them.
    /// </remarks>
    public FisherDatabase Database { get; }

    /// <summary>
    ///     Cleaning, resetting, and the Hi-Lo knobs — everything outside the session API.
    /// </summary>
    public AdvancedOperations Advanced => _advanced ??= new AdvancedOperations(this);

    /// <summary>
    ///     The projection coordinator currently running this store's daemons, or null when none is.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Set by <c>FisherDaemonHostedService</c> when the host starts it and cleared when it
    ///         stops, so it is a fact about <em>right now</em> rather than about registration:
    ///         <c>AddAsyncDaemon(DaemonMode.ExternallyManaged)</c> leaves it null, and so does a store
    ///         built directly with <see cref="For(System.Action{StoreOptions})" />.
    ///     </para>
    ///     <para>
    ///         It exists because <see cref="AdvancedOperations.ResetAllDataAsync" /> has to pause the
    ///         daemon around the wipe (fisher#138) and reaches the store, not the container. Deliberately
    ///         <b>not</b> a general escape hatch onto the coordinator — application code resolves
    ///         <c>IProjectionCoordinator</c> from DI, which is the store-agnostic route and the one the
    ///         siblings offer.
    ///     </para>
    /// </remarks>
    internal JasperFx.Events.Daemon.IProjectionCoordinator? RunningDaemons { get; set; }

    private AdvancedOperations? _advanced;

    internal EventGraph EventGraph => Options.EventGraph;

    /// <summary>
    ///     Open a lightweight session — no identity map, no dirty tracking.
    /// </summary>
    /// <param name="tenantId">
    ///     The tenant every operation in the session is scoped to. Defaults to the single-tenant
    ///     default.
    /// </param>
    public IDocumentSession LightweightSession(string? tenantId = null)
        => OpenSession(new SessionOptions { TenantId = tenantId ?? StorageConstants.DefaultTenantId });

    /// <summary>
    ///     Open a session with an identity map — a document loaded or stored under an identity is
    ///     handed back as the same instance for the rest of the session (fisher#31).
    /// </summary>
    /// <remarks>
    ///     The map covers loads by id and <c>Query&lt;T&gt;()</c> alike. See
    ///     <see cref="DocumentTracking.IdentityOnly" /> for what it buys and what it costs.
    /// </remarks>
    public IDocumentSession IdentitySession(string? tenantId = null)
        => OpenSession(new SessionOptions
        {
            TenantId = tenantId ?? StorageConstants.DefaultTenantId,
            Tracking = DocumentTracking.IdentityOnly
        });

    /// <summary>
    ///     Open a session that detects changes to the documents it loaded, so
    ///     <c>SaveChangesAsync</c> writes them without <c>Store</c> being called.
    /// </summary>
    /// <remarks>
    ///     Includes the identity map. See <see cref="DocumentTracking.DirtyTracking" /> for the cost —
    ///     a serialized snapshot per document read, and a re-serialization per document per commit.
    /// </remarks>
    public IDocumentSession DirtyTrackedSession(string? tenantId = null)
        => OpenSession(new SessionOptions
        {
            TenantId = tenantId ?? StorageConstants.DefaultTenantId,
            Tracking = DocumentTracking.DirtyTracking
        });

    /// <summary>
    ///     Open a session configured by <see cref="SessionOptions" /> — a tenant, a tracking mode, a
    ///     timeout, or a connection or transaction of your own to run inside.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>There is no <c>LightweightSession(SessionOptions)</c> and no <c>OpenSessionAsync</c>,
    ///         where Polecat has both.</b> Tracking is a property of the options rather than a choice of
    ///         constructor — <see cref="SessionOptions.Tracking" /> defaults to
    ///         <see cref="DocumentTracking.None" />, so this method already <em>is</em> the lightweight
    ///         one and the first would be a second name for it. And a session opens its connection
    ///         lazily on first use, so the second would be an asynchronous method with nothing to await;
    ///         Polecat needs the async form because its session may open a connection eagerly.
    ///     </para>
    /// </remarks>
    public IDocumentSession OpenSession(SessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The database is resolved per session from the tenant, which is the whole of what
        // database-per-tenant changes about the session path — under DefaultTenancy every tenant
        // resolves the one database, so nothing moves for a store that did not ask for this.
        var database = databaseForSession(options.TenantId);

        // fisher#393: once the lookup has matched case-insensitively, the session stamps and filters by
        // the spelling the tenancy knows, so "ACME" and "acme" are one tenant all the way down.
        return new FisherSession(Options, database, options, Tenancy.TenantIdFor(options.TenantId));
    }

    /// <summary>
    ///     The database a session for <paramref name="tenantId" /> runs against.
    /// </summary>
    /// <remarks>
    ///     fisher#796: under database-per-tenant a session that names no tenant has no database to use, and is
    ///     refused with JasperFx's <see cref="DefaultTenantUsageDisabledException" />, as in Marten and Polecat. It
    ///     used to be the tenancy's <see cref="UnknownTenantException" /> for <c>*DEFAULT*</c>, which reads as a typo
    ///     in a tenant id rather than a missing one. The lookup is <see cref="ITenancy.ExistingDatabaseFor" />, so a
    ///     dynamic tenancy is never asked to provision a database for the default tenant, and a store that did
    ///     configure a tenant with that id still gets it.
    /// </remarks>
    private FisherDatabase databaseForSession(string tenantId)
    {
        if (Tenancy is DefaultTenancy || tenantId != StorageConstants.DefaultTenantId)
        {
            return Tenancy.DatabaseFor(tenantId);
        }

        try
        {
            return Tenancy.ExistingDatabaseFor(tenantId);
        }
        catch (UnknownTenantException)
        {
            throw new DefaultTenantUsageDisabledException();
        }
    }

    /// <summary>
    ///     A session pinned to one database rather than resolved from a tenant id (fisher#57).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The daemon's direction of travel is the opposite of an application's. An application says
    ///         "this tenant" and the store finds the file; a shard already <em>is</em> a file — it read
    ///         its events from one and must write its documents to the same one — and needs a session
    ///         there. Resolving through <see cref="ITenancy.DatabaseFor" /> would round-trip through a
    ///         tenant id that, under <see cref="DefaultTenancy" />, does not identify a database at all.
    ///     </para>
    ///     <para>
    ///         The tenant is the database's own under database-per-tenant, so a projection's writes are
    ///         stamped for the tenant whose events produced them. Under every other tenancy the database
    ///         knows no tenant and the caller's answer stands — which is what keeps a conjoined store's
    ///         shard writing per tenant as it always did.
    ///     </para>
    /// </remarks>
    /// <summary>
    ///     Pull in tenants that have appeared since the store was built (fisher#58).
    /// </summary>
    /// <remarks>
    ///     A no-op under every tenancy but <see cref="DynamicTenancy" />, where the set of tenants is
    ///     asked for rather than declared. Sessions do not need it — a tenant resolves the moment it is
    ///     named — so this is for the callers that enumerate: the startup migration and the daemon.
    /// </remarks>
    internal ValueTask RefreshTenantsAsync(CancellationToken token = default)
        => Tenancy is DynamicTenancy dynamic ? dynamic.RefreshAsync(token) : ValueTask.CompletedTask;

    internal IDocumentSession OpenSessionOn(FisherDatabase database, string? tenantId = null)
    {
        var options = new SessionOptions
        {
            TenantId = database.TenantId ?? tenantId ?? StorageConstants.DefaultTenantId
        };

        return new FisherSession(Options, database, options);
    }

    /// <summary>
    ///     Open a read-only session.
    /// </summary>
    /// <remarks>
    ///     <b>The narrowing is a convention, not a guarantee.</b> Fisher has no query-only session
    ///     type — <see cref="IQuerySession" /> is the read half of <see cref="IDocumentSession" /> —
    ///     so this is the same session as <see cref="LightweightSession" />, and casting it back to
    ///     <see cref="IDocumentSession" /> yields a working write handle. That is deliberate: a second
    ///     session type would cost a connection per scope to express a distinction the store does not
    ///     make. Use it to say what a piece of code intends, not to stop it doing otherwise.
    /// </remarks>
    public IQuerySession QuerySession(string? tenantId = null) => LightweightSession(tenantId);

    /// <inheritdoc cref="QuerySession(string)" />
    public IQuerySession QuerySession(SessionOptions options) => OpenSession(options);

    /// <summary>
    ///     Apply every configured schema change to every database this store spans.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Fisher applies schema changes explicitly rather than lazily on first use. SQLite
    ///         serializes writers at the file level, so a lazy first-use migration would have every
    ///         session racing to take the write lock for DDL on startup.
    ///     </para>
    ///     <para>
    ///         <b>Under database-per-tenant this migrates N files, and a partial failure is reported per
    ///         database rather than swallowed</b> (fisher#47). Migrating a hundred tenants and stopping
    ///         at the fortieth leaves a store in mixed versions either way; what
    ///         <see cref="TenantMigrationException" /> adds is that the caller is told which tenants are
    ///         migrated and which are not, instead of one exception naming whichever failed first.
    ///     </para>
    /// </remarks>
    public async Task ApplyAllConfiguredChangesToDatabaseAsync(CancellationToken token = default)
    {
        // Under dynamic tenancy the store has resolved nothing yet, so without this a startup migration
        // would find no databases and report success. A tenant that appears later migrates itself on
        // first connection, which is what makes this a starting point rather than the whole story.
        await RefreshTenantsAsync(token).ConfigureAwait(false);

        var databases = Tenancy.AllDatabases();

        if (databases.Count == 1)
        {
            await databases[0].ApplyAllConfiguredChangesToDatabaseAsync(ct: token).ConfigureAwait(false);
            return;
        }

        var migrated = new List<string>();
        var failures = new Dictionary<string, Exception>();

        // Sequentially, and that is not laziness. Every tenant's migration takes its own file's write
        // lock, so running them in parallel would win nothing on the DDL itself and would hold N
        // connections open at once against a pool ceiling that sizes one file.
        foreach (var database in databases)
        {
            try
            {
                await database.ApplyAllConfiguredChangesToDatabaseAsync(ct: token).ConfigureAwait(false);
                migrated.Add(database.Identifier);
            }
            catch (Exception e)
            {
                failures[database.Identifier] = e;
            }
        }

        if (failures.Count > 0)
        {
            throw new TenantMigrationException(migrated, failures);
        }
    }

    /// <summary>
    ///     Throw if any database this store spans does not already match the configured schema, without
    ///     changing anything (fisher#172).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The read half of <see cref="ApplyAllConfiguredChangesToDatabaseAsync" />, and the same
    ///         question <c>db-assert</c> asks — so a deployment that applies its schema out of band can
    ///         verify it, and a host can refuse to start against a database it would silently misread.
    ///     </para>
    ///     <para>
    ///         <b>Every database, not just the default</b>, and reported per database for the same
    ///         reason the migration is: under database-per-tenant, asserting one file and calling the
    ///         store verified is the answer most likely to be wrong. Unlike the migration this stops at
    ///         the first mismatch — there is nothing partial to report, and the caller's next act is to
    ///         look at the one that failed.
    ///     </para>
    /// </remarks>
    public async Task AssertDatabaseMatchesConfigurationAsync(CancellationToken token = default)
    {
        await RefreshTenantsAsync(token).ConfigureAwait(false);

        foreach (var database in Tenancy.AllDatabases())
        {
            await database.AssertDatabaseMatchesConfigurationAsync(token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await Tenancy.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="Storage.FisherDatabase.Dispose" />
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Tenancy.Dispose();
    }

    /// <summary>
    ///     fisher#682, following marten#6144: since Fisher 2.0 side effects run on inline projections by default,
    ///     inside every <c>SaveChangesAsync</c> that touches the projection. In Fisher 1 a <c>RaiseSideEffects()</c>
    ///     override on an Inline projection never ran, so an upgraded application can start publishing messages or
    ///     appending events on commit without changing a line. Said once per projection when the store is built.
    /// </summary>
    private static void WarnAboutInlineSideEffects(StoreOptions options)
    {
        if (options.LogFactory is not { } factory) return;

        var names = InlineProjectionsThatRaiseSideEffects(options);
        if (names.Count == 0) return;

        var logger = Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<DocumentStore>(factory);
        foreach (var name in names)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                "Inline projection {Projection} overrides RaiseSideEffects(), so its side effects run inside every SaveChangesAsync() that touches it, in the same transaction, and any messages it publishes or events it appends go out with that commit. This is the Fisher 2.0 default; in Fisher 1 the override never ran for an Inline projection. Set opts.Events.EnableSideEffectsOnInlineProjections = false, or call opts.RestoreV1Defaults(), to keep the Fisher 1 behavior",
                name);
        }
    }

    /// <summary>
    ///     The names of the Inline projections whose side effects run on commit: none unless
    ///     <see cref="EventStoreOptions.EnableSideEffectsOnInlineProjections" /> is on, and then each one that
    ///     overrides <c>RaiseSideEffects()</c> itself.
    /// </summary>
    internal static IReadOnlyList<string> InlineProjectionsThatRaiseSideEffects(StoreOptions options)
    {
        if (!options.Events.EnableSideEffectsOnInlineProjections) return [];

        return options.Projections.All
            .OfType<JasperFx.Events.Projections.ProjectionBase>()
            .Where(x => x.Lifecycle == JasperFx.Events.Projections.ProjectionLifecycle.Inline &&
                        OverridesRaiseSideEffects(x.GetType()))
            .Select(x => x.Name)
            .ToList();
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Projection types are registered by the application. A trimmed RaiseSideEffects override only means the startup warning is not written.")]
    private static bool OverridesRaiseSideEffects(Type projectionType)
    {
        try
        {
            // An override the application's own projection declares, not one inherited from JasperFx or Fisher
            return projectionType
                .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Any(m => m.Name == "RaiseSideEffects"
                          && m.DeclaringType != m.GetBaseDefinition().DeclaringType
                          && m.DeclaringType!.Assembly != typeof(JasperFx.Events.Projections.ProjectionBase).Assembly
                          && m.DeclaringType.Assembly != typeof(DocumentStore).Assembly);
        }
        catch (Exception)
        {
            // Only feeds a warning, so a reflection failure must never stop the store from building
            return false;
        }
    }
}
