using JasperFx.Events.Tags;
using Fisher.Events;

namespace Fisher.Batching;

/// <summary>
///     A set of DCB reads declared up front and run together by <see cref="Execute" />.
/// </summary>
/// <remarks>
///     <para>
///         <strong>This exists for API parity, not for speed, and that is a deliberate choice rather
///         than an unfinished one.</strong> In Marten and Polecat a batch earns its keep by collapsing
///         several network round trips into one. SQLite is embedded, so there are no round trips to
///         collapse and Fisher gains essentially nothing in throughput. It is here so that DCB code
///         written against one Critter Stack store runs unchanged against another, and so Fisher can
///         honestly enroll in the shared batched-query compliance tests rather than passing them on a
///         test-only shim.
///     </para>
///     <para>
///         Do not reach for this expecting it to be faster than the same reads issued directly — it is
///         not, and it is not trying to be. The one property that does still hold: the reads run back
///         to back against one connection with nothing interleaved, so a set of boundaries is
///         established against a coherent view rather than drifting apart as each is fetched.
///     </para>
///     <para>
///         Each method hands back a task that does <em>not</em> complete until <see cref="Execute" />
///         runs, matching the siblings' contract.
///     </para>
/// </remarks>
public interface IBatchedQuery
{
    /// <summary>Load a document by identity.</summary>
    Task<T?> Load<T>(Guid id) where T : class;

    /// <inheritdoc cref="Load{T}(Guid)" />
    Task<T?> Load<T>(string id) where T : class;

    /// <inheritdoc cref="Load{T}(Guid)" />
    Task<T?> Load<T>(int id) where T : class;

    /// <inheritdoc cref="Load{T}(Guid)" />
    Task<T?> Load<T>(long id) where T : class;

    /// <summary>
    ///     fisher#787: load a document keyed by a <see cref="DateOnly" /> in this batch, whether its id member is a raw
    ///     <c>DateOnly</c> or a strong-typed id wrapping one. Both are stored as the date, so the raw date finds either.
    /// </summary>
    /// <remarks>
    ///     A default interface member, so an implementation outside Fisher still compiles.
    /// </remarks>
    Task<T?> Load<T>(DateOnly id) where T : class
        => throw new NotSupportedException($"{GetType().FullName} does not load documents by a DateOnly id.");

    /// <summary>Load several documents by identity.</summary>
    Task<IReadOnlyList<T>> LoadMany<T>(params Guid[] ids) where T : class;

    /// <inheritdoc cref="LoadMany{T}(Guid[])" />
    Task<IReadOnlyList<T>> LoadMany<T>(params string[] ids) where T : class;

    /// <summary>Whether a document with this identity exists.</summary>
    Task<bool> CheckExists<T>(Guid id) where T : class;

    /// <inheritdoc cref="CheckExists{T}(Guid)" />
    Task<bool> CheckExists<T>(string id) where T : class;

    /// <summary>Run a LINQ query as part of the batch.</summary>
    Task<IReadOnlyList<T>> Query<T>(Func<IQuerySession, IQueryable<T>> query) where T : notnull;

    /// <summary>Run a query plan as part of the batch.</summary>
    Task<T> QueryByPlan<T>(IQueryPlan<T> plan);

    /// <summary>
    ///     Whether any event matches the tag query.
    /// </summary>
    Task<bool> EventsExist(EventTagQuery query);

    /// <summary>
    ///     Open a writable DCB boundary over the tag query.
    /// </summary>
    Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query) where T : class;

    /// <inheritdoc cref="IBatchEvents.QueryByTags" />
    Task<IReadOnlyList<JasperFx.Events.IEvent>> QueryByTags(EventTagQuery query) => Events.QueryByTags(query);

    /// <inheritdoc cref="IBatchEvents.AggregateByTags{T}" />
    Task<T?> AggregateByTags<T>(EventTagQuery query) where T : class => Events.AggregateByTags<T>(query);

    /// <summary>
    ///     The event store reads this batch can declare: stream state, stream events, and the aggregate
    ///     fetches by stream id, strong-typed id or natural key (fisher#679). Marten's <c>batch.Events</c>.
    /// </summary>
    /// <remarks>
    ///     Default-implemented so an <see cref="IBatchedQuery" /> written outside Fisher still compiles.
    /// </remarks>
    IBatchEvents Events => throw new NotSupportedException(
        $"{GetType().Name} does not implement {nameof(IBatchedQuery)}.{nameof(Events)}.");

    /// <summary>
    ///     Run everything declared so far and complete the tasks already handed out.
    /// </summary>
    Task Execute(CancellationToken token = default);
}
