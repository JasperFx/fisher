using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Fisher.Events;
using Fisher.Serialization;
using Fisher.Storage;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Documents;
using Microsoft.Data.Sqlite;
using Weasel.Sqlite;
using Weasel.Storage;

namespace Fisher.Internal;

/// <summary>
///     Fisher's session: a connection, a unit of work, and the dialect-neutral
///     <see cref="IStorageSession" /> seam the shared closed-shape storage runtime executes against.
/// </summary>
/// <remarks>
///     <para>
///         Queued operations are flushed by <see cref="SaveChangesAsync" /> inside a single
///         transaction. Unlike Polecat, which runs its unit of work with parallelism and therefore
///         aggregates failures, Fisher executes strictly sequentially on one connection — SQLite
///         permits only one writer at a time, so concurrency here would produce SQLITE_BUSY
///         contention against itself rather than throughput.
///     </para>
/// </remarks>
internal partial class FisherSession : IDocumentSession, ITenantOperations, IStorageSession, IEventTenancySource,
    JasperFx.IMetadataContext,
    IAsyncDisposable
{
    /// <summary>
    ///     The event store's tenancy style, for the shared single-stream projection base.
    /// </summary>
    /// <remarks>
    ///     <b>fisher#139.</b> <c>JasperFxSingleStreamProjectionBase.BuildSlicer</c> reads this to decide
    ///     whether to set <c>ForceSingleTenancy</c> on the slicer it builds. On a single-tenanted store,
    ///     events whose tenant ids disagree must still fold into one aggregate rather than being sliced
    ///     per tenant — wolverine#2053 / marten#4085, which only ever bit the async daemon, since live
    ///     and inline aggregation fold the same events correctly. Marten got that fix by overriding
    ///     <c>BuildSlicer</c> in its own subclass; ours is an empty class body, so we went without it
    ///     until jasperfx#723 moved the decision into the base. Answering here is the whole of our side.
    /// </remarks>
    public JasperFx.MultiTenancy.TenancyStyle EventTenancyStyle => Options.Events.TenancyStyle;

    private readonly List<Weasel.Storage.IStorageOperation> _operations;

    /// <summary>
    ///     Guards <see cref="_operations" />.
    /// </summary>
    /// <remarks>
    ///     <b>fisher#13.</b> A session is normally driven by one caller, but the async daemon is not
    ///     one caller: a multi-stream projection applies its slices concurrently onto the <em>same</em>
    ///     session, so two slices can queue their document writes at the same moment. <c>List&lt;T&gt;.Add</c>
    ///     is not thread-safe, and the way it fails here is silent — two concurrent adds can leave the
    ///     count incremented once, so one slice's write simply never reaches the batch. The batch then
    ///     commits the progression row for a range whose documents were only partly written, with no
    ///     error anywhere. Exactly the shape of fisher#12, one layer up.
    /// </remarks>
    private readonly System.Threading.Lock _operationsLock;

    /// <summary>
    ///     Guards the creation of every lazily-built field on this session.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>The second half of fisher#13.</b> That bug was the async daemon queueing onto one
    ///         session from several threads, and <see cref="_operationsLock" /> answered it for the
    ///         operation queue. Every other field here is created by a <c>??=</c>, which is a read, a
    ///         branch and a write — so two of JasperFx's concurrent projection slices arriving
    ///         together each construct one and <em>one of them is silently discarded</em>, along with
    ///         everything recorded on it.
    ///     </para>
    ///     <para>
    ///         <b>That is reachable on the daemon's own untracked sessions, which is why it is not
    ///         covered by the identity map's "a tracking session is single-threaded" argument below.</b>
    ///         <see cref="IStorageSession.Versions" /> is resolved by the numeric and optimistic
    ///         storages while <em>constructing</em> each upsert — on the calling thread, before
    ///         anything is queued — and the query provider is resolved by <c>Query&lt;T&gt;()</c>,
    ///         which is how a projection slice reads what it is about to fold into. A discarded
    ///         version tracker means a later guarded write compares against a version the session no
    ///         longer remembers reading.
    ///     </para>
    ///     <para>
    ///         Held only across construction, never across use: what has to be true is that exactly
    ///         one instance ever escapes. <c>marten#4657</c>/<c>#4667</c> is the same bug reached from
    ///         the other side — projection slices handed separate sessions that <em>shared</em> these
    ///         fields, where Fisher's slices share the session itself.
    ///     </para>
    /// </remarks>
    private readonly System.Threading.Lock _lazyLock = new();

    private List<IChangeTracker>? _changeTrackers;
    private readonly Sessions.IConnectionLifetime _lifetime;

    /// <summary>
    ///     The session this one is a tenant scope of, or null for an ordinary session (fisher#33).
    /// </summary>
    private readonly FisherSession? _parent;

    /// <summary>
    ///     One tenant scope per tenant, so <c>ForTenant("b")</c> twice is the same scope and its
    ///     queued events are collected once.
    /// </summary>
    private Dictionary<string, FisherSession>? _tenantScopes;
    private Dictionary<Type, object>? _itemMap;
    private IStorageSerializer? _storageSerializer;
    private int _tempTableNumber;
    private StorageVersionTracker? _versionTracker;
    private Storage.Sequences.EnlistedStorageDatabase? _enlistedDatabase;

    private IFisherSessionLogger _logger = NulloFisherLogger.Flyweight;
    private bool _unlogged = true;

    /// <summary>
    ///     This session's logger (fisher#207). Assignable, so one session can be traced without
    ///     turning logging on for the whole store — <c>session.Logger = new ConsoleFisherLogger()</c>.
    /// </summary>
    /// <remarks>
    ///     <b>A tenant scope forwards to the session that created it</b>, rather than holding a copy.
    ///     A scope shares the parent's unit of work, so its writes are the parent's commands and are
    ///     logged there; splitting one transaction's log across two loggers would be wrong, and a
    ///     caller who set <c>session.Logger</c> and then wrote through <c>ForTenant</c> would silently
    ///     not see those reads.
    /// </remarks>
    public IFisherSessionLogger Logger
    {
        get => _parent is null ? _logger : _parent.Logger;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (_parent is not null)
            {
                _parent.Logger = value;
                return;
            }

            _logger = value;

            // Cached rather than re-derived, because IsLogging is read on the hot path — see its
            // remarks. Recomputed here so that assigning the flyweight back turns the fast path on
            // again rather than leaving the session permanently on the slower branch.
            _unlogged = ReferenceEquals(value, NulloFisherLogger.Flyweight);
        }
    }

    /// <summary>
    ///     Whether anything would be recorded if this session logged right now. <b>Check this before
    ///     constructing any logging argument that is not already in hand.</b>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>fisher#165's lesson, applied before it could happen again.</b> That was a
    ///         <c>DaemonTrace.Record</c> call site whose interpolated-string argument was built ahead
    ///         of the gate that would have rejected it, so a facility documented as free cost an
    ///         allocation per call. The equivalent here is <c>RecordSavedChanges</c>, which needs a
    ///         <see cref="Services.IChangeSet" /> that <see cref="SaveChangesAsync" /> otherwise builds
    ///         only when a listener is registered.
    ///     </para>
    ///     <para>
    ///         Two tiers, cheapest first. <see cref="_unlogged" /> is a field read settled once per
    ///         session, and it is what makes a store built by hand — every test in this repository, and
    ///         every embedded use that never touches a container — pay a branch on a bool and nothing
    ///         else, with no interface dispatch at all. Only a session that actually has a logger goes
    ///         on to ask it, which <see cref="DefaultFisherLogger" /> answers with
    ///         <c>ILogger.IsEnabled(LogLevel.Debug)</c> — asked every time rather than cached, because
    ///         a host can change its levels while running.
    ///     </para>
    ///     <para>
    ///         <c>logging_seam.the_no_logger_path_allocates_nothing</c> pins the allocation claim
    ///         directly, and <c>a_disabled_logger_is_never_asked_for_a_change_set</c> pins that the
    ///         guard is at the call site rather than inside the logger.
    ///     </para>
    /// </remarks>
    internal bool IsLogging => _parent is null ? !_unlogged && _logger.Enabled : _parent.IsLogging;

    public FisherSession(StoreOptions options, FisherDatabase database, string tenantId)
        : this(options, database, new SessionOptions { TenantId = tenantId })
    {
    }

    /// <param name="tenantId">
    ///     The tenant id as the tenancy spells it (fisher#393), when it differs from what the caller passed
    ///     in <paramref name="sessionOptions" />. The caller's options object is left untouched.
    /// </param>
    public FisherSession(StoreOptions options, FisherDatabase database, SessionOptions sessionOptions,
        string? tenantId = null)
    {
        sessionOptions.AssertValid();

        Options = options;
        FisherDatabase = database;
        SessionOptions = sessionOptions;
        TenantId = tenantId ?? sessionOptions.TenantId;

        // Not copied to a ForTenant() scope, which reads its own tenant (fisher#665).
        TenantScope = sessionOptions.TenantScope;

        _operations = [];
        _operationsLock = new System.Threading.Lock();

        _lifetime = sessionOptions.ExternalConnection is { } external
            ? new Sessions.ExternalConnectionLifetime(external, sessionOptions.Transaction, options.Functions)
            : new Sessions.OwnedConnectionLifetime(database);

        Events = new EventOperations(this);

        // Through the property, so the fast-path flag is derived rather than being a second thing to
        // remember. A store with no logger hands back the flyweight, so this allocates nothing.
        Logger = options.Logger().StartSession(this);

        // Seed distributed tracing context onto the session so appended events carry it without the
        // application passing anything. Root, not Id: the correlation id identifies the whole trace,
        // while the parent identifies the operation that caused this one. Marten and Polecat read the
        // ambient activity exactly this way. A caller assigning either property afterwards wins,
        // which is the point of doing it here rather than at append time.
        CorrelationId = Activity.Current?.RootId;
        CausationId = Activity.Current?.ParentId;
    }

    /// <summary>
    ///     A tenant scope of <paramref name="parent" /> — a session in every respect except that it
    ///     shares the parent's connection and unit of work and cannot commit (fisher#33).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Why a real session rather than a delegating facade.</b> Polecat's
    ///         <c>NestedTenantSession</c> is 250 lines of one-line delegation, and a delegation site
    ///         that forgot to pass the tenant would be a silent cross-tenant write — precisely
    ///         fisher#51's failure mode. Everything a tenant scope needs to do differently is
    ///         "read a different <c>TenantId</c>", and a session already reads its own everywhere, so
    ///         constructing a second session is the version with no per-member correctness to get
    ///         wrong. <see cref="ITenantOperations" /> is then satisfied by the session itself.
    ///     </para>
    ///     <para>
    ///         <b>What is shared and what is not, and why each way round:</b>
    ///     </para>
    ///     <list type="bullet">
    ///         <item>
    ///             <b>Shared: the connection lifetime and the operation queue.</b> That is the feature —
    ///             one <c>BEGIN IMMEDIATE</c>, several tenants' rows.
    ///         </item>
    ///         <item>
    ///             <b>Not shared: the event operations.</b> Its pending-stream dictionary is keyed by
    ///             stream id, and under conjoined tenancy the same id in two tenants is two different
    ///             streams — one dictionary would merge them.
    ///         </item>
    ///         <item>
    ///             <b>Not shared: the identity map, the change trackers and the version tracker.</b>
    ///             All three are keyed by document identity, and identities are unique per tenant, not
    ///             globally. A shared map would hand one tenant's document back for another's id.
    ///         </item>
    ///         <item>
    ///             <b>Shared by delegation: the session metadata.</b> Correlation id, causation id, user
    ///             name and headers describe the unit of work, not the tenant, so a document written
    ///             for another tenant carries the same values as everything else in the transaction.
    ///         </item>
    ///     </list>
    /// </remarks>
    private FisherSession(FisherSession parent, string tenantId)
    {
        _parent = parent;

        Options = parent.Options;
        FisherDatabase = parent.FisherDatabase;
        SessionOptions = parent.SessionOptions;
        TenantId = tenantId;

        _lifetime = parent._lifetime;
        _operations = parent._operations;
        _operationsLock = parent._operationsLock;

        Events = new EventOperations(this, tenantId);

        // Nothing to do for the logger: a scope forwards Logger and IsLogging to its parent rather
        // than holding its own. See the Logger property for why.
    }

    /// <summary>
    ///     The shared contract's tenant scope (jasperfx#1502) is this session's own <see cref="ForTenant" />. Explicit,
    ///     because interface implementation is not return-type covariant.
    /// </summary>
    IDocumentWriteOperations IDocumentWriteOperations.ForTenant(string tenantId) => ForTenant(tenantId);

    /// <inheritdoc cref="IDocumentSession.ForTenant" />
    public ITenantOperations ForTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        // Flattened rather than nested: a scope of a scope is a scope of the session, so the
        // dictionary that collects pending work has one level to walk and Parent is always the
        // session that will commit.
        if (_parent is not null)
        {
            return _parent.ForTenant(tenantId);
        }

        // The exact spelling of this session's own tenant needs no tenancy lookup; any other id has to
        // be asked which file it is in and how it is spelled (fisher#415).
        if (tenantId != TenantId)
        {
            tenantId = ResolveTenantScope(tenantId);
        }

        if (tenantId == TenantId)
        {
            return this;
        }

        // Guarded for the same reason the operation queue is (fisher#13): a projection applying its
        // slices concurrently onto one session may reach here from several threads, and two
        // unsynchronised adds to a Dictionary lose an entry or corrupt it outright. Losing one here
        // means a whole tenant's queued work is never collected by SaveChangesAsync.
        lock (_lazyLock)
        {
            _tenantScopes ??= new Dictionary<string, FisherSession>();

            if (!_tenantScopes.TryGetValue(tenantId, out var scope))
            {
                scope = new FisherSession(this, tenantId);
                _tenantScopes[tenantId] = scope;
            }

            return scope;
        }
    }

    /// <summary>
    ///     Refuse a tenant whose rows live in another file, and answer with the tenancy's spelling of
    ///     the id (fisher#415).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>A scope shares this session's connection, so it can only ever write to this session's
    ///         file.</b> Under database-per-tenant a tenant in another file would otherwise get its rows
    ///         stamped with its id and written here — where its own sessions never look, and where this
    ///         file's tenant filters them out. Silent in both directions. Making it work would need a
    ///         transaction spanning two SQLite files, which is the one thing a scope exists to avoid.
    ///     </para>
    ///     <para>
    ///         <b>Same file, not same tenancy style</b>: co-located tenants under sharded tenancy share
    ///         one <see cref="FisherDatabase" />, and every tenant does under <see cref="DefaultTenancy" />,
    ///         so both keep the one-transaction cross-tenant write fisher#33 built.
    ///     </para>
    ///     <para>
    ///         <b><see cref="ITenancy.ExistingDatabaseFor" />, not <c>DatabaseFor</c></b>, because a refusal
    ///         must not provision: under directory tenancy <c>DatabaseFor</c> registers any id and its file
    ///         follows. Under database-per-tenant an id the tenancy does not know is refused by the
    ///         tenancy's own exception, where it used to be stamped onto this file's rows like any other.
    ///     </para>
    ///     <para>
    ///         The spelling is fisher#393's rule reached from here: <c>ForTenant("ACME")</c> stamps the
    ///         configured <c>acme</c>, and shares its scope with <c>ForTenant("acme")</c>.
    ///     </para>
    /// </remarks>
    private string ResolveTenantScope(string tenantId)
    {
        if (Options.Tenancy is not { } tenancy)
        {
            return tenantId;
        }

        var database = tenancy.ExistingDatabaseFor(tenantId);

        if (!ReferenceEquals(database, FisherDatabase)
            && !string.Equals(database.Identifier, FisherDatabase.Identifier, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"ForTenant(\"{tenantId}\") cannot be used from a session for tenant '{TenantId}': the two "
                + $"tenants are in different database files (database '{database.Identifier}', not this session's "
                + $"'{FisherDatabase.Identifier}'). A tenant scope shares its session's connection and "
                + "transaction, so writing for a tenant in another file would need a transaction across two "
                + "SQLite files. Open a session for that tenant instead, with "
                + $"store.LightweightSession(\"{tenantId}\").");
        }

        return tenancy.TenantIdFor(tenantId);
    }

    /// <inheritdoc />
    IDocumentSession ITenantOperations.Parent => _parent ?? this;

    /// <summary>
    ///     This session's tenant scopes, or an empty set. Never recursive — scopes are flattened.
    /// </summary>
    private IEnumerable<FisherSession> TenantScopes
        => _tenantScopes?.Values ?? Enumerable.Empty<FisherSession>();

    internal StoreOptions Options { get; }

    internal SessionOptions SessionOptions { get; }

    /// <summary>
    ///     fisher#665: the tenants this session reads in place of <see cref="TenantId" /> for conjoined
    ///     documents and events, or null to read its own tenant. Set only for the sessions
    ///     <c>QueryAcrossAllDatabasesAsync</c> opens.
    /// </summary>
    internal SessionTenantScope? TenantScope { get; }

    /// <summary>
    ///     The caller's transaction this session is enlisted in, or null for an ordinary session.
    /// </summary>
    internal SqliteTransaction? EnlistedTransaction => _lifetime.EnlistedTransaction;

    /// <summary>
    ///     The <c>BEGIN IMMEDIATE</c> transaction this session opened to take the file's write lock for an
    ///     exclusive fetch (fisher#689), held until <see cref="SaveChangesAsync" /> commits it or the session
    ///     is disposed. Null otherwise. A tenant scope reads its parent's, because the two share a connection.
    /// </summary>
    internal SqliteTransaction? HeldTransaction => _parent?.HeldTransaction ?? _heldTransaction;

    private SqliteTransaction? _heldTransaction;

    /// <summary>
    ///     The transaction every statement this session runs has to name: the caller's, for an enlisted
    ///     session, or the one an exclusive fetch is holding. Null for an ordinary session between units of
    ///     work.
    /// </summary>
    internal SqliteTransaction? ActiveTransaction => EnlistedTransaction ?? HeldTransaction;

    /// <summary>
    ///     Take the database file's write lock for this session and hold it until the unit of work commits
    ///     or the session is disposed (fisher#689). What <c>FetchForExclusiveWriting</c>,
    ///     <c>AppendExclusive</c> and <c>WriteExclusivelyToAggregate</c> do before they read.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>SQLite has no row lock, so the lock is the file's.</b> Marten and Polecat lock the stream's
    ///         row, and a competing writer on another stream carries on. Here the write lock is per database
    ///         file, so while this session holds it every other writer on the file waits, whatever stream it
    ///         writes to. Readers are not blocked under WAL. That is the price of the guarantee, and why the
    ///         lock should be held for as short a time as the work allows.
    ///     </para>
    ///     <para>
    ///         <b>A competing exclusive writer waits rather than failing</b>, which is the whole point: its
    ///         <c>BEGIN IMMEDIATE</c> waits in SQLite's busy handler until this session commits or rolls back.
    ///         It gives up only after the busy timeout and every retry the resilience pipeline allows, and then
    ///         surfaces as <see cref="JasperFx.Events.StreamLockedException" />, as on the siblings.
    ///     </para>
    ///     <para>
    ///         <b>The tables are made sure of before the lock is taken.</b> Creating one is a migration on a
    ///         connection of its own, which would wait on the lock this session is about to hold. So the event
    ///         tables, the aggregate's document table and every inline projection's tables are ensured first;
    ///         a document type first seen after the lock is taken is asserted rather than created, as for an
    ///         enlisted session.
    ///     </para>
    ///     <para>
    ///         An enlisted session takes nothing: the caller owns the transaction, and the lock is theirs to
    ///         hold. A second exclusive fetch in the same session finds the lock already held.
    ///     </para>
    /// </remarks>
    internal async Task AcquireExclusiveWriteLockAsync(object streamIdentity, Type? aggregateType,
        CancellationToken token)
    {
        if (_parent is not null)
        {
            await _parent.AcquireExclusiveWriteLockAsync(streamIdentity, aggregateType, token).ConfigureAwait(false);
            return;
        }

        // A projection batch's session commits in the batch's own transaction, which the daemon opens on
        // another connection: a second BEGIN IMMEDIATE here would wait on that one forever. The batch's
        // transaction already serializes its writes, so the fetch stays the optimistic read there.
        if (EnlistedTransaction is not null || _heldTransaction is not null || ParticipantsOwnedByBatch)
        {
            return;
        }

        await EnsureEventStorageAsync(token).ConfigureAwait(false);
        await EnsureTablesForExclusiveWritingAsync(aggregateType, token).ConfigureAwait(false);

        var connection = await ConnectionAsync(token).ConfigureAwait(false);

        try
        {
            await Options.ResiliencePipeline.ExecuteAsync(async ct =>
            {
                var waitedFrom = Options.OpenTelemetry.StartWriteLockWait();

                _heldTransaction = await BeginWriteTransactionAsync(connection, ct).ConfigureAwait(false);

                Options.OpenTelemetry.RecordWriteLockWait(waitedFrom, Services.OpenTelemetryOptions.SessionHolder);
            }, token).ConfigureAwait(false);
        }
        catch (SqliteException e) when (Storage.FisherResilienceDefaults.IsTransient(e))
        {
            throw new JasperFx.Events.StreamLockedException([streamIdentity], e);
        }
    }

    /// <summary>
    ///     The document tables an exclusive unit of work is likely to write, created before the lock is taken.
    /// </summary>
    private async Task EnsureTablesForExclusiveWritingAsync(Type? aggregateType, CancellationToken token)
    {
        var types = Options.Projections.All
            .Where(x => x.Lifecycle == JasperFx.Events.Projections.ProjectionLifecycle.Inline)
            .SelectMany(x => x.PublishedTypes())
            .ToList();

        if (aggregateType is not null)
        {
            types.Add(aggregateType);
        }

        foreach (var type in types.Distinct())
        {
            if (Options.Projections.StorageProviders.HasProviderFor(type) || !Options.Schema.HasMappingFor(type))
            {
                continue;
            }

            await FisherDatabase.EnsureDocumentTableAsync(type, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Commit the held exclusive transaction, releasing the file's write lock.
    /// </summary>
    private async Task CommitHeldTransactionAsync(CancellationToken token)
    {
        if (_heldTransaction is not { } held)
        {
            return;
        }

        _heldTransaction = null;

        try
        {
            await held.CommitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await held.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Roll the held exclusive transaction back, releasing the file's write lock. Never throws: it runs on
    ///     the way out of a failure, or from disposal.
    /// </summary>
    private void RollBackHeldTransaction()
    {
        if (_heldTransaction is not { } held)
        {
            return;
        }

        _heldTransaction = null;

        try
        {
            held.Rollback();
        }
        catch (Exception)
        {
            // Already rolled back with a failed statement, or the connection is gone. Either way the lock
            // is released with it.
        }

        held.Dispose();
    }

    /// <summary>
    ///     The command timeout every statement this session runs carries — the session's own, or the
    ///     store's.
    /// </summary>
    internal int CommandTimeout => SessionOptions.Timeout ?? Options.CommandTimeout;

    internal FisherDatabase FisherDatabase { get; }

    internal EventGraph EventGraph => Options.EventGraph;

    internal Serialization.ISerializer FisherSerializer => Options.Serializer;

    /// <summary>
    ///     Every operation queued for the next <see cref="SaveChangesAsync" />.
    /// </summary>
    /// <remarks>
    ///     A snapshot, not the live list — see <see cref="_operationsLock" />. Enumerating the list
    ///     itself while a projection slice is still queueing would throw or skip.
    /// </remarks>
    internal IReadOnlyList<Weasel.Storage.IStorageOperation> PendingOperations
    {
        get
        {
            lock (_operationsLock)
            {
                return _operations.ToArray();
            }
        }
    }

    /// <summary>
    ///     The event store operations for this session.
    /// </summary>
    public EventOperations Events { get; }

    /// <summary>
    ///     Start a batch of reads to be run together.
    /// </summary>
    /// <remarks>
    ///     Built here rather than on <see cref="Events" />, which now forwards to this. The batch needs
    ///     both halves — the event operations for the DCB reads and the session for the document ones —
    ///     so the two spellings differ only in which one the caller happened to reach it through.
    /// </remarks>
    public Batching.IBatchedQuery CreateBatchQuery() => new Batching.FisherBatchedQuery(Events, this);

    /// <summary>
    ///     jasperfx#669 — the store-agnostic route from a session to its event store.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>These two lines are not redundant with <see cref="Events" /> above, and deleting
    ///         them breaks nothing at compile time.</b> C# interface implementation is not return-type
    ///         covariant: a property declared as <see cref="EventOperations" /> does not satisfy a
    ///         contract member declared as <see cref="IQueryEventStore" />, even though
    ///         <see cref="EventOperations" /> implements it. Without an explicit implementation the
    ///         member silently binds to the contract's throwing default, and the only thing that ever
    ///         notices is a caller holding the session as the contract — which is precisely the caller
    ///         the accessor exists for. <c>document_session_events_compliance</c> is what pins it.
    ///     </para>
    ///     <para>
    ///         Two tiers, both forwarding to the same object: Fisher's <c>EventOperations</c> can read
    ///         and append, and its <c>IQuerySession</c> is a convention rather than a guarantee, so the
    ///         narrowing here is about what the <em>contract</em> promises rather than about what this
    ///         session can do.
    ///     </para>
    /// </remarks>
    IQueryEventStore IDocumentReadOperations.Events => Events;

    /// <inheritdoc cref="IDocumentReadOperations.Events" />
    IEventStoreOperations IDocumentSessionOperations.Events => Events;

    /// <summary>
    ///     jasperfx#842 — the store-agnostic route from a session to vector and hybrid search.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Explicit, and behind an accessor rather than on the session itself.</b> Fisher's own
    ///         search entry points are extension methods named <c>VectorSearchWithScoresAsync</c> and
    ///         <c>HybridSearchWithScoresAsync</c>; instance members of those names would win overload
    ///         resolution over the extensions at every existing call site, silently. Reaching the
    ///         contract through <c>session.Search</c> makes that collision impossible to have — see
    ///         <see cref="FisherDocumentSearchOperations" />.
    ///     </para>
    ///     <para>
    ///         The contract's default throws, so omitting this is the non-covariance trap the two
    ///         <c>Events</c> implementations above record, one member over: it compiles, and the only
    ///         caller that ever notices is one holding the session as the contract.
    ///     </para>
    ///     <para>
    ///         Built per call rather than cached. It holds nothing but this session and every call it
    ///         makes is an extension over that session, so an allocation per <c>Search</c> access is
    ///         cheaper than a field on every session ever opened.
    ///     </para>
    /// </remarks>
    JasperFx.Events.Vectors.IDocumentSearchOperations IDocumentReadOperations.Search
        => new FisherDocumentSearchOperations(this);

    /// <summary>
    ///     jasperfx#673 — the <see cref="StreamAction" />s this unit of work has queued and not yet
    ///     committed, for a consumer that did not do the appending.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Not free the way the sibling stores' forwards are, in two ways.</b> The contract
    ///         returns <see cref="IReadOnlyList{T}" /> and <see cref="EventOperations.PendingStreams" />
    ///         is a <see cref="IReadOnlyCollection{T}" /> over a dictionary's values, so this has to
    ///         copy; and the copy is wanted anyway, because that collection is a <em>live</em> view of
    ///         the tracking dictionary and a caller holding it across another <c>Append</c> would see it
    ///         change underneath them. The contract permits either and says a caller needing stability
    ///         should copy — doing it here means every caller gets the stable answer.
    ///     </para>
    ///     <para>
    ///         <b>Tenant scopes are included, because this is a question about the unit of work rather
    ///         than about one tenant.</b> <c>SaveChangesAsync</c> commits the scopes' streams in the
    ///         same transaction as its own, and <see cref="Services.ChangeSet" /> already reports them
    ///         together for exactly that reason — a pre-commit hook told "these are the events about to
    ///         be written" and then handed only the default tenant's would be wrong about the commit it
    ///         is bracketing. Each action carries its own <c>TenantId</c>, so nothing is ambiguous. A
    ///         scope holds no scopes of its own (they are flattened), so reading this from one reports
    ///         that tenant alone.
    ///     </para>
    ///     <para>
    ///         ⚠️ <b>Explicit, and the non-covariance trap is why that matters here more than
    ///         anywhere.</b> Fisher already has a member <em>named</em> <c>PendingStreams</c> — on
    ///         <see cref="EventOperations" />, returning a different collection type. Had that shape
    ///         ever been put on the session itself it would not satisfy this member and would bind to
    ///         the contract's throwing default with no compile error, which is the same trap
    ///         jasperfx#669's <c>Events</c> accessor sprang. <c>pending_stream_actions_compliance</c>
    ///         reads it through a contract-typed session, which is the only caller that would notice.
    ///     </para>
    /// </remarks>
    IReadOnlyList<StreamAction> IDocumentSessionOperations.PendingStreams
        => Events.PendingStreams.Concat(TenantScopes.SelectMany(x => x.Events.PendingStreams)).ToArray();

    internal void QueueOperation(Weasel.Storage.IStorageOperation operation)
    {
        lock (_operationsLock)
        {
            _operations.Add(operation);
        }
    }

    /// <summary>
    ///     Drop every queued operation the predicate matches — how <c>Eject</c> unqueues a write.
    /// </summary>
    private void RemoveOperations(Predicate<Weasel.Storage.IStorageOperation> match)
    {
        lock (_operationsLock)
        {
            _operations.RemoveAll(match);
        }
    }

    private void RemoveChangeTrackers(Predicate<IChangeTracker> match) => _changeTrackers?.RemoveAll(match);

    private List<TrackedBoundary>? _boundaries;

    /// <summary>
    ///     Record a DCB boundary's consistency marker for checking at commit.
    /// </summary>
    internal void TrackBoundary(TrackedBoundary boundary)
        => (_boundaries ??= []).Add(boundary);

    private void ClearBoundaries() => _boundaries?.Clear();

    private List<ITransactionParticipant>? _participants;

    /// <summary>
    ///     True when a <c>FisherProjectionBatch</c> owns this session's participants rather than the
    ///     session itself (fisher#305).
    /// </summary>
    /// <remarks>
    ///     <b>Disposing a session is not the end of its unit of work when a batch owns it, and that is
    ///     upstream's shape rather than Fisher's.</b> <c>ProjectionExecution.buildBatchWithNoSkippingAsync</c>
    ///     takes a session out of the batch with <c>await using</c> and disposes it as soon as the
    ///     projection has been applied — while the batch it came from lives on to commit, and is the
    ///     thing that will later call the participants' <c>BeforeCommitAsync</c>. So releasing
    ///     participants on session disposal would destroy the EF-backed projection's context between
    ///     the apply and the write, and the entities would silently never be saved. Verified: it makes
    ///     <c>an_event_projection_writes_to_ef_and_fisher_in_one_transaction</c> report 0 rows where it
    ///     expects 2, with no error anywhere.
    /// </remarks>
    internal bool ParticipantsOwnedByBatch { get; set; }

    /// <inheritdoc cref="IDocumentSession.AddTransactionParticipant" />
    public void AddTransactionParticipant(ITransactionParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);

        // On the parent, so a participant added through a tenant scope joins the one transaction that
        // exists — the same reasoning the scope's boundaries and metadata follow.
        if (_parent is not null)
        {
            _parent.AddTransactionParticipant(participant);
            return;
        }

        (_participants ??= []).Add(participant);
    }

    /// <summary>
    ///     Everything that has asked to write inside this unit of work's transaction.
    /// </summary>
    /// <remarks>
    ///     Exposed for <c>FisherProjectionBatch</c>, whose transaction is the one a projection's
    ///     participants have to join — the batch owns the connection and the transaction there, so it
    ///     rather than the session is what invokes them.
    /// </remarks>
    internal IReadOnlyList<ITransactionParticipant> Participants
        => _participants ?? (IReadOnlyList<ITransactionParticipant>)[];

    /// <summary>
    ///     Fail the commit if what a tracked boundary read has changed since: an event matching its query
    ///     appended, or its events removed, hidden, brought back or newly tagged (fisher#635).
    /// </summary>
    /// <remarks>
    ///     Runs on the session's own connection inside the write transaction. <c>BEGIN IMMEDIATE</c>
    ///     already holds the write lock by this point, so no competing writer can slip an event in
    ///     between this check and the commit — the same property that makes the append planner's
    ///     version read safe.
    /// </remarks>
    private async Task AssertBoundariesAreStillConsistentAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        // A tenant scope's boundaries are the parent's to enforce, for the same reason its operations
        // are the parent's to write: there is one transaction, and a guard checked in no transaction
        // guards nothing.
        foreach (var scope in TenantScopes)
        {
            await scope.AssertBoundariesAreStillConsistentAsync(connection, transaction, token)
                .ConfigureAwait(false);
        }

        if (_boundaries is not { Count: > 0 })
        {
            return;
        }

        foreach (var boundary in _boundaries)
        {
            if (await boundary.FindConflictAsync(connection, transaction, token).ConfigureAwait(false) is
                { } conflict)
            {
                // Where the boundary moved, not only that it did (fisher#706, jasperfx#1316). The values reach the
                // message too, because a dead letter keeps the type and the message and nothing else.
                throw new JasperFx.Events.DcbConcurrencyException(boundary.Query, boundary.LastSeenSequence,
                    conflict.Sequence, conflict.Tags, conflict.EventType);
            }
        }

        _boundaries.Clear();
    }

    /// <summary>
    ///     Open (or return) this session's connection. One connection per session for its whole
    ///     lifetime, so that reads inside a unit of work see the session's own uncommitted writes.
    /// </summary>
    internal ValueTask<SqliteConnection> ConnectionAsync(CancellationToken token = default)
        => _lifetime.ConnectionAsync(token);

    /// <summary>
    ///     This session's connection, with the event store's tables known to exist (fisher#333).
    /// </summary>
    /// <remarks>
    ///     Every event read a session runs goes through here rather than through
    ///     <see cref="ConnectionAsync" />, which is the event half of what fisher#74 did for document
    ///     reads: a fresh file answers "no events" instead of <c>no such table</c>.
    /// </remarks>
    internal async ValueTask<SqliteConnection> EventConnectionAsync(CancellationToken token = default)
    {
        await EnsureEventStorageAsync(token).ConfigureAwait(false);
        return await ConnectionAsync(token).ConfigureAwait(false);
    }

    private bool _eventStorageAsserted;

    /// <summary>
    ///     Create the event store's tables if they are not there yet, or — for an enlisted session —
    ///     check that they are.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An enlisted session asserts rather than creating, for the reason its document path does:
    ///         the migration runs on its own connection, and the caller's transaction is holding the
    ///         file's write lock — a session deadlocking against itself, presenting after the busy
    ///         timeout as <c>database is locked</c>. The check runs on the caller's connection, so
    ///         tables created inside the same transaction count.
    ///     </para>
    ///     <para>
    ///         The enlisted answer is remembered per session rather than on the database, because a
    ///         table the caller created in a transaction they may yet roll back is not a fact about the
    ///         file.
    ///     </para>
    /// </remarks>
    internal async Task EnsureEventStorageAsync(CancellationToken token)
    {
        if (EnlistedTransaction is null)
        {
            await FisherDatabase.EnsureEventStorageAsync(token).ConfigureAwait(false);
            return;
        }

        if (_eventStorageAsserted)
        {
            return;
        }

        var table = Options.EventGraph.BuildStreamsTable().Identifier.Name;

        await using var command = new SqliteCommand(
            "select 1 from sqlite_master where type = 'table' and name = $name");
        command.Parameters.AddWithValue("$name", table);

        await ConfigureCommandAsync(command, token).ConfigureAwait(false);

        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException(Storage.FisherDatabase.MissingEventStorageMessage(table,
                "This session is enlisted in a transaction the caller owns, so Fisher cannot create it "
                + "on demand: that migration would run on a second connection and block against the "
                + "write lock the caller's transaction holds."));
        }

        _eventStorageAsserted = true;
    }

    /// <summary>
    ///     Point a command at this session's connection, transaction and timeout.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Every command a session runs goes through here — the batch executor, the LINQ provider,
    ///         the raw SQL reads and the storage's own loads. That matters for enlistment: joining the
    ///         caller's transaction is one line, in one place rather than at four sites that would each
    ///         have to remember.
    ///     </para>
    ///     <para>
    ///         <b>The transaction assignment is not tidiness — without it an enlisted session does not
    ///         work at all.</b> Microsoft.Data.Sqlite refuses to execute a command whose
    ///         <c>Transaction</c> is unset while its connection has a pending local transaction:
    ///         "Execute requires the command to have a transaction object". A command from
    ///         <c>connection.CreateCommand()</c> inherits the connection's transaction and so never
    ///         meets this; Weasel's command builder compiles a detached command, which is what every
    ///         Fisher statement is. Verified by removing the line — six of this feature's tests fail
    ///         with that exact message.
    ///     </para>
    /// </remarks>
    internal async ValueTask ConfigureCommandAsync(DbCommand command, CancellationToken token)
    {
        command.Connection = await ConnectionAsync(token).ConfigureAwait(false);
        command.Transaction = ActiveTransaction;
        command.CommandTimeout = CommandTimeout;
    }

    /// <summary>
    ///     Flush every queued operation inside one transaction.
    /// </summary>
    public async Task SaveChangesAsync(CancellationToken token = default)
    {
        if (_parent is not null)
        {
            throw new InvalidOperationException(
                "A tenant scope has no unit of work of its own and cannot commit — everything it "
                + "queues belongs to the session that created it, which is the point of ForTenant. Call "
                + "SaveChangesAsync on that session (ITenantOperations.Parent).");
        }

        // Before the emptiness check, because a dirty-tracking session's whole point is that a unit of
        // work with nothing queued may still have work to do.
        ProcessChangeTrackers();

        foreach (var scope in TenantScopes)
        {
            scope.ProcessChangeTrackers();
        }

        if (PendingOperationCount == 0 && Events.PendingStreams.Count == 0
            && TenantScopes.All(x => x.Events.PendingStreams.Count == 0)
            && _participants is not { Count: > 0 }
            && _hooks is not { HasPendingParticipants: true })
        {
            // Nothing to do, and therefore no listeners either — Marten's rule, and without it every
            // no-op save would run every registered listener.
            //
            // A queued ITransactionParticipant is NOT nothing, though, and the participant clause above
            // is why. A participant's whole purpose is to write rows Fisher does not know about, so
            // "Fisher has no documents and no events" says nothing about whether there is work to do.
            // Wolverine hits this directly: a handler that only schedules or cascades a message writes
            // no document and appends no event, and enlists a participant to write its envelope row
            // inside this transaction. Returning early there dropped the envelope silently - the send
            // looked successful and the message never existed. Polecat fixed the same defect in
            // polecat#161. wolverine#3907. A shared IDbTransactionParticipant (fisher#581) is the same
            // case reached through the store-agnostic contract, which says in as many words that this
            // check has to read DocumentSessionHooks.HasPendingParticipants.
            //
            // fisher#689: an exclusive fetch that ended up writing nothing still gives the lock back.
            await CommitHeldTransactionAsync(token).ConfigureAwait(false);
            return;
        }

        // fisher#685: a stream whose expected version moved after ProjectLatestForCommit is refused before
        // anything runs, listeners included, so a refused commit writes nothing.
        Events.AssertVersionsPinnedForCommitAreUnchanged();
        foreach (var scope in TenantScopes)
        {
            scope.Events.AssertVersionsPinnedForCommitAreUnchanged();
        }

        using var activity = FisherTracing.StartOperation(FisherTracing.SaveChanges, Options);

        foreach (var listener in Listeners)
        {
            await listener.BeforeSaveChangesAsync(this, token).ConfigureAwait(false);
        }

        // fisher#581. The shared save listeners, once per save and not once per attempt: outside the
        // transaction and the resilience pipeline, before anything is taken from the session, so a document
        // or participant an outbox enlists here joins this commit.
        if (_hooks is { } beforeHooks)
        {
            await beforeHooks.BeforeSaveAsync(this, token).ConfigureAwait(false);
        }

        // After the hook, not before, so that a listener can start or extend a stream and have those
        // events commit in this unit of work. Marten collects them earlier and cannot.
        //
        // A tenant scope's streams are gathered here rather than being queued as operations, because
        // planning an append is what turns a StreamAction into operations and that happens inside the
        // write transaction. Each action already carries its own tenant, and AppendPlanner already
        // writes stream.TenantId rather than the session's — so a cross-tenant append needs nothing
        // from the planner beyond being handed the action.
        var streams = Events.PendingStreams
            .Concat(TenantScopes.SelectMany(x => x.Events.PendingStreams)).ToArray();

        // Inline projections run before the batch is taken, because applying one queues further
        // operations — the snapshot writes — that have to commit alongside the events that caused
        // them. Assigning event versions first is what lets a projection see them.
        var participantsBeforeProjections = _participants?.Count ?? 0;

        // Before the projections, because assigning versions ahead of them is the first read of
        // fi_streams; and before the transaction, because creating the tables is its own migration on
        // its own connection (fisher#333).
        if (streams.Length > 0)
        {
            await EnsureEventStorageAsync(token).ConfigureAwait(false);
            await ApplyInlineProjectionsAsync(streams, token).ConfigureAwait(false);
        }

        var queued = TakePendingOperations();

        // An archive, a tag assignment or an event rewrite can be the whole unit of work, with no
        // append to have ensured the tables above.
        if (queued.Any(x => x is Events.Storage.IEventStorageOperation))
        {
            await EnsureEventStorageAsync(token).ConfigureAwait(false);
        }
        Events.ClearPendingStreams();

        foreach (var scope in TenantScopes)
        {
            scope.Events.ClearPendingStreams();
        }

        // A document type can be stored without ever having been registered, and a snapshot type is
        // registered by projection configuration — so the first write of either may be the first time
        // its table is needed. Done before the transaction opens, because creating it is its own
        // migration on its own connection.
        await EnsureDocumentTablesAsync(queued, token).ConfigureAwait(false);

        // Counted after everything that can add to the unit of work has run, so the numbers describe
        // what was written rather than what had been asked for when the span opened.
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("fisher.operations", queued.Count);
            activity.SetTag("fisher.streams", streams.Length);
            activity.SetTag("fisher.events", streams.Sum(x => x.Events.Count));
            activity.SetTag("fisher.enlisted", EnlistedTransaction is not null);
            activity.SetTag("fisher.tenant", TenantId);
        }

        var connection = await ConnectionAsync(token).ConfigureAwait(false);

        try
        {
            await WriteUnitOfWorkAsync(connection, queued, streams, token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The span has to say it failed, or a trace shows a commit that never happened as a
            // successful one — and the retry events recorded underneath it would then read as noise
            // rather than as the story of what went wrong.
            activity.RecordFailure(e);

            // The commit-level failure, beside the statement-level one ExecuteBatchAsync already
            // logged. Both are wanted: the statement says what SQLite refused, this says that the
            // whole unit of work is gone — which is the part a caller reading the log needs, since a
            // failed operation and a rolled-back transaction are not the same news. The message is a
            // constant, so nothing is built ahead of the guard.
            if (IsLogging)
            {
                Logger.LogFailure(e, "Fisher could not commit the unit of work");
            }

            // fisher#306. Lock contention on an append leaves the Critter Stack's vocabulary here,
            // rather than a raw SqliteException saying "database is locked" — which is true, and says
            // nothing about which write lost. Marten and Polecat both surface this as a
            // StreamLockedException, so a store-agnostic catch and a Wolverine
            // OnException<StreamLockedException>().RetryWithCooldown(...) policy now behave the same
            // on all three.
            //
            // A translation at the boundary, NOT a change in policy: the retries above have already
            // happened and have already been recorded on the span and on fisher.write_lock.retries.
            // Gated on there being an append, because a StreamLockedException naming no stream would
            // be a worse answer than the driver's — a documents-only unit of work keeps the raw one.
            if (streams.Length > 0 && e is SqliteException sqlite
                                   && Storage.FisherResilienceDefaults.IsTransient(sqlite))
            {
                throw new JasperFx.Events.StreamLockedException(IdentitiesOf(streams), sqlite);
            }

            throw;
        }

        // marten#6004: where this unit of work's events are, before any post-commit hook or listener, so an
        // AfterCommitAsync listener can carry the position on
        recordAppendedPosition(streams);

        // fisher#581. Built ahead of the post-commit hooks when the shared hooks will need it, because
        // DocumentSessionHooks.AfterCommitAsync runs in the place the message batch's hook always ran.
        Services.ChangeSet? sharedCommit = _hooks is not null && EnlistedTransaction is null
            ? new Services.ChangeSet(queued, streams)
            : null;

        if (EnlistedTransaction is null)
        {
            await RunPostCommitHooksAsync(streams, sharedCommit, token).ConfigureAwait(false);
        }

        // Not reused across units of work: a batch's hooks have fired, and a second SaveChangesAsync
        // publishing through it would flush the same messages again.
        _messageBatch = null;

        // fisher#97. The aggregates this unit of work fetched for writing go back to the second-level
        // cache here, after the write and outside the resilience pipeline — a retried SQLITE_BUSY
        // re-executes the whole write delegate, and this is not work to repeat per attempt. It runs for
        // an enlisted session too, unlike the post-commit hooks below: what is stored is the baseline
        // as of the version read *before* this unit of work appended anything, so it describes state
        // that is committed whether or not the caller's transaction ever is.
        Events.FlushAggregateCacheWriteBacks();

        foreach (var scope in TenantScopes)
        {
            scope.Events.FlushAggregateCacheWriteBacks();
        }

        ResetChangeTracking(queued);

        foreach (var scope in TenantScopes)
        {
            scope.ResetChangeTracking(queued);
        }

        // Outside the resilience pipeline, and skipped entirely for an enlisted session. The first is
        // fisher#4's property — a retried SQLITE_BUSY re-executes the whole delegate, so a listener
        // invoked inside it fires twice for a transaction that already committed. The second is
        // SessionOptions.ForTransaction's: "everyone can see this now" is a claim only the caller's
        // commit can make, and Fisher is not told when that happens.
        var notifyListeners = Listeners.Count > 0 && EnlistedTransaction is null;

        // fisher#621. Counted where the listeners are notified and on the same terms, which is what the
        // change-set counter it replaced saw; free when nothing listens to the instrument.
        if (EnlistedTransaction is null)
        {
            Options.OpenTelemetry.RecordEventsAppended(streams);
        }

        // fisher#207. The change set is what both consumers want, and it is built at most once for
        // the two of them — which is the whole reason this is a local rather than two `new`s.
        //
        // ⚠️ Neither clause may be reordered so that the construction happens first. That is
        // fisher#165's shape exactly: a facility that costs nothing when off, given an argument built
        // before the gate that would have rejected it. A store with no logger and no listeners — every
        // test in this repository, and every embedded use that never registers one — must leave this
        // null, and `a_disabled_logger_is_never_asked_for_a_change_set` is what says so.
        var logging = IsLogging;

        // Typed as Fisher's IChangeSet rather than left to var, and that is not style. From
        // fisher#104 IDocumentSessionListener also carries jasperfx#679's
        // AfterCommitAsync(IDocumentSessionOperations, IDocumentChangeSet, CancellationToken),
        // and ChangeSet implements both change-set interfaces while this session implements both
        // session interfaces — so a `var` local leaves the call below with two applicable
        // overloads, resolved today only by IDocumentSession being the more derived first
        // argument. Naming the type makes the shared overload inapplicable instead of
        // second-best, so the listener Fisher invokes cannot quietly change if either hierarchy
        // moves.
        Services.IChangeSet? commit = logging || notifyListeners
            ? sharedCommit ?? new Services.ChangeSet(queued, streams)
            : null;

        // Before the listeners, so the duration reported is the unit of work's rather than the unit of
        // work plus whatever an application's post-commit hooks went on to do. And unlike them it runs
        // for an enlisted session: a listener is a side effect that must wait for visibility only the
        // caller's commit can grant, where a log line records that the statements ran — which they did.
        if (logging)
        {
            Logger.RecordSavedChanges(this, commit!);
        }

        if (notifyListeners)
        {
            foreach (var listener in Listeners)
            {
                await listener.AfterCommitAsync(this, commit!, token).ConfigureAwait(false);
            }
        }

        // Last, so a listener's AfterCommitAsync can still reach whatever a projection enlisted —
        // an EF-backed projection's DbContext is the case, and its entities are only accepted in the
        // participant's own AfterCommitAsync, which NotifyParticipantsOfCommitAsync has just run.
        await ReleaseProjectionParticipantsAsync(participantsBeforeProjections, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     The write itself: the caller's transaction, or one of Fisher's inside the resilience
    ///     pipeline.
    /// </summary>
    private async Task WriteUnitOfWorkAsync(SqliteConnection connection,
        IReadOnlyList<Weasel.Storage.IStorageOperation> queued, StreamAction[] streams,
        CancellationToken token)
    {
        if (EnlistedTransaction is { } enlisted)
        {
            // Everything the unit of work holds, written into the caller's transaction — and then
            // nothing. No commit, because it is not ours; no resilience pipeline, because a retried
            // SQLITE_BUSY would re-execute a batch whose first attempt is still sitting in that
            // transaction rather than having rolled back with it; and no post-commit step, because
            // "everyone can see this now" is a claim only the caller's commit can make. See
            // SessionOptions.ForTransaction.
            await WriteAsync(connection, enlisted, queued, streams, token).ConfigureAwait(false);
        }
        else if (_heldTransaction is { } held)
        {
            // fisher#689. An exclusive fetch already holds the write lock in this transaction, and what it
            // read is only safe to act on inside it, so the unit of work joins it rather than opening its own.
            // No resilience pipeline: nothing can contend for a lock this session holds, and a retry would
            // have nothing to retry with once the transaction rolled back. The lock is given back either way.
            try
            {
                await WriteAsync(connection, held, queued, streams, token).ConfigureAwait(false);
            }
            catch
            {
                RollBackHeldTransaction();
                throw;
            }

            await CommitHeldTransactionAsync(token).ConfigureAwait(false);
        }
        else
        {
            await Options.ResiliencePipeline.ExecuteAsync(async ct =>
            {
                // BEGIN IMMEDIATE, not the default deferred transaction. The append planner reads each
                // stream's current version and then writes version+1; under a deferred transaction
                // SQLite would not take the write lock until that write, leaving a window where two
                // sessions both read version N. IMMEDIATE takes the lock up front, which is Fisher's
                // stand-in for Marten's advisory lock and Polecat's UPDLOCK/HOLDLOCK read.
                //
                // fisher#208. Taking the lock up front is also what makes this the one place worth
                // measuring: every millisecond a contended writer spends waiting is spent HERE, inside
                // this await, in SQLite's busy handler (fisher#586) — not in a Polly retry, which
                // is why a retry counter alone reads zero through real contention. Zero when nothing
                // asked for the histogram, so an unwatched store does not even read the clock.
                var waitedFrom = Options.OpenTelemetry.StartWriteLockWait();

                await using var transaction = await BeginWriteTransactionAsync(connection, ct)
                    .ConfigureAwait(false);

                Options.OpenTelemetry.RecordWriteLockWait(
                    waitedFrom, Services.OpenTelemetryOptions.SessionHolder);

                await WriteAsync(connection, transaction, queued, streams, ct).ConfigureAwait(false);

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     fisher#454. The work that follows a commit Fisher made: the outbox's <c>AfterCommitAsync</c>,
    ///     the append observer and the participants' <c>AfterCommitAsync</c>. None of it runs for an
    ///     enlisted session, where the caller owns the commit.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Outside the resilience pipeline, so it runs once for a transaction that committed rather
    ///         than once per attempt. The outbox's hook used to run inside it: an outbox writing to this
    ///         same file meets the write lock there, and a <c>SQLITE_BUSY</c> from it re-executed the
    ///         whole delegate, so a unit of work that had already committed was written a second time.
    ///     </para>
    ///     <para>
    ///         And outside <c>SaveChangesAsync</c>'s commit-failure handling: a failure here is a hook
    ///         failing after the commit, not a commit that did not happen, so it is neither logged as
    ///         one nor translated into a <see cref="JasperFx.Events.StreamLockedException" />.
    ///     </para>
    /// </remarks>
    private async Task RunPostCommitHooksAsync(StreamAction[] streams, Services.ChangeSet? sharedCommit,
        CancellationToken token)
    {
        // fisher#581. With shared hooks, JasperFx's DocumentSessionHooks releases the shared participants and
        // then runs the message batch and every shared save listener, in the place the batch alone used to
        // run: each one runs whatever an earlier one threw, and none sees the caller's token. Without them
        // the batch's hook runs exactly as it did.
        if (_hooks is { } hooks)
        {
            await hooks.AfterCommitAsync(this, sharedCommit!, _messageBatch).ConfigureAwait(false);
        }
        else if (_messageBatch is not null)
        {
            await _messageBatch.AfterCommitAsync(token).ConfigureAwait(false);
        }

        NotifyAppendObserver(streams);

        // See ITransactionParticipant.AfterCommitAsync.
        await NotifyParticipantsOfCommitAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Release the participants that <see cref="ApplyInlineProjectionsAsync" /> enlisted for this
    ///     unit of work, leaving anything the caller enlisted alone (fisher#319).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>An inline EF-backed projection builds a fresh <c>DbContext</c> on every
    ///         <c>SaveChangesAsync</c></b>, because <c>EfCoreEventProjection.ApplyAsync</c> runs once per
    ///         unit of work and cannot dispose what it creates — the context has to outlive the apply
    ///         and survive a retried <c>SQLITE_BUSY</c>. fisher#305 gave that a disposal point at the
    ///         end of the session; what it left is that a session committing N times holds N contexts
    ///         until then, each of which is also invoked on every subsequent commit to save nothing.
    ///     </para>
    ///     <para>
    ///         <b>Scoped to the projections' own window rather than clearing the list, and that is the
    ///         whole design.</b> <c>IDocumentSession.AddTransactionParticipant</c> says "this unit of
    ///         work's transaction", which argues for per-commit — but the implementation has always
    ///         kept a caller's participant across commits, and a participant silently missing from the
    ///         second commit is a worse failure than the one being fixed. Recording the count before
    ///         the projections run and releasing only what they added leaves a hand-enlisted
    ///         participant exactly as it was, so this is not a contract change at all.
    ///     </para>
    ///     <para>
    ///         <b>Positional rather than by identity</b>, because participants are only ever appended
    ///         and nothing removes one mid-commit — so the entries at and after the mark are precisely
    ///         the ones the projections added. A guard against the list having been replaced underneath
    ///         (which it is not, but disposal nulls it) keeps this from ever indexing past the end.
    ///     </para>
    ///     <para>
    ///         <b>Runs after <see cref="NotifyParticipantsOfCommitAsync" />, and outside the resilience
    ///         pipeline</b>, so a participant is told its write is durable before it is released and a
    ///         retried <c>SQLITE_BUSY</c> cannot release one the next attempt still needs — fisher#12's
    ///         rule, which is also why the mark is taken before the pipeline rather than inside it.
    ///     </para>
    ///     <para>
    ///         Not reached for an enlisted session, which returns above: there is no commit for Fisher
    ///         to have finished, and the caller's transaction may still use what was enlisted.
    ///     </para>
    /// </remarks>
    private async Task ReleaseProjectionParticipantsAsync(int mark, CancellationToken token)
    {
        if (_participants is not { } participants || participants.Count <= mark)
        {
            return;
        }

        var added = participants.GetRange(mark, participants.Count - mark);
        participants.RemoveRange(mark, participants.Count - mark);

        foreach (var participant in added)
        {
            switch (participant)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;

                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    /// <summary>
    ///     <c>BEGIN IMMEDIATE</c>, recovering once from a connection that arrived carrying a native
    ///     transaction nobody is tracking (fisher#311).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Defence in depth, not the fix.</b> The fix is
    ///         <see cref="Sessions.OwnedConnectionLifetime" /> clearing the connection before it goes
    ///         back to the pool, which is where the state comes from. This covers the other way in:
    ///         attempt N of the resilience pipeline opens a transaction, fails, and its rollback on the
    ///         way out hits the write lock — leaving <see cref="SqliteTransaction" /> marked complete
    ///         while SQLite's transaction is still open, so attempt N+1's <c>BEGIN</c> fails. That is
    ///         where fisher#311's stack pointed, inside this delegate.
    ///     </para>
    ///     <para>
    ///         <b>Once, and only for this exact refusal.</b> A second failure is a real one and is
    ///         raised: retrying a <c>BEGIN</c> in a loop would turn a genuinely stuck connection into a
    ///         hang, and every other <c>SQLITE_ERROR</c> here means something this cannot fix.
    ///         <c>SQLITE_BUSY</c> is not in scope at all — that one is transient, and
    ///         <c>StoreOptions.ResiliencePipeline</c> around this delegate is what answers it.
    ///     </para>
    /// </remarks>
    private async Task<SqliteTransaction> BeginWriteTransactionAsync(SqliteConnection connection,
        CancellationToken token)
    {
        try
        {
            return (SqliteTransaction)await connection
                .BeginTransactionAsync(SessionOptions.IsolationLevel, token).ConfigureAwait(false);
        }
        catch (SqliteException e) when (e.Message.Contains(
                                            Sessions.StrayTransaction.WithinATransaction,
                                            StringComparison.OrdinalIgnoreCase))
        {
            await Sessions.StrayTransaction.ClearAsync(connection, token).ConfigureAwait(false);

            return (SqliteTransaction)await connection
                .BeginTransactionAsync(SessionOptions.IsolationLevel, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     The streams a failed unit of work was appending to, as the identity each one is addressed
    ///     by.
    /// </summary>
    /// <remarks>
    ///     A <see cref="StreamAction" /> carries both halves and fills only the one its store's
    ///     identity style uses, so reading <c>Id</c> unconditionally would report
    ///     <c>Guid.Empty</c> for every stream on a string-identified store — which is exactly the
    ///     shape of message this exception exists to replace.
    /// </remarks>
    private static object[] IdentitiesOf(StreamAction[] streams)
        => streams.Select(x => x.Id == Guid.Empty ? (object)(x.Key ?? string.Empty) : x.Id).ToArray();

    /// <summary>
    ///     Tell every participant the write is durable, so one holding its work replayable across
    ///     retries can stop.
    /// </summary>
    private async Task NotifyParticipantsOfCommitAsync(CancellationToken token)
    {
        if (_participants is not { Count: > 0 })
        {
            return;
        }

        foreach (var participant in _participants)
        {
            await participant.AfterCommitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Ask every change tracker whether its document has changed since it was read, and queue the
    ///     write for each one that has.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Comparison is by JSON — <c>ToCleanJson</c> now against <c>ToCleanJson</c> at load — and
    ///         not by <c>Equals</c>. The question a commit is asking is whether the stored row would
    ///         change, so a type whose equality disagrees with its serialization (a record with a
    ///         non-serialized member, say, or a class with reference equality) would answer a different
    ///         question convincingly.
    ///     </para>
    ///     <para>
    ///         Runs <em>before</em> the operations are taken, so a detected change commits in the same
    ///         transaction as everything else the unit of work holds rather than in a second one.
    ///     </para>
    ///     <para>
    ///         <b>A detected change for a document that already has a pending write is dropped</b>
    ///         (fisher#785). <c>Store()</c> on a document the session loaded and then changed queues an
    ///         upsert, and the tracker finds the same change here; queueing both wrote the document twice and
    ///         moved an <c>IRevisioned</c> revision by two. The pending operation is the one kept, because it
    ///         carries what the caller asked for (an explicit revision, an <c>Insert</c> or <c>Update</c>),
    ///         and it serializes the document when the batch runs, so it already writes the change. Marten's
    ///         unit of work comes to the same result: its <c>UnitOfWork.Add</c> replaces a pending operation
    ///         for the same document, and its dirty-checking session skips the detected one when the pending
    ///         one carries an explicit revision (marten#5788).
    ///     </para>
    /// </remarks>
    private void ProcessChangeTrackers()
    {
        if (_changeTrackers is not { Count: > 0 })
        {
            return;
        }

        HashSet<object>? pending = null;

        // Indexed rather than foreach: DetectChanges resolves storage, which can register a mapping,
        // and the list is the same one the selectors append to.
        for (var i = 0; i < _changeTrackers.Count; i++)
        {
            if (!_changeTrackers[i].DetectChanges(this, out var operation))
            {
                continue;
            }

            pending ??= DocumentsWithAPendingWrite();
            if (operation is Weasel.Storage.IDocumentStorageOperation detected
                && detected.Document is { } document
                && pending.Contains(document))
            {
                continue;
            }

            QueueOperation(operation);
        }
    }

    /// <summary>
    ///     Every document, by reference, that a queued storage operation already writes.
    /// </summary>
    private HashSet<object> DocumentsWithAPendingWrite()
    {
        var documents = new HashSet<object>(ReferenceEqualityComparer.Instance);

        lock (_operationsLock)
        {
            foreach (var operation in _operations)
            {
                if (operation is Weasel.Storage.IDocumentStorageOperation { Document: { } document })
                {
                    documents.Add(document);
                }
            }
        }

        return documents;
    }

    /// <summary>
    ///     Re-baseline the change trackers against what was just written, and start tracking every
    ///     document this unit of work stored but had not loaded.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Without the reset, the next <c>SaveChangesAsync</c> would compare against the document as
    ///         it was <em>read</em> and write it again unchanged. Without the second half, a document
    ///         created by <c>Store</c> rather than loaded would never be dirty-tracked at all, so the
    ///         mode would apply only to documents that happened to pre-exist the session.
    ///     </para>
    ///     <para>
    ///         <b>Outside the resilience pipeline, and outside the enlisted branch's write.</b> A
    ///         retried <c>SQLITE_BUSY</c> re-executes the whole delegate; re-baselining inside it would
    ///         leave the retry comparing against a snapshot it had already taken, so a document mutated
    ///         between the two attempts would silently not be written. The same property fisher#12
    ///         established for the batch's own input.
    ///     </para>
    /// </remarks>
    private void ResetChangeTracking(IReadOnlyList<Weasel.Storage.IStorageOperation> written)
    {
        if (SessionOptions.Tracking != DocumentTracking.DirtyTracking)
        {
            return;
        }

        foreach (var tracker in ChangeTrackers)
        {
            tracker.Reset(this);
        }

        var tracked = new HashSet<object>(ChangeTrackers.Select(x => x.Document),
            ReferenceEqualityComparer.Instance);

        foreach (var operation in written)
        {
            if (operation is Weasel.Storage.IDocumentStorageOperation document
                && tracked.Add(document.Document))
            {
                ChangeTrackers.Add(document.ToTracker(this));
            }
        }
    }

    /// <summary>
    ///     Everything a unit of work does inside its transaction, up to but not including the commit.
    /// </summary>
    private async Task WriteAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<Weasel.Storage.IStorageOperation> queued, StreamAction[] streams, CancellationToken token)
    {
        // fisher#798: each save, and each retry of one, takes its own timestamp
        _saveTimestamp = null;

        // fisher#792 (marten#6393): a stream's tombstone is queued when TombstoneStream is called, but the save's
        // appends are only planned here, so in queue order an append to the tombstoned stream ran after the delete
        // and put its events, and (through the tag writer below) its DCB tag rows, back. The deletes run last, after
        // the tag rows, the order Marten and Polecat use.
        var operations = new List<Weasel.Storage.IStorageOperation>(queued.Count);
        List<Weasel.Storage.IStorageOperation>? tombstones = null;
        foreach (var operation in queued)
        {
            if (operation is Events.Storage.TombstoneStreamOperation)
            {
                (tombstones ??= []).Add(operation);
            }
            else
            {
                operations.Add(operation);
            }
        }

        // fisher#797: a referenced document is written before what references it and deleted after it, so a foreign
        // key between two document tables is never violated inside one save. See DocumentWriteForeignKeyOrder for
        // what it will not move.
        if (operations.Count > 1 && Options.Schema.HasAnyForeignKeys)
        {
            operations = [.. DocumentWriteForeignKeyOrder.Arrange(operations, Options.Schema.ExistingMappingFor)];
        }

        if (streams.Length > 0)
        {
            var planned = await new AppendPlanner(this)
                .PlanAsync(streams, connection, transaction, token).ConfigureAwait(false);

            operations.AddRange(planned);
        }

        // Before anything is written: a boundary's guarantee is that no matching event has landed
        // since it was read, and checking after the write would be checking against our own
        // appends. Inside the transaction because BEGIN IMMEDIATE already holds the write lock,
        // which is what makes the check meaningful rather than advisory.
        await AssertBoundariesAreStillConsistentAsync(connection, transaction, token).ConfigureAwait(false);

        await ExecuteBatchAsync(connection, transaction, operations, token).ConfigureAwait(false);

        // After the batch, because a tag row is keyed by the seq_id the append's trailing
        // read-back has only just supplied; inside the transaction, because an event that is
        // visible but not yet tagged is indistinguishable to a tag query from one that was never
        // tagged at all.
        if (streams.Length > 0)
        {
            await new Events.Storage.EventTagWriter(EventGraph)
                .WriteAsync(streams, connection, transaction, token).ConfigureAwait(false);
        }

        if (tombstones is not null)
        {
            await ExecuteBatchAsync(connection, transaction, tombstones, token).ConfigureAwait(false);
        }

        // Anything else that wants to write with us, on our connection and in our transaction. Nothing
        // here is visible to anyone else until the commit (fisher#4), and throwing rolls Fisher's work
        // back with the participant's.
        if (_participants is { Count: > 0 })
        {
            foreach (var participant in _participants)
            {
                await participant.BeforeCommitAsync(connection, transaction, token).ConfigureAwait(false);
            }
        }

        // Last thing inside the transaction: an outbox that wants its messages to be atomic with the
        // write persists them here. Null unless something actually published.
        //
        // fisher#581. The message batch is LAST, after every participant, which is the promise
        // IMessageBatch.BeforeCommitAsync makes and the order FisherProjectionBatch already had. It used to
        // run ahead of the participants on this path. With shared hooks, DocumentSessionHooks runs the shared
        // participants and then the batch; once per attempt, so a retried SQLITE_BUSY replays them on its
        // fresh transaction.
        if (_hooks is { } hooks)
        {
            await hooks.BeforeCommitAsync(connection, transaction, _messageBatch, token).ConfigureAwait(false);
        }
        else if (_messageBatch is not null)
        {
            await _messageBatch.BeforeCommitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Create the table for every document type written in this unit of work that does not have
    ///     one yet.
    /// </summary>
    /// <remarks>
    ///     Only types the schema has already mapped are considered. Every document operation's type
    ///     was mapped when its storage was resolved, so asking the schema is how a document write is
    ///     told apart from an event one — and asking rather than mapping is why this cannot create a
    ///     mapping as a side effect of the question.
    /// </remarks>
    private async Task EnsureDocumentTablesAsync(IReadOnlyList<Weasel.Storage.IStorageOperation> operations,
        CancellationToken token)
    {
        if (operations.Count == 0)
        {
            return;
        }

        foreach (var documentType in operations.Select(x => x.DocumentType).Distinct())
        {
            if (documentType is null || !Options.Schema.HasMappingFor(documentType))
            {
                continue;
            }

            // fisher#257's second checkpoint. A document type registered at configuration time was
            // already checked in DocumentStore's constructor; one mapped lazily could not have been,
            // and this is where it first becomes real. A store that is not sharded reads an empty list
            // and returns.
            Storage.SharedFileTenancyGuard.AssertDocumentTypeCanBeToldApart(
                Options.SharedTenantFiles, Options.Schema.MappingFor(documentType));

            if (ActiveTransaction is not null)
            {
                await AssertDocumentTableExistsAsync(documentType, token).ConfigureAwait(false);
            }
            else
            {
                await FisherDatabase.EnsureDocumentTableAsync(documentType, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Create a document type's table before reading it, exactly as the commit loop does before
    ///     writing it (fisher#74).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>EnsureDocumentTableAsync</c> used to be reached from the write path only, so a
    ///         <c>Query&lt;T&gt;()</c> or <c>LoadAsync&lt;T&gt;</c> against a type nothing had written
    ///         yet failed with a raw <c>no such table</c> where Marten and Polecat provision it and
    ///         return an empty result. That is not an unusual shape — it is what every cold start does,
    ///         and it is asymmetric in the worst direction: it works on a warm database and fails on a
    ///         fresh one, so it passes in development and fails on first deploy.
    ///     </para>
    ///     <para>
    ///         <b>A type stored by a registered projection provider is skipped</b>, because its rows are
    ///         not in a Fisher document table at all — the same guard <c>FetchProjectionStorageAsync</c>
    ///         applies, and for the same reason: provisioning one here would create a table nothing ever
    ///         writes to.
    ///     </para>
    ///     <para>
    ///         <b>An enlisted session asserts instead of creating</b>, which is what the write path
    ///         already does and for the identical reason — the migration runs on its own connection and
    ///         would block against the write lock the caller's transaction is holding. Naming the type
    ///         beats deadlocking, and beats the raw SQLite error this replaced.
    ///     </para>
    ///     <para>
    ///         <b>A read provisions under <c>AutoCreate.None</c> because a write already does.</b> Both
    ///         reach <c>EnsureDocumentTableAsync</c>, and Weasel's explicit
    ///         <c>ApplyAllConfiguredChangesToDatabaseAsync</c> upgrades <c>None</c> to
    ///         <c>CreateOrUpdate</c> — it is the call that means "apply it". Making a read decline where
    ///         a write does not would be a stricter rule on the weaker operation, and would leave the
    ///         cold-start shape this exists to fix broken for exactly the deployments most likely to
    ///         meet it. Whether the on-demand path should honour <c>AutoCreate.None</c> at all is a
    ///         question about both halves at once — <c>HiloSequence</c> checks it and declines, so the
    ///         store is not consistent with itself — and is fisher#81.
    ///     </para>
    /// </remarks>
    internal async Task EnsureDocumentTableForReadAsync(Type documentType, CancellationToken token)
    {
        if (Options.Projections.StorageProviders.HasProviderFor(documentType))
        {
            return;
        }

        // fisher#257, the read half — the same rule the commit loop applies, and a read reaches a
        // lazily-mapped type just as a write does (fisher#74).
        Storage.SharedFileTenancyGuard.AssertDocumentTypeCanBeToldApart(
            Options.SharedTenantFiles, Options.Schema.MappingFor(documentType));

        if (ActiveTransaction is not null)
        {
            await AssertDocumentTableExistsAsync(documentType, token).ConfigureAwait(false);
            return;
        }

        await FisherDatabase.EnsureDocumentTableAsync(documentType, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     For an enlisted session, check that a document type's table is already there rather than
    ///     creating it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Creating it runs a migration on its own connection, and the caller's transaction is
    ///         holding the write lock — so the ordinary path would block for the connection's busy
    ///         timeout and then fail with <c>SQLITE_BUSY</c>, which is a session deadlocking against
    ///         itself dressed up as contention. Naming the type and the fix beats waiting thirty
    ///         seconds to be told "database is locked".
    ///     </para>
    ///     <para>
    ///         The check runs on the caller's own connection, so a table they created inside the same
    ///         transaction counts as existing — which is what makes "create your tables and Fisher's in
    ///         one transaction" work at all.
    ///     </para>
    /// </remarks>
    private async Task AssertDocumentTableExistsAsync(Type documentType, CancellationToken token)
    {
        var table = Options.Schema.MappingFor(documentType).TableName;

        await using var command = new SqliteCommand(
            "select 1 from sqlite_master where type = 'table' and name = $name");
        command.Parameters.AddWithValue("$name", table.Name);

        await ConfigureCommandAsync(command, token).ConfigureAwait(false);

        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null)
        {
            return;
        }

        if (EnlistedTransaction is null)
        {
            throw new InvalidOperationException(
                $"There is no table '{table.Name}' for document type {documentType.FullName}, and this session "
                + "is holding the database's write lock for an exclusive fetch (FetchForExclusiveWriting, "
                + "AppendExclusive or WriteExclusivelyToAggregate), so it cannot create one: the migration runs "
                + "on its own connection, which would wait on that lock. Apply the schema first with "
                + "ApplyAllConfiguredChangesToDatabaseAsync, or store the first document of this type before "
                + "fetching exclusively.");
        }

        throw new InvalidOperationException(
            $"There is no table '{table.Name}' for document type {documentType.FullName}, and a session "
            + "enlisted in a transaction it does not own cannot create one — the migration runs on its "
            + "own connection, which would block against the write lock that transaction is holding. "
            + "Call ApplyAllConfiguredChangesToDatabaseAsync (or create the table inside your own "
            + "transaction) before enlisting.");
    }

    /// <summary>
    ///     Fold this unit of work's events through every inline projection, queueing the resulting
    ///     snapshot writes.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Event versions have to be assigned before a projection sees them — an aggregate whose
    ///         <c>Apply</c> reads <c>IEvent.Version</c>, and the version stamped onto the snapshot,
    ///         both depend on it. Fisher normally assigns versions inside the write transaction, where
    ///         the current stream version has just been read under the write lock. Doing it here means
    ///         reading that version slightly earlier, outside the lock.
    ///     </para>
    ///     <para>
    ///         That is safe because it is not the guard: the same versions are re-derived inside the
    ///         transaction by <see cref="AppendPlanner" />, and the optimistic concurrency check still
    ///         happens there. A racing writer makes the commit fail, exactly as it would have.
    ///     </para>
    /// </remarks>
    private async Task ApplyInlineProjectionsAsync(IReadOnlyList<StreamAction> streams, CancellationToken token)
    {
        // The natural key lookup is maintained by an inline projection of its own (fisher#206), and it
        // runs whether or not the store has any *registered* inline projections — it is not on the
        // graph, deliberately, so BuildInlineProjections() does not return it. It needs no event
        // versions either: a key row names a stream, not a version, so it is applied ahead of the
        // version assignment rather than behind it.
        var naturalKeys = Options.Projections.NaturalKeyProjection;

        if (naturalKeys.HasAny)
        {
            await naturalKeys.ApplyAsync(this, streams, token).ConfigureAwait(false);
        }

        var projections = Options.Projections.BuildInlineProjections();

        if (projections.Length == 0)
        {
            return;
        }

        await new AppendPlanner(this).AssignVersionsAheadOfProjectionsAsync(streams, token).ConfigureAwait(false);

        foreach (var projection in projections)
        {
            await projection.ApplyAsync(this, streams, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Best-effort notification of the configured append observer with the events committed in
    ///     this unit of work.
    /// </summary>
    private void NotifyAppendObserver(IReadOnlyList<StreamAction> streams)
    {
        var observer = Options.Events.AppendObserver;

        if (observer is null || streams.Count == 0)
        {
            return;
        }

        var appended = streams.SelectMany(x => x.Events).ToList();

        if (appended.Count > 0)
        {
            observer(appended);
        }
    }

    /// <summary>
    ///     Execute the queued operations and hand each its result set back for postprocessing.
    /// </summary>
    /// <remarks>
    ///     Each operation is compiled and executed as its own command rather than being concatenated
    ///     into one. Operations bind parameters by position through the shared command builder, and
    ///     Fisher's append operation ends in a SELECT — batching them into a single SQLite command
    ///     would interleave their parameter numbering and force every consumer to walk result sets
    ///     with NextResult in lockstep. Sharing the transaction preserves the atomicity that matters
    ///     without that fragility.
    /// </remarks>
    /// <summary>
    ///     Take this session's queued operations, clearing the queue.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         For the async daemon's projection batch, which spans several tenant sessions but must
    ///         commit them — and the progression write — in one transaction, so a crash cannot leave a
    ///         projection ahead of or behind its recorded progress. Each session's operations are run
    ///         back through <see cref="ExecuteOperationsAsync" /> on that session, because
    ///         <c>ConfigureCommand</c> takes the session as its storage context and that is what
    ///         carries tenancy; executing one session's operations against another's would quietly
    ///         mis-scope them.
    ///     </para>
    ///     <para>
    ///         <b>Draining and executing are separate on purpose</b> — see fisher#12. The projection
    ///         batch runs its transaction inside the resilience pipeline, so a retried
    ///         <c>SQLITE_BUSY</c> re-executes the whole delegate; a drain inside it would leave the
    ///         retry with nothing to write while the progression row still committed, advancing a
    ///         projection past events whose documents were never written.
    ///     </para>
    /// </remarks>
    internal IReadOnlyList<Weasel.Storage.IStorageOperation> TakePendingOperations()
    {
        lock (_operationsLock)
        {
            var queued = _operations.ToArray();
            _operations.Clear();

            return queued;
        }
    }

    private int PendingOperationCount
    {
        get
        {
            lock (_operationsLock)
            {
                return _operations.Count;
            }
        }
    }

    /// <summary>
    ///     Run a set of operations built elsewhere through this session's batch executor, on a
    ///     connection and transaction it does not own.
    /// </summary>
    /// <remarks>
    ///     For the projection batch's raised events: the operations are planned there but still need a
    ///     session as their storage context, and the executor's exception transforms are what turn a
    ///     SQLite constraint code into Fisher's own exception types.
    /// </remarks>
    private DateTimeOffset? _saveTimestamp;

    /// <summary>
    ///     fisher#798: the one timestamp every document this save writes is stamped with, as <c>last_modified</c> and,
    ///     on insert, <c>created_at</c>. Taken when the first write asks for it and cleared when the next save starts,
    ///     so documents written together carry the same instant, as PostgreSQL's <c>transaction_timestamp()</c> gives
    ///     Marten. See <see cref="Storage.SaveTimestampBinder{TDoc}" />.
    /// </summary>
    internal DateTimeOffset SaveTimestamp => _saveTimestamp ??= Storage.SqliteTimestamp.NowToTheMillisecond();

    internal Task ExecuteOperationsAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<Weasel.Storage.IStorageOperation> operations, CancellationToken token)
        => operations.Count == 0
            ? Task.CompletedTask
            : ExecuteBatchAsync(connection, transaction, operations, token);

    /// <summary>
    ///     How many commands the last batch actually prepared, against how many operations it ran.
    ///     Read by the tests that pin the statement coalescing; nothing in production branches on it.
    /// </summary>
    internal int LastBatchCommandCount { get; private set; }

    internal int LastBatchOperationCount { get; private set; }

    /// <summary>
    ///     Execute a unit of work's operations, in order, inside the write transaction.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Each operation executes on its own and postprocesses its own reader.</b> What
    ///         fisher#171 changed is only that consecutive operations compiling to the *same* SQL share
    ///         one prepared statement (<see cref="ReusedCommand" />) instead of preparing a fresh
    ///         command each — a hundred-document save is one prepare rather than a hundred, which is
    ///         time the exclusive <c>BEGIN IMMEDIATE</c> lock is no longer held for. Nothing about how
    ///         an operation sees its results moved, so the optimistic-concurrency read is untouched.
    ///     </para>
    ///     <para>
    ///         <b>Concatenating the batch into one multi-statement command was the obvious fix and is
    ///         the wrong one on this provider.</b> It was measured before this was built, against
    ///         Microsoft.Data.Sqlite 10.0.9, and it is *slower than the code it replaces* — 1000
    ///         single-row upserts inside one transaction took 4-6 ms as separate commands and 82-192 ms
    ///         concatenated. The cost is parameter binding, not statements: the same 1000 statements
    ///         with their values inlined and no parameters at all run in 7.5 ms, and chunking the
    ///         concatenation traces the quadratic out in the open (10 per command 10 ms, 50 per command
    ///         22 ms, 250 per command 59 ms) — <c>SqliteParameterCollection</c> is rebound per prepared
    ///         statement against the whole collection, so N statements sharing one command's 3N
    ///         parameters is O(N²). Every chunk size measured is worse than a command per operation, so
    ///         there is no sweet spot to tune to; the ceilings are not the binding constraint either
    ///         (50,000 parameters and 50,000 statements in one command both execute).
    ///     </para>
    ///     <para>
    ///         <b>And it could not be made safe here even if it were fast, which is the more important
    ///         half.</b> Marten walks a concatenated batch with <c>NextResultAsync</c>, skipping the
    ///         advance for an operation marked <c>Weasel.Storage.NoDataReturnedCall</c>; marten#5210 was
    ///         an operation carrying that marker whose SQL did return a row, after which every later
    ///         operation postprocessed against somebody else's rows. Microsoft.Data.Sqlite makes that
    ///         sharper rather than softer: it surfaces a result set only for statements that return
    ///         *columns*, so a four-statement command whose second and fourth statements select yields
    ///         exactly two result sets — the walk's alignment would rest entirely on the marker being
    ///         truthful, which is the thing marten#5210 proves cannot be assumed.
    ///         <c>no_data_returned_operations.a_mislabelled_operation_cannot_misalign_the_batch</c>
    ///         plants that shape and still passes, because there is still no <c>NextResult</c> walk to
    ///         fall behind. (A guarded upsert matching no row *does* surface its own empty result set —
    ///         the provider skips zero-<em>column</em> statements, not zero-<em>row</em> ones — so that
    ///         particular hazard is not what rules concatenation out. The marker is.)
    ///     </para>
    ///     <para>
    ///         <b>The exception handling is Weasel's <c>OperationBatchExecutor</c>; the loop is not</b>
    ///         (fisher#465). <c>TryTransform</c> maps a provider exception through the operation's
    ///         <c>IExceptionTransform</c> (how a duplicate stream id becomes
    ///         <c>ExistingStreamIdCollisionException</c>) and <c>ThrowIfAny</c> rethrows what postprocessing
    ///         collected. <c>ExecuteEachAsync</c> is the same per-operation shape, but it has nowhere to put
    ///         the session logger's before, success and failure lines around each command, and the failure
    ///         line is deliberately written with the provider's exception <em>before</em> the transform,
    ///         which an executor that transforms inside its own catch cannot offer.
    ///     </para>
    /// </remarks>
    private async Task ExecuteBatchAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<Weasel.Storage.IStorageOperation> operations, CancellationToken token)
    {
        var exceptions = new List<Exception>();

        // Settled once for the whole batch rather than per operation: a hundred-document save should
        // not ask the logger a hundred times whether it is on, and a level change mid-batch would
        // otherwise log some of one transaction's statements and not others.
        var logging = IsLogging;

        await using var reused = new ReusedCommand(connection, transaction, CommandTimeout);

        foreach (var operation in operations)
        {
            var builder = new Weasel.Sqlite.CommandBuilder();
            operation.ConfigureCommand(builder, this);

            // Take owns the compiled command from here — it is either adopted as the standing one or
            // disposed after its parameters are moved onto it, so nothing leaks a native prepared
            // statement to finalization.
            var command = reused.Take(builder.Compile());

            if (logging)
            {
                Logger.OnBeforeExecute(command);
            }

            try
            {
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                await operation.PostprocessAsync(reader, exceptions, token).ConfigureAwait(false);

                if (logging)
                {
                    Logger.LogSuccess(command);
                }
            }
            catch (Exception e)
            {
                // Before the transform, so the log carries the provider's own account of what SQLite
                // refused — a transformed ExistingStreamIdCollisionException no longer says which
                // constraint failed, which is the thing worth having beside the statement.
                if (logging)
                {
                    Logger.LogFailure(command, e);
                }

                if (Weasel.Storage.OperationBatchExecutor.TryTransform(operation, e, out var transformed))
                {
                    ExceptionDispatchInfo.Capture(transformed).Throw();
                }

                throw;
            }
        }

        LastBatchCommandCount = reused.Prepared;
        LastBatchOperationCount = operations.Count;

        Weasel.Storage.OperationBatchExecutor.ThrowIfAny(exceptions);
    }

    // ---- IStorageSession ----

    IStorageSerializer IStorageSession.Serializer => LazilyCreate(ref _storageSerializer,
        () => StorageSerializerAdapter.For(FisherSerializer));

    // fisher#454: an enlisted session's storages see a database whose Hi-Lo sequences refuse to reserve
    // a block, rather than wait on the write lock the caller's transaction holds. See
    // EnlistedStorageDatabase.
    IStorageDatabase IStorageSession.Database => ActiveTransaction is null
        ? FisherDatabase
        : LazilyCreate(ref _enlistedDatabase, () => new Storage.Sequences.EnlistedStorageDatabase(FisherDatabase));

    IVersionTracker IStorageSession.Versions
        => LazilyCreate(ref _versionTracker, static () => new StorageVersionTracker());

    /// <summary>
    ///     Build <paramref name="field" /> once, however many threads ask at once — see
    ///     <see cref="_lazyLock" /> for why <c>??=</c> is not enough here.
    /// </summary>
    /// <remarks>
    ///     Double-checked: the uncontended read is the same read <c>??=</c> made, so the lock is paid
    ///     for exactly once per field per session. The field is a reference, and the reference is
    ///     published by the lock's release, so a caller that saw non-null saw a fully constructed
    ///     instance.
    /// </remarks>
    private T LazilyCreate<T>(ref T? field, Func<T> create) where T : class
    {
        if (field is not null)
        {
            return field;
        }

        lock (_lazyLock)
        {
            return field ??= create();
        }
    }

    /// <summary>
    ///     One tracker per document this session read under
    ///     <see cref="DocumentTracking.DirtyTracking" />, added by Weasel's dirty-tracking selectors as
    ///     each row is materialised. Empty under every other tracking mode, which is what makes
    ///     <see cref="ProcessChangeTrackers" /> free for a session that did not ask for it.
    /// </summary>
    IList<IChangeTracker> IStorageSession.ChangeTrackers => ChangeTrackers;

    // Port of marten#6351: an IBinaryDocument's payload is not in its JSON. Weasel's ChangeTracker<T> compares the
    // payload itself since weasel#956, so a plain list serves.
    private List<IChangeTracker> ChangeTrackers
        => LazilyCreate(ref _changeTrackers, static () => new List<IChangeTracker>());

    /// <summary>
    ///     The identity map, one <c>Dictionary&lt;TId, TDoc&gt;</c> per document type.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Written by the identity-map and dirty-tracking storage flavors and by the matching
    ///         Weasel selectors, and empty under <see cref="DocumentTracking.None" /> because neither is
    ///         resolved. So a lightweight session pays nothing for it.
    ///     </para>
    ///     <para>
    ///         <b>Unguarded, deliberately, and the reason is worth stating because fisher#13 is the
    ///         obvious precedent.</b> That bug was the async daemon queueing onto one session from
    ///         several threads, and the map is exactly the same kind of shared mutable state as the
    ///         operation queue was. The difference is that a tracking mode is only ever chosen by the
    ///         caller opening the session, and the daemon opens <c>LightweightSession()</c> everywhere —
    ///         so the concurrent caller is the one caller that never touches this. Guarding it here
    ///         would also only be half a guard: Weasel's selectors hold their own reference to the same
    ///         dictionary. A tracking session is single-threaded, as it is on Marten.
    ///     </para>
    /// </remarks>
    Dictionary<Type, object> IStorageSession.ItemMap => ItemMap;

    /// <remarks>
    ///     Its <em>creation</em> is guarded even though its contents are not, which is not an
    ///     inconsistency: the argument above is that a tracking session has one caller, and it costs
    ///     nothing to keep that argument about the dictionary's contents alone rather than also about
    ///     whether two callers can end up holding different dictionaries.
    /// </remarks>
    private Dictionary<Type, object> ItemMap
        => LazilyCreate(ref _itemMap, static () => new Dictionary<Type, object>());

    ConcurrencyChecks IStorageSession.Concurrency => ConcurrencyChecks.Enabled;

    IDocumentStorage IStorageSession.StorageFor(Type documentType)
        => (IDocumentStorage)typeof(FisherSession)
            .GetMethod(nameof(StorageFor), System.Reflection.BindingFlags.NonPublic |
                                           System.Reflection.BindingFlags.Instance)!
            .MakeGenericMethod(documentType)
            .Invoke(this, null)!;

    IDocumentStorage<T> IStorageSession.StorageFor<T>() => StorageFor<T>();

    /// <summary>
    ///     The storage flavor this session reads and writes <typeparamref name="T" /> through, chosen
    ///     by <see cref="SessionOptions.Tracking" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Every read path resolves through here, which is what makes the identity map cover
    ///         <c>Query&lt;T&gt;()</c> as well as <c>LoadAsync</c> — the LINQ provider takes both its
    ///         column list and its materializer from this storage, so a query under a tracking session
    ///         builds a tracking selector without knowing it did. That is Marten's behaviour, stated
    ///         plainly in its documentation ("applied to all documents loaded by Id or Linq queries").
    ///     </para>
    ///     <para>
    ///         The query-only flavor is deliberately unreachable from here. It is resolved directly
    ///         where a read genuinely has no session identity to feed — <c>AdvancedSql</c>'s select
    ///         list and its document materialization — and a tracking mode that resolved it would make
    ///         <c>Store</c> throw on a session the store hands out as writeable.
    ///     </para>
    /// </remarks>
    internal IDocumentStorage<T> StorageFor<T>() where T : notnull
    {
        var provider = FisherDatabase.Providers.StorageFor<T>();

        // The one place a tenant scope has to refuse something, and it covers every read and every
        // write because every one of them resolves storage here. A type registered without
        // MultiTenanted() has no tenant_id column, so a write "for another tenant" would land in the
        // single unscoped table and look like it had worked — the silent cross-tenant answer fisher#51
        // was, arrived at from the other direction.
        if (_parent is not null && !((Storage.ClosedShape.IFisherDocumentStorage)provider.Lightweight).IsConjoined)
        {
            throw new InvalidOperationException(
                $"'{typeof(T).Name}' is not multi-tenanted, so it cannot be reached through ForTenant("
                + $"\"{TenantId}\"): there is no tenant_id column to scope by, and the write would go to "
                + "the one table every tenant shares. Call StoreOptions.Schema.For<"
                + $"{typeof(T).Name}>().MultiTenanted(), or use the session itself.");
        }

        return SessionOptions.Tracking switch
        {
            DocumentTracking.IdentityOnly => provider.IdentityMap,
            DocumentTracking.DirtyTracking => provider.DirtyTracking,
            _ => provider.Lightweight
        };
    }

    // ---- JasperFx.Events.IStorageOperations ----
    //
    // The projection write path. Fisher implements it only as far as live aggregation needs, which is
    // to say the type constraint and nothing else: JasperFx's aggregation generics require the write
    // session to be an IStorageOperations, but folding a stream in memory never calls through any of
    // these. They come alive with document storage and the projection graph.

    public bool EnableSideEffectsOnInlineProjections => EventGraph.EnableSideEffectsOnInlineProjections;

    /// <summary>
    ///     Where an inline projection writes its snapshot for this tenant.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The document table is created on demand here rather than at configuration time: a
    ///         snapshot type is registered through <c>Projections.Snapshot&lt;T&gt;</c>, which may run
    ///         after the schema was last applied.
    ///     </para>
    ///     <para>
    ///         Not for an enlisted session — the same rule as <see cref="EnsureDocumentTablesAsync" />,
    ///         for the same reason: creating the table runs on the database's own connection, which
    ///         blocks against the write lock the caller's transaction is holding until the busy timeout
    ///         and then fails as "database is locked". This seam used to bypass that branch, so an
    ///         enlisted save on a store with any inline projection deadlocked against itself for thirty
    ///         seconds (fisher#300). The table is asserted on the caller's connection instead.
    ///     </para>
    /// </remarks>
    async Task<IProjectionStorage<TDoc, TId>>
        JasperFx.Events.IStorageOperations.FetchProjectionStorageAsync<TDoc, TId>(
            string tenantId, CancellationToken cancellationToken)
    {
        // Before anything Fisher-shaped: a registered provider means this type's rows are not in a
        // Fisher document table, so there is no table to create and no document storage to resolve —
        // asking for either would create a mapping and then a table nothing ever writes to.
        if (Options.Projections.StorageProviders.TryResolve<TDoc, TId>(this, tenantId) is { } registered)
        {
            return registered;
        }

        if (ActiveTransaction is not null)
        {
            await AssertDocumentTableExistsAsync(typeof(TDoc), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await FisherDatabase.EnsureDocumentTableAsync(typeof(TDoc), cancellationToken).ConfigureAwait(false);
        }

        var storage = (Weasel.Storage.IDocumentStorage<TDoc, TId>)StorageFor<TDoc>();
        var reads = (Weasel.Storage.IDocumentStorage<TDoc, TId>)FisherDatabase.Providers.StorageFor<TDoc>().Lightweight;

        return new Projections.FisherProjectionStorage<TDoc, TId>(this, storage, reads, tenantId);
    }

    private Events.Messaging.IMessageBatch? _messageBatch;

    /// <summary>
    ///     The message batch this unit of work publishes side effects through, created on first use.
    /// </summary>
    /// <remarks>
    ///     Lazy on purpose: a session that never publishes never asks the outbox for a batch, so the
    ///     commit-time hooks stay no-ops for the overwhelmingly common case of an application with no
    ///     bus integration.
    /// </remarks>
    public async ValueTask<IMessageSink> GetOrStartMessageSink()
    {
        // A tenant scope shares the unit of work, so it shares the batch that brackets it — a second
        // batch would flush its messages against a transaction it does not commit.
        if (_parent is not null)
        {
            return await _parent.GetOrStartMessageSink().ConfigureAwait(false);
        }

        return _messageBatch ??= await Options.Events.MessageOutbox.CreateBatch(this).ConfigureAwait(false);
    }

    private IReadOnlyList<IDocumentSessionListener>? _listeners;

    /// <summary>
    ///     The unit-of-work hooks this session runs: the store's, then its own (fisher#32).
    /// </summary>
    /// <remarks>
    ///     Composed once and cached, because <see cref="MarkAsDocumentLoaded" /> consults it for every
    ///     row of every read and a concatenation per row would be a real cost for a feature almost no
    ///     session uses. The consequence is that the two lists are read when the session first asks,
    ///     so registering a listener on an already-open session does not reach it — said on both
    ///     properties.
    /// </remarks>
    internal IReadOnlyList<IDocumentSessionListener> Listeners
        => _listeners ??= Options.Listeners.Count + SessionOptions.Listeners.Count == 0
            ? Array.Empty<IDocumentSessionListener>()
            : [.. Options.Listeners, .. SessionOptions.Listeners];

    /// <summary>
    ///     A document has been queued for writing. Fires <c>DocumentAddedForStorage</c>.
    /// </summary>
    /// <remarks>
    ///     Called by every storage flavor's <c>Store</c>, so this is the one place the hook needs to be
    ///     — the identity map's bookkeeping happens there too and for the same call.
    /// </remarks>
    public virtual void MarkAsAddedForStorage(object id, object document)
    {
        for (var i = 0; i < Listeners.Count; i++)
        {
            Listeners[i].DocumentAddedForStorage(id, document);
        }
    }

    /// <summary>
    ///     A document has been materialised from a row. Fires <c>DocumentLoaded</c>.
    /// </summary>
    /// <remarks>
    ///     Called by Weasel's lightweight, identity-map and dirty-tracking selectors alike, so the hook
    ///     covers loads by id and <c>Query&lt;T&gt;()</c> under every tracking mode. The query-only
    ///     selector does not call it, having no identity column to report — which is why a raw-SQL read
    ///     does not fire it.
    /// </remarks>
    public virtual void MarkAsDocumentLoaded(object id, object document)
    {
        for (var i = 0; i < Listeners.Count; i++)
        {
            Listeners[i].DocumentLoaded(id, document);
        }
    }

    /// <remarks>
    ///     The closed-shape storage's read seam, so this is where a document load gets its span
    ///     (fisher#48) and its log line (fisher#207). It covers executing the statement, not
    ///     materializing the document — the same boundary the LINQ path draws, and for the same reason.
    /// </remarks>
    public async Task<DbDataReader> ExecuteReaderAsync(DbCommand command, CancellationToken token = default)
    {
        using var activity = FisherTracing.StartOperation(FisherTracing.Load, Options);

        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("fisher.tenant", TenantId);
        }

        await ConfigureCommandAsync(command, token).ConfigureAwait(false);

        // Read once and reused below, so the two halves of one execution cannot disagree — a level
        // change between them would otherwise time a command whose start was never recorded.
        var logging = IsLogging;

        if (logging)
        {
            Logger.OnBeforeExecute(command);
        }

        try
        {
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

            if (logging)
            {
                Logger.LogSuccess(command);
            }

            return reader;
        }
        catch (Exception e)
        {
            if (logging)
            {
                Logger.LogFailure(command, e);
            }

            throw;
        }
    }

    /// <summary>
    ///     SQLite temporary tables are per-connection and live in the <c>temp</c> schema, so a plain
    ///     unique-per-session name suffices — there is no <c>#</c> prefix convention to honour as in
    ///     SQL Server.
    /// </summary>
    public string NextTempTableName() => $"fi_temp_{++_tempTableNumber}";

    // ---- IMetadataContext ----

    public string TenantId { get; internal set; }

    /// <summary>
    ///     marten#6004: where the events this session committed are, for
    ///     <see cref="IDocumentStore.WaitForProjectionsAsync(JasperFx.Events.EventStorePosition, IReadOnlyList{Type}, TimeSpan, CancellationToken)" />.
    ///     The highest event sequence any <c>SaveChangesAsync</c> on this session appended, with the session's
    ///     database and tenant. Null until a commit appends events.
    /// </summary>
    /// <remarks>
    ///     JasperFx 3.6.0's name (jasperfx#1218). The 3.5.0 name, <c>LastAppendedSequence</c>, is an obsolete
    ///     forwarder to this one on <see cref="JasperFx.Events.IStorageOperations" />, so a caller still using it
    ///     gets the same answer.
    /// </remarks>
    public JasperFx.Events.EventStorePosition? LastAppendedPosition { get; private set; }

    private void recordAppendedPosition(IReadOnlyList<JasperFx.Events.StreamAction> streams)
    {
        long highest = 0;
        foreach (var stream in streams)
        {
            foreach (var @event in stream.Events)
            {
                highest = Math.Max(highest, @event.Sequence);
            }
        }

        // Only ever forward: a later commit on the same session cannot move the position back
        if (highest <= 0 || LastAppendedPosition?.Sequence >= highest) return;

        LastAppendedPosition = new JasperFx.Events.EventStorePosition(FisherDatabase.Identifier, TenantId, highest);
    }

    // Delegated on a tenant scope: correlation, causation, user and headers describe the unit of work
    // rather than the tenant, and there is one unit of work. So a document written for another tenant
    // carries the same values as everything else in the transaction, and setting one through a scope
    // sets it for the whole of it.
    private string? _causationId;
    private string? _correlationId;
    private string? _currentUserName;

    public string? CausationId
    {
        get => _parent is null ? _causationId : _parent.CausationId;
        set
        {
            if (_parent is null) _causationId = value;
            else _parent.CausationId = value;
        }
    }

    public string? CorrelationId
    {
        get => _parent is null ? _correlationId : _parent.CorrelationId;
        set
        {
            if (_parent is null) _correlationId = value;
            else _parent.CorrelationId = value;
        }
    }

    public string? CurrentUserName
    {
        get => _parent is null ? _currentUserName : _parent.CurrentUserName;
        set
        {
            if (_parent is null) _currentUserName = value;
            else _parent.CurrentUserName = value;
        }
    }

    /// <inheritdoc />
    public string? LastModifiedBy
    {
        get => CurrentUserName;
        set => CurrentUserName = value;
    }

    private Dictionary<string, object>? _headers;

    public Dictionary<string, object>? Headers => _parent is null ? _headers : _parent.Headers;

    public bool CorrelationIdEnabled => Options.Events.EnableCorrelationId;
    public bool CausationIdEnabled => Options.Events.EnableCausationId;
    public bool HeadersEnabled => Options.Events.EnableHeaders;
    public bool UserNameEnabled => Options.Events.EnableUserName;

    /// <inheritdoc />
    public void QueueSqlCommand(string sql, params object?[] parameterValues)
        => QueueSqlCommand('?', sql, parameterValues);

    /// <inheritdoc />
    public void QueueSqlCommand(char placeholder, string sql, params object?[] parameterValues)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameterValues);

        QueueOperation(new Operations.ExecuteSqlStorageOperation(sql, placeholder, parameterValues));
    }

    /// <inheritdoc />
    public void SetHeader(string key, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (_parent is not null)
        {
            _parent.SetHeader(key, value);
            return;
        }

        _headers ??= new Dictionary<string, object>();
        _headers[key] = value;
    }

    /// <remarks>
    ///     <b>A tenant scope disposes nothing</b>, because it owns nothing — the connection is the
    ///     session's. Writing <c>await using var scope = session.ForTenant("b")</c> out of habit
    ///     therefore does no harm, where closing the shared connection would end the unit of work the
    ///     scope exists to join.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        if (_parent is not null)
        {
            return;
        }

        if (!ParticipantsOwnedByBatch)
        {
            await DisposeParticipantsAsync().ConfigureAwait(false);
        }

        // fisher#689: an exclusive fetch whose unit of work was never saved gives the write lock back here,
        // before the connection goes back to the pool.
        RollBackHeldTransaction();

        await _lifetime.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     Release every participant this session owns, before the connection they may still be
    ///     holding something against (fisher#305).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>This is the inline half of what <c>FisherProjectionBatch.DisposeAsync</c> does for the
    ///         daemon</b>, and it was missing. An EF-backed projection creates a <c>DbContext</c> per
    ///         unit of work and enlists it, and the context cannot dispose itself — it has to outlive
    ///         the apply that created it and survive a retried <c>SQLITE_BUSY</c>. The batch drains its
    ///         participants and so releases them; a session registered <c>Inline</c> has no batch, so
    ///         nothing did. The context leaked, silently, per commit.
    ///     </para>
    ///     <para>
    ///         <b>Ownership is the participant's to decide, not this method's.</b>
    ///         <c>DbContextTransactionParticipant</c> disposes its context only in the mode where Fisher
    ///         created it for a batch; a context handed over from DI belongs to its scope and is left
    ///         alone. That is why this disposes the <em>participant</em> rather than reaching for
    ///         anything it holds.
    ///     </para>
    ///     <para>
    ///         Participants are <b>not</b> cleared after a commit, so a session that commits several
    ///         times with an inline EF-backed projection registered accumulates one context per commit
    ///         until it is disposed. That is bounded by the session's lifetime — a scoped session is one
    ///         request — and clearing them instead would be a behaviour change for a caller who enlists
    ///         a participant once and commits twice, so it is recorded here and filed rather than
    ///         changed in passing (fisher#319).
    ///     </para>
    ///     <para>
    ///         <c>FisherProjectionBatch</c> calls this directly at the end of the batch, bypassing
    ///         <see cref="ParticipantsOwnedByBatch" /> — see that flag for why session disposal is the
    ///         wrong moment for a batch's session. Taking the list and nulling it is what makes a
    ///         second call a no-op, so the two owners cannot dispose the same participant twice.
    ///     </para>
    /// </remarks>
    internal async ValueTask DisposeParticipantsAsync()
    {
        if (_participants is not { Count: > 0 })
        {
            return;
        }

        var participants = _participants;
        _participants = null;

        foreach (var participant in participants)
        {
            switch (participant)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;

                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    /// <summary>
    ///     The synchronous half, which can only reach a participant that offers
    ///     <see cref="IDisposable" />.
    /// </summary>
    /// <remarks>
    ///     A participant that implements <see cref="IAsyncDisposable" /> alone is skipped rather than
    ///     blocked on, and that is the same trade <see cref="Dispose" /> itself documents one level up:
    ///     a type meant to be released on a synchronously-disposed container scope has to supply the
    ///     synchronous form. Fisher's own <c>DbContextTransactionParticipant</c> supplies both for
    ///     exactly this reason — <c>DbContext</c> does, so there is nothing to block on.
    /// </remarks>
    private void DisposeParticipants()
    {
        if (_participants is not { Count: > 0 })
        {
            return;
        }

        var participants = _participants;
        _participants = null;

        foreach (var participant in participants)
        {
            if (participant is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    /// <summary>
    ///     Synchronous disposal, for a container scope that disposes synchronously.
    /// </summary>
    /// <remarks>
    ///     Sessions are registered scoped by <c>AddFisher</c>, so this is the disposal path an
    ///     ASP.NET Core request actually takes when the scope is disposed through
    ///     <see cref="IDisposable" />. A container refuses outright to dispose a service offering only
    ///     <see cref="IAsyncDisposable" />, so declaring only the async form would make a scoped session
    ///     unusable rather than merely less efficient. <c>SqliteConnection</c> supplies both, so there
    ///     is nothing to block on.
    /// </remarks>
    /// <inheritdoc cref="DisposeAsync" />
    public void Dispose()
    {
        GC.SuppressFinalize(this);

        if (_parent is not null)
        {
            return;
        }

        if (!ParticipantsOwnedByBatch)
        {
            DisposeParticipants();
        }

        RollBackHeldTransaction();

        _lifetime.Dispose();
    }
}
