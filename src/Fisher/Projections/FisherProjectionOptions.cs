using System.Diagnostics.CodeAnalysis;
using Fisher.Events;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;

namespace Fisher.Projections;

/// <summary>
///     Projection registration and configuration for Fisher — <c>StoreOptions.Projections</c>.
/// </summary>
/// <remarks>
///     <para>
///         All three lifecycles work: Live goes through the aggregator cache behind
///         <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.AggregatorFor{T}" />, Inline
///         is applied during <c>SaveChangesAsync</c> in the same transaction as the events, and Async is
///         run by the projection daemon. The graph also carries <c>DiscoverGeneratedEvolvers</c> /
///         <c>AllAggregateTypes</c>, which report the self-aggregating types whose evolvers the source
///         generator emitted.
///     </para>
///     <para>
///         Standing this up was cheap only because the write surface work already paid its
///         prerequisites: <c>ProjectionGraph</c> constrains the write session to be both the read
///         session and an <c>IStorageOperations</c>, which <see cref="IDocumentSession" /> became when
///         live aggregation landed.
///     </para>
/// </remarks>
public class FisherProjectionOptions : ProjectionGraph<IProjection, IDocumentSession, IQuerySession>
{
    private readonly EventGraph _events;

    internal FisherProjectionOptions(EventGraph events) : base(events, "fisher")
    {
        _events = events;

        // The schema is asked lazily rather than captured, because it is created after this is — and a
        // registration's ordering check is the whole reason it needs to ask at all.
        StorageProviders = new ProjectionStorageRegistry(type => _events.Options.Schema.HasMappingFor(type));
    }

    /// <summary>
    ///     Register every event type a newly added projection handles, so a process that only reads can
    ///     still resolve those events by name.
    /// </summary>
    protected override void onAddProjection(object projection)
    {
        if (projection is ProjectionBase projectionBase)
        {
            foreach (var eventType in projectionBase.IncludedEventTypes)
            {
                _events.AddEventType(eventType);
            }
        }
    }

    /// <summary>
    ///     Register a self-aggregating document type to be snapshotted — the equivalent of Marten's
    ///     <c>Projections.Snapshot&lt;T&gt;()</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="SnapshotLifecycle.Inline" /> writes the snapshot in the same transaction as the
    ///         events that produced it; <see cref="SnapshotLifecycle.Async" /> hands it to the projection
    ///         daemon, which writes it in its own transaction alongside the shard's progress. Registering
    ///         the document mapping here is what gets the snapshot's table created with the rest of the
    ///         schema either way.
    ///     </para>
    ///     <para>
    ///         Native AOT safe for the four canonical identity types (fisher#398). An aggregate keyed on
    ///         a strong-typed id needs <see cref="Snapshot{T,TId}" /> in a native image (fisher#423).
    ///     </para>
    /// </remarks>
    /// <typeparam name="T">
    ///     The aggregate type. It must be self-aggregating — carrying its own <c>Create</c> /
    ///     <c>Apply</c> methods. Use <c>Add</c> for a projection class.
    /// </typeparam>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification =
            "T's identity member is found by reflection over its public properties. Under Native AOT the application's source-generated JsonSerializerContext references every serialized property of the aggregate, which keeps it; the same argument document storage rests on (fisher#384), measured in smoke/aot-consumer (fisher#398).")]
    public void Snapshot<T>(SnapshotLifecycle lifecycle) where T : notnull
    {
        // jasperfx#1420: an [AggregateByTag] document is a single-tag projection over its identity member, folding
        // every event carrying its tag rather than one stream's, as in Marten 10.2 and Polecat 6.2
        if (AggregateByTagProjections.FindAttribute(typeof(T)) is { } byTag)
        {
            RegisterSnapshot<T>(lifecycle, AggregateByTagProjections.Build(typeof(T), byTag.TagType));
            return;
        }

        // Closed over the aggregate's own identity type, not the stream identity primitive — the same
        // rule live aggregation follows, and for the same source-generator reason. See CLAUDE.md.
        var idType = Storage.AggregateIdentity.ResolveIdType(typeof(T), _events.StreamIdentity);
        RegisterSnapshot<T>(lifecycle, _events.AggregateProjections.Create<T>(idType));
    }

    /// <summary>
    ///     <see cref="Snapshot{T}" /> for an aggregate keyed on a strong-typed id, naming the id type so
    ///     the projection is closed statically — which is what a Native AOT image needs (fisher#423).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Under the JIT the one-argument form already works for a wrapper, by closing the projection
    ///         reflectively. In a native image that has no code to run for a <c>readonly record struct</c>
    ///         id, so the registration has to name both types while they are still generic arguments —
    ///         the same reason a strong-typed document id is declared with <c>Identity(...)</c> (fisher#386).
    ///     </para>
    ///     <para>
    ///         The declaration also serves live aggregation of <typeparamref name="T" />, so
    ///         <c>AggregateStreamAsync</c> and <c>FetchForWriting</c> close the same way.
    ///     </para>
    /// </remarks>
    /// <typeparam name="T">The self-aggregating document type.</typeparam>
    /// <typeparam name="TId">
    ///     <typeparamref name="T" />'s identity type, which is checked against its identity member.
    /// </typeparam>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "See Snapshot<T>: the identity member is kept by the application's source-generated JsonSerializerContext.")]
    public void Snapshot<T, TId>(SnapshotLifecycle lifecycle) where T : notnull where TId : notnull
    {
        DeclareAggregateIdentity<T, TId>();
        RegisterSnapshot<T>(lifecycle, new SingleStreamProjection<T, TId>());
    }

    /// <summary>
    ///     Declare that a live-aggregated type is keyed on a strong-typed id, so live aggregation closes its
    ///     projection statically in a Native AOT image (fisher#423).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Registers nothing that runs. A live aggregate is built on demand by
    ///         <c>AggregateStreamAsync</c>, <c>FetchForWriting</c> and their relatives, and this only tells
    ///         that build which identity type to close over. Needed for a strong-typed id in a native image,
    ///         and only where the type has no <see cref="Snapshot{T,TId}" />, which declares it too.
    ///     </para>
    ///     <para>
    ///         For the canonical identity types, and for any type under the JIT, it is unnecessary.
    ///     </para>
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "See Snapshot<T>: the identity member is kept by the application's source-generated JsonSerializerContext.")]
    public void LiveStreamAggregation<T, TId>() where T : notnull where TId : notnull
        => DeclareAggregateIdentity<T, TId>();

    /// <summary>
    ///     Record <typeparamref name="TId" /> as <typeparamref name="T" />'s identity type, refusing one the
    ///     identity member disagrees with.
    /// </summary>
    /// <remarks>
    ///     The source generator keys an aggregate's dispatcher on its identity member's type, so a projection
    ///     closed over any other type would find no dispatcher and fail far from this line.
    /// </remarks>
    [RequiresUnreferencedCode("Resolves T's identity member by reflection over its public properties.")]
    internal void DeclareAggregateIdentity<T, TId>() where T : notnull where TId : notnull
    {
        var idType = Storage.AggregateIdentity.ResolveIdType(typeof(T), _events.StreamIdentity);

        if (idType != typeof(TId))
        {
            throw new ArgumentException(
                $"'{typeof(T).FullNameInCode()}' is keyed on '{idType.FullNameInCode()}', not on "
                + $"'{typeof(TId).FullNameInCode()}'. Name the type of its identity member.");
        }

        _events.AggregateProjections.Declare<T, TId>();
    }

    private void RegisterSnapshot<T>(SnapshotLifecycle lifecycle, ProjectionBase source) where T : notnull
    {
        if (typeof(T).CanBeCastTo<ProjectionBase>())
        {
            throw new InvalidOperationException(
                "Snapshot<T> is for self-aggregating document types. Register a projection class with " +
                $"Add() instead of {typeof(T).FullNameInCode()}.");
        }

        var projectionLifecycle = lifecycle == SnapshotLifecycle.Async
            ? ProjectionLifecycle.Async
            : ProjectionLifecycle.Inline;

        source.Lifecycle = projectionLifecycle;
        source.AssembleAndAssertValidity();

        // The snapshot needs somewhere to live; registering the mapping puts its table in the schema.
        // Unless it already has somewhere else to live, in which case mapping it would put a second,
        // empty table in the migration and leave the reader wondering which one the projection uses.
        if (!StorageProviders.HasProviderFor(typeof(T)))
        {
            _events.Options.Schema.MappingFor(typeof(T));
        }

        Add((IProjectionSource<IDocumentSession, IQuerySession>)source, projectionLifecycle);
    }

    /// <summary>
    ///     Register several projections as one composite, running in ordered stages.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Always asynchronous — see <see cref="FisherCompositeProjection" /> for why a stage
    ///         boundary only means something inside a daemon batch.
    ///     </para>
    ///     <para>
    ///         The child projections' event types are registered on the event graph here rather than by
    ///         each child, because a child inside a composite is never registered on its own and would
    ///         otherwise contribute nothing to what the store knows how to deserialize.
    ///     </para>
    /// </remarks>
    public void CompositeProjectionFor(string name, Action<FisherCompositeProjection> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        var composite = new FisherCompositeProjection(name, _events.Options);
        configure(composite);
        composite.AssembleAndAssertValidity();

        // fisher#638, as Marten does (ProjectionOptions.CompositeProjectionFor). A member keeps no
        // version of its own: bumping the composite has to give every member a new progression row and,
        // for an aggregation, a new table, or the new version writes into the old version's state.
        //
        // fisher#109 (jasperfx#684), as Polecat (polecat#1147): except with KeepUnchangedMembers on a
        // single-stage composite. Then each member runs under its own version, and a member is kept across a
        // bump of the composite by keeping its version, which it couldn't do if it took the composite's. You
        // bump the members you changed as well as the composite.
        if (!composite.MembersKeepTheirOwnVersions)
        {
            foreach (var child in composite.AllProjections().OfType<ProjectionBase>())
            {
                child.OverwriteVersion(composite.Version);
            }
        }

        foreach (var child in composite.AllProjections().OfType<ProjectionBase>())
        {
            foreach (var eventType in child.IncludedEventTypes)
            {
                _events.AddEventType(eventType);
            }
        }

        // fisher#811: what the members publish is mapped here, as Add(ProjectionBase, lifecycle) maps what a
        // projection registered on its own publishes. The rebuild teardown only clears a published type the schema
        // has mapped, so a document a bare IPublishesTypes member writes was replayed onto by a rebuild run from a
        // process that had not written one yet, which is every `projections rebuild` from the command line. A type
        // with a registered storage provider is skipped, for fisher#111's reason.
        foreach (var published in composite.PublishedTypes())
        {
            if (StorageProviders.HasProviderFor(published))
            {
                continue;
            }

            _events.Options.Schema.MappingFor(published);
        }

        All.Add(composite);
    }

    /// <summary>
    ///     Register an already-built projection.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Most projection base classes are their own <see cref="IProjectionSource{T,T}" /> — an
    ///         aggregation projection knows what it publishes and how to slice for it. A bare
    ///         <see cref="IProjection" /> is not: it is a lump of code that applies events and nothing
    ///         more, so it is wrapped in JasperFx's <c>ProjectionWrapper</c> to give it the shard and
    ///         lifecycle plumbing. Polecat wraps in the same place and for the same reason.
    ///     </para>
    ///     <para>
    ///         A wrapped projection publishes no types, so nothing is mapped for it — which is correct
    ///         rather than a shortcoming: what such a projection writes, and where, is its own business,
    ///         and Fisher only creates tables for types it was told about.
    ///     </para>
    ///     <para>
    ///         <b>A published type with a registered storage provider is skipped</b>, the same check
    ///         <see cref="Snapshot{T}" /> makes and for the same reason: its rows are not in a Fisher
    ///         document table, so mapping it would put a second, empty table in the migration and leave
    ///         a reader wondering which one the projection uses. <b>This was fisher#111</b>, and only
    ///         <c>Snapshot&lt;T&gt;</c> had the guard — so an EF Core-backed
    ///         <c>SingleStreamProjection</c> registered here, and <em>every</em> EF-backed
    ///         <c>MultiStreamProjection</c>, since this overload is the only door for one. Silent in
    ///         both directions: the projection works, because storage resolution checks the registry
    ///         first, and the stray table sits in the schema forever.
    ///     </para>
    /// </remarks>
    public void Add(ProjectionBase projection, ProjectionLifecycle lifecycle)
    {
        projection.Lifecycle = lifecycle;
        projection.AssembleAndAssertValidity();

        if (projection is not IProjectionSource<IDocumentSession, IQuerySession> source)
        {
            if (projection is not IProjection bare)
            {
                throw new ArgumentOutOfRangeException(nameof(projection),
                    $"'{projection.GetType().Name}' is neither an IProjectionSource nor a Fisher "
                    + "IProjection, so there is nothing for the daemon to run. Derive from one of the "
                    + "projection base classes, or implement Fisher.Projections.IProjection.");
            }

            Add(new ProjectionWrapper<IDocumentSession, IQuerySession>(bare, lifecycle), lifecycle);

            return;
        }

        foreach (var published in source.PublishedTypes())
        {
            // Unless it already has somewhere else to live, exactly as Snapshot<T> checks — see the
            // remarks. Asked per published type rather than per projection, because a projection may
            // publish several and only some of them be registered.
            if (StorageProviders.HasProviderFor(published))
            {
                continue;
            }

            _events.Options.Schema.MappingFor(published);
        }

        Add(source, lifecycle);
    }

    /// <summary>
    ///     Register a projection by type, constructing it — the spelling both siblings use.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>Projections.Add&lt;OrderProjection&gt;(ProjectionLifecycle.Inline)</c> is what
    ///         registration code in the wild is written against, and it is the one line that stopped an
    ///         otherwise identical block from being shared across the three stores (fisher#76). It shows
    ///         up once per projection, and <see cref="Snapshot{T}" /> already takes its type argument, so
    ///         the two halves of one registration block were inconsistent with each other as well.
    ///     </para>
    ///     <para>
    ///         <b>This hides an inherited overload rather than adding a missing one, and that is the
    ///         point.</b> <c>ProjectionGraph.Add&lt;TProjectionType&gt;</c> compiles today and goes
    ///         straight to <c>All.Add</c> — bypassing <c>Register</c>, so it invokes neither
    ///         <see cref="onAddProjection" /> (which registers the projection's event types, without
    ///         which a process that only reads cannot resolve them by name) nor the
    ///         <c>PublishedTypes()</c> sweep above (without which the projection's document type is
    ///         never mapped and its <b>table is never created</b>). Both failures are silent at
    ///         registration. Routing through the instance overload is what makes the generic form mean
    ///         the same thing as the form beside it.
    ///     </para>
    ///     <para>
    ///         The constraint is deliberately weaker than the base's, which demands
    ///         <c>IProjectionSource</c>: the instance overload accepts a bare
    ///         <see cref="IProjection" /> and wraps it, so requiring more here would refuse a projection
    ///         the store can perfectly well run. Every call that satisfied the base still compiles.
    ///     </para>
    /// </remarks>
    /// <typeparam name="TProjection">
    ///     The projection class, which must have a parameterless constructor. Use the instance overload
    ///     for a projection that needs constructor arguments.
    /// </typeparam>
    public new void Add<TProjection>(ProjectionLifecycle lifecycle,
        Action<AsyncOptions>? asyncConfiguration = null)
        where TProjection : ProjectionBase, new()
    {
        var projection = new TProjection();

        // Before Add, matching the base's ordering: the options a rebuild reads have to be in place
        // before AssembleAndAssertValidity runs over them.
        asyncConfiguration?.Invoke(projection.Options);

        Add(projection, lifecycle);
    }

    /// <summary>
    ///     Register a subscription — arbitrary code the async daemon drives over each range of events,
    ///     rather than a projection folding them into storage (fisher#21).
    /// </summary>
    /// <param name="subscription">The subscription. Deriving from <c>SubscriptionBase</c> is optional.</param>
    /// <param name="configure">
    ///     Its shard options — batch size, where to start from, event filtering. Only reached when the
    ///     subscription carries them, which a bare <c>ISubscription</c> does once wrapped.
    /// </param>
    /// <remarks>
    ///     A subscription is a daemon shard like a projection, so it needs the async daemon running to
    ///     do anything at all — <c>AddAsyncDaemon()</c>, or <c>BuildProjectionDaemonAsync</c> by hand.
    ///     There is no inline equivalent, because "inline" would just be code in the caller's own unit
    ///     of work.
    /// </remarks>
    public void Subscribe(Subscriptions.ISubscription subscription,
        Action<ISubscriptionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var source = subscription as ISubscriptionSource<IDocumentSession, IQuerySession>
                     ?? new Subscriptions.SubscriptionWrapper(subscription);

        if (source is ISubscriptionOptions options)
        {
            configure?.Invoke(options);
        }

        registerSubscription(source);
    }

    /// <inheritdoc cref="Subscribe(Subscriptions.ISubscription, Action{ISubscriptionOptions})" />
    public void Subscribe<T>(Action<ISubscriptionOptions>? configure = null)
        where T : Subscriptions.ISubscription, new()
        => Subscribe(new T(), configure);

    /// <summary>
    ///     Projection document types whose storage is something other than a Fisher document table
    ///     (fisher#50).
    /// </summary>
    /// <remarks>
    ///     Empty for every store that has not asked for one, and consulted before Fisher's own document
    ///     storage is built — see <see cref="ProjectionStorageRegistry" />.
    /// </remarks>
    public ProjectionStorageRegistry StorageProviders { get; }

    /// <summary>
    ///     Every natural key declared by a registered aggregate projection (fisher#40).
    /// </summary>
    /// <remarks>
    ///     The definitions themselves are JasperFx's — <c>[NaturalKey]</c> on the aggregate and
    ///     <c>[NaturalKeySource]</c> or <c>NaturalKeyFor(...)</c> for the extractors, all discovered by
    ///     <c>JasperFxAggregationProjectionBase</c>. What a store supplies is the storage seam, the same
    ///     division as the async daemon. Fisher reaches them through the registered projections rather
    ///     than through a registry of its own, because that is where the discovery already put them.
    /// </remarks>
    internal IReadOnlyList<JasperFx.Events.NaturalKeyDefinition> NaturalKeys
        => All.OfType<IAggregateProjection>()
            .Select(x => x.NaturalKeyDefinition)
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();

    /// <inheritdoc cref="NaturalKeys" />
    internal JasperFx.Events.NaturalKeyDefinition? NaturalKeyFor(Type aggregateType)
        => NaturalKeys.FirstOrDefault(x => x.AggregateType == aggregateType);

    /// <summary>
    ///     Every natural key an aggregate can be fetched by: the one it owns, if any, and every mapped key
    ///     (<c>[MappedNaturalKey&lt;T&gt;]</c>) whose source JasperFx resolved when the store was built
    ///     (fisher#679).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Walks <c>AllAggregateProjections()</c> rather than <see cref="NaturalKeys" />, so a member of a
    ///         composite projection is found too. A member of a composite cannot <em>own</em> a key — JasperFx
    ///         refuses that while the store is built — but it can map one to an owner registered outside it,
    ///         and that is the only way such a member is reachable by natural key at all.
    ///     </para>
    ///     <para>
    ///         An unresolved mapped key is left out. JasperFx resolves every one of them in
    ///         <c>AssertValidity</c> and refuses the store when it cannot, so an unresolved key here means the
    ///         store was never validated, and there is no lookup to read for it.
    ///     </para>
    /// </remarks>
    internal IReadOnlyList<JasperFx.Events.NaturalKeyDefinition> AllNaturalKeysFor(Type aggregateType)
    {
        var aggregate = AllAggregateProjections().FirstOrDefault(x => x.AggregateType == aggregateType);
        if (aggregate is null)
        {
            return [];
        }

        var keys = new List<JasperFx.Events.NaturalKeyDefinition>();
        if (aggregate.NaturalKeyDefinition is { } owned)
        {
            keys.Add(owned);
        }

        keys.AddRange(aggregate.MappedNaturalKeyDefinitions.Where(x => x.SourceProjectionDefinition is not null));

        return keys;
    }

    /// <summary>
    ///     fisher#692, as Marten 10 and Polecat 6 (marten#6150, polecat#1131): a natural key of the store's own stream
    ///     identity type, a bare <c>string</c> on a string-identity store or a <c>Guid</c> on a Guid one, is refused
    ///     when the store is built. <c>FetchForWriting&lt;T, string&gt;</c> and the other fetches by <c>string</c> are
    ///     fetches by stream key there, so a fetch by such a key cannot be told apart from one by stream key. Fisher
    ///     used to settle it by letting the stream identity win, which silently found nothing, or started a new
    ///     stream named after the key. A bare <c>string</c> key on a Guid-identity store is a natural key, and is
    ///     unaffected. Same wording as the other two stores.
    /// </summary>
    internal void AssertNaturalKeysAreNotStreamIdentities()
    {
        var streamIdentityType = _events.StreamIdentity == JasperFx.Events.StreamIdentity.AsGuid
            ? typeof(Guid)
            : typeof(string);

        var messages = AllAggregateProjections()
            .SelectMany(aggregate => new[] { aggregate.NaturalKeyDefinition }
                .Concat(aggregate.MappedNaturalKeyDefinitions)
                .OfType<JasperFx.Events.NaturalKeyDefinition>()
                .Where(x => x.OuterType == streamIdentityType)
                .Select(x =>
                    $"Natural key {aggregate.AggregateType.FullNameInCode()}.{x.Member.Name} has type {streamIdentityType.FullNameInCode()}, the same type as this store's stream identity ({_events.StreamIdentity}), so fetching by it would fetch by stream identity instead. Wrap it in a strong-typed identifier, such as a record struct with a single Value property."))
            .ToArray();

        if (messages.Length > 0)
        {
            throw new InvalidProjectionException(messages);
        }
    }

    /// <summary>
    ///     fisher#696, as Marten 10 (marten#6186): <c>SubscribeFromPriorVersionMark()</c> starts a new projection
    ///     version where the prior version left off, on the understanding that a backfill of the same name applies
    ///     the events up to that mark. Fisher runs no projection backfills (fisher#643), and a new <c>Version</c> of
    ///     a single-stream or multi-stream projection writes to a new, empty table, so every document it built would
    ///     be missing its history. Refused when the store is built rather than built silently.
    /// </summary>
    /// <remarks>
    ///     Left alone: event projections (the documented use, a new version working on the documents the prior
    ///     version wrote), <c>Version</c> 1 (no prior version, so the mark is the projection's own progress) and
    ///     inline projections (the daemon never starts one, so the starting position is never read). A composite's
    ///     members are judged through the composite, whose shard and options decide where they start.
    /// </remarks>
    internal void AssertNoPriorVersionMarkOnVersionedAggregates()
    {
        var messages = new List<string>();

        foreach (var aggregate in All.OfType<IAggregateProjection>())
        {
            if (aggregate.Lifecycle != ProjectionLifecycle.Async || aggregate.Version <= 1) continue;
            if (!aggregate.Options.StartsFromPriorVersionMark) continue;

            messages.Add(PriorVersionMarkMessage(
                $"Aggregate projection for {aggregate.AggregateType.FullNameInCode()}", aggregate.Version));
        }

        foreach (var composite in All.OfType<CompositeProjection<IDocumentSession, IQuerySession>>())
        {
            if (composite.Lifecycle != ProjectionLifecycle.Async || composite.Version <= 1) continue;
            if (!composite.Options.StartsFromPriorVersionMark) continue;

            // A member normally carries the composite's version, so every aggregate member writes to a new table.
            // With KeepUnchangedMembers (fisher#109) a member keeps its own version, and one still at version 1
            // keeps its table and its progress, so only the members above version 1 can be the new, empty ones.
            var aggregates = AggregatesIn(composite)
                .Where(x => x.Version > 1)
                .Select(x => x.AggregateType.FullNameInCode())
                .Distinct()
                .ToArray();
            if (aggregates.Length == 0) continue;

            messages.Add(PriorVersionMarkMessage(
                $"Composite projection '{composite.Name}', which projects {string.Join(", ", aggregates)},",
                composite.Version));
        }

        if (messages.Count > 0)
        {
            throw new InvalidProjectionException(messages.ToArray());
        }
    }

    private static string PriorVersionMarkMessage(string subject, uint version) =>
        $"{subject} is at Version {version} and calls Options.SubscribeFromPriorVersionMark(). A new version of an aggregate projection writes its documents to a new, empty table, and Fisher does not run projection backfills (https://github.com/JasperFx/fisher/issues/643), so the events before the prior version's mark would never be applied and every document would be built without its history. Remove SubscribeFromPriorVersionMark() to let the new version catch up over the whole event history, or rebuild it.";

    /// <summary>
    ///     Every registered flat-table projection, including one that is a member of a composite at any depth
    ///     (fisher#811).
    /// </summary>
    /// <remarks>
    ///     A flat table's name has to be folded into the store's logical schema and its table put in the
    ///     migration, and both used to look at the top-level registrations only. So a flat table inside a
    ///     composite was never created, and its first batch failed with <c>no such table</c>.
    /// </remarks>
    internal IEnumerable<Flattened.FlatTableProjection> AllFlatTableProjections()
    {
        return All.SelectMany(flatTablesIn);

        static IEnumerable<Flattened.FlatTableProjection> flatTablesIn(
            IProjectionSource<IDocumentSession, IQuerySession> source)
        {
            if (source is Flattened.FlatTableProjection flatTable)
            {
                return [flatTable];
            }

            return source is CompositeProjection<IDocumentSession, IQuerySession> composite
                ? composite.AllProjections().SelectMany(flatTablesIn)
                : [];
        }
    }

    private static IEnumerable<IAggregateProjection> AggregatesIn(
        CompositeProjection<IDocumentSession, IQuerySession> composite)
    {
        foreach (var member in composite.AllProjections())
        {
            if (member is IAggregateProjection aggregate)
            {
                yield return aggregate;
            }

            if (member is CompositeProjection<IDocumentSession, IQuerySession> nested)
            {
                foreach (var inner in AggregatesIn(nested))
                {
                    yield return inner;
                }
            }
        }
    }

    private Fisher.Events.Storage.NaturalKeyProjection? _naturalKeyProjection;

    /// <summary>
    ///     The projection that maintains the natural key lookup, on the append path and on the daemon's
    ///     replay alike (fisher#206).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Built lazily and cached, because <see cref="NaturalKeys" /> walks every registered
    ///         projection on every read and both of its callers are on a hot path — the session's
    ///         commit and the daemon's batch.
    ///     </para>
    ///     <para>
    ///         <b>Not a member of <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.All" />.</b>
    ///         It is an index over streams rather than a projection anybody registered, so giving it a
    ///         shard would put a rebuildable projection in front of an operator that indexes streams
    ///         they did not ask about. Marten's equivalent is likewise an inline projection plus a
    ///         daemon hook rather than an <c>IProjectionSource</c>.
    ///     </para>
    /// </remarks>
    internal Fisher.Events.Storage.NaturalKeyProjection NaturalKeyProjection
        => Volatile.Read(ref _naturalKeyProjection) ?? LazyInitializer.EnsureInitialized(ref _naturalKeyProjection,
            ref _lazyLock, () => new Fisher.Events.Storage.NaturalKeyProjection(_events, NaturalKeys));

    private IInlineProjection<IDocumentSession>[]? _inlineProjections;

    // fisher#762. Taken only while a lazy above is first created, so two first readers build one.
    private object? _lazyLock;

    /// <summary>
    ///     The inline projections to apply on every commit, built once.
    /// </summary>
    internal IInlineProjection<IDocumentSession>[] BuildInlineProjections()
        => Volatile.Read(ref _inlineProjections) ?? LazyInitializer.EnsureInitialized(ref _inlineProjections,
            ref _lazyLock, () => All
                .Where(x => x.Lifecycle == ProjectionLifecycle.Inline)
                .Select(x => x.BuildForInline())
                .ToArray());
}
