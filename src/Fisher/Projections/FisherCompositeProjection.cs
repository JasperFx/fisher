using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;

namespace Fisher.Projections;

/// <summary>
///     Several projections composed into ordered stages, rebuilt together in one pass (fisher#19).
/// </summary>
/// <remarks>
///     <para>
///         Stages run in order; the projections inside a stage run together. The point is a projection
///         that reads what an earlier one wrote — a rebuild that ran them independently would have to
///         replay the events twice and could still interleave them wrongly.
///     </para>
///     <para>
///         <b>Composites are always asynchronous.</b> A stage boundary is a point where earlier stages'
///         writes must be visible to later ones, which is a property of a daemon batch rather than of a
///         caller's unit of work — so an inline composite would be a stage boundary with nothing on
///         either side of it.
///     </para>
///     <para>
///         Everything here is JasperFx's <c>CompositeProjection&lt;TOperations, TQuerySession&gt;</c>;
///         Fisher supplies the closed session pair and the registration entry point, the same way it
///         does for the daemon and the projection scenario.
///     </para>
/// </remarks>
public class FisherCompositeProjection : CompositeProjection<IDocumentSession, IQuerySession>
{
    private readonly StoreOptions _options;

    internal FisherCompositeProjection(string name, StoreOptions options) : base(name)
    {
        _options = options;
        Lifecycle = ProjectionLifecycle.Async;
    }

    /// <summary>
    ///     fisher#109 (jasperfx#684): <c>KeepUnchangedMembers</c> is on and this composite has the single stage it
    ///     needs, so each member keeps its own version. A multi-stage composite replays every member whatever the
    ///     setting, and its members take its version as before (fisher#638).
    /// </summary>
    internal bool MembersKeepTheirOwnVersions =>
        KeepUnchangedMembers && Stages.Count(x => x.Projections.Count > 0) <= 1;

    /// <summary>
    ///     What this composite writes: every stage member's published types, plus the composite's own.
    /// </summary>
    /// <remarks>
    ///     fisher#63, the second half of marten#5175's branch. JasperFx's
    ///     <c>CompositeProjection.PublishedTypes()</c> overrides the base to return the stages' types,
    ///     which drops the <c>Options.StorageTypes</c> the base would have contributed — so
    ///     <c>composite.Options.DeleteViewTypeOnTeardown&lt;T&gt;()</c> was a rule the rebuild teardown
    ///     never saw. It is the composite's own rule and belongs to no member, so there is nowhere else
    ///     it could be picked up.
    /// </remarks>
    public override IEnumerable<Type> PublishedTypes()
        => base.PublishedTypes().Concat(Options.StorageTypes).Distinct();

    /// <summary>
    ///     Add an already-built projection to a stage.
    /// </summary>
    public void Add(IProjectionSource<IDocumentSession, IQuerySession> projection, int stageNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(projection);

        if (projection is ProjectionBase projectionBase)
        {
            projectionBase.Lifecycle = ProjectionLifecycle.Async;
            projectionBase.AssembleAndAssertValidity();
        }

        StageFor(stageNumber).Add(projection);
    }

    /// <summary>
    ///     Add a bare <see cref="IProjection" /> to a stage.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Wrapped, because a composite stage holds an <c>IProjectionSource</c> — which knows its
    ///         shards and version — and an <see cref="IProjection" /> only applies events. The wrapper is
    ///         JasperFx's <c>CompositeProjectionSource</c>, which Fisher's own copy was lifted into
    ///         (jasperfx#750).
    ///     </para>
    ///     <para>
    ///         A projection that implements <see cref="IPublishesTypes" /> or <see cref="IPublishesTables" />
    ///         says what it writes, and a rebuild of the composite clears it first (fisher#811). Fisher's
    ///         copy of the wrapper never learned to read either, so the replay ran on top of the previous
    ///         run's rows.
    ///     </para>
    /// </remarks>
    public void Add(IProjection projection, int stageNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(projection);

        StageFor(stageNumber).Add(new CompositeProjectionSource<IDocumentSession, IQuerySession>(projection));
    }

    /// <summary>
    ///     Add a bare <see cref="IProjection" /> to a stage, saying what it writes so a rebuild can
    ///     clear that data before replaying.
    /// </summary>
    /// <remarks>
    ///     fisher#63. A raw <see cref="IProjection" /> that is not a <c>ProjectionBase</c> describes
    ///     neither its storage nor its teardown, and a composite cannot invent either — so without this
    ///     its documents survive a rebuild and the replay writes on top of them. Typically
    ///     <c>options =&gt; options.DeleteViewTypeOnTeardown&lt;MyView&gt;()</c>. A projection that
    ///     <em>is</em> a <c>ProjectionBase</c>, or that implements <see cref="IPublishesTypes" /> or
    ///     <see cref="IPublishesTables" />, needs no help: the wrapper reads what it declares.
    /// </remarks>
    public void Add(IProjection projection, Action<AsyncOptions> configure, int stageNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(configure);

        var wrapper = new CompositeProjectionSource<IDocumentSession, IQuerySession>(projection);
        configure(wrapper.Options);

        StageFor(stageNumber).Add(wrapper);
    }

    /// <inheritdoc cref="Add(IProjectionSource{IDocumentSession,IQuerySession},int)" />
    public void Add<T>(int stageNumber = 1)
        where T : IProjectionSource<IDocumentSession, IQuerySession>, new()
        => Add(new T(), stageNumber);

    /// <summary>
    ///     Add a self-aggregating snapshot to a stage.
    /// </summary>
    /// <remarks>
    ///     Closed over the aggregate's own identity type rather than the stream identity primitive —
    ///     the same rule <c>Projections.Snapshot&lt;T&gt;</c> and live aggregation follow, for the same
    ///     source-generator reason. Registering the mapping is what puts the snapshot's table in the
    ///     schema.
    /// </remarks>
    /// <remarks>
    ///     Native AOT safe for the four canonical identity types, through the same factory
    ///     <c>Projections.Snapshot&lt;T&gt;</c> uses (fisher#398). A strong-typed id needs its type
    ///     declared in a native image, with <c>Projections.Snapshot&lt;T, TId&gt;()</c> or
    ///     <c>Projections.LiveStreamAggregation&lt;T, TId&gt;()</c> (fisher#423).
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "See FisherProjectionOptions.Snapshot<T>: the identity member is kept by the application's source-generated JsonSerializerContext.")]
    public void Snapshot<T>(int stageNumber = 1) where T : notnull
    {
        if (typeof(T).CanBeCastTo<ProjectionBase>())
        {
            throw new InvalidOperationException(
                "Snapshot<T> is for self-aggregating document types. Use Add() for a projection class "
                + $"such as {typeof(T).FullNameInCode()}.");
        }

        // jasperfx#1420: an [AggregateByTag] document is a single-tag projection over its identity member
        var source = AggregateByTagProjections.FindAttribute(typeof(T)) is { } byTag
            ? AggregateByTagProjections.Build(typeof(T), byTag.TagType)
            : _options.EventGraph.AggregateProjections.Create<T>(
                Storage.AggregateIdentity.ResolveIdType(typeof(T), _options.EventGraph.StreamIdentity));

        source.Lifecycle = ProjectionLifecycle.Async;
        source.AssembleAndAssertValidity();

        _options.Schema.MappingFor(typeof(T));

        StageFor(stageNumber).Add((IProjectionSource<IDocumentSession, IQuerySession>)source);
    }

    /// <summary>
    ///     <see cref="Snapshot{T}" /> for an aggregate keyed on a strong-typed id, closed statically so it
    ///     works in a Native AOT image (fisher#423). See <c>Projections.Snapshot&lt;T, TId&gt;()</c>.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "See FisherProjectionOptions.Snapshot<T>: the identity member is kept by the application's source-generated JsonSerializerContext.")]
    public void Snapshot<T, TId>(int stageNumber = 1) where T : notnull where TId : notnull
    {
        _options.Projections.DeclareAggregateIdentity<T, TId>();
        Snapshot<T>(stageNumber);
    }
}
