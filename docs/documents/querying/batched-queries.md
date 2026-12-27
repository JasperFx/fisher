# Batched Queries

```cs
var batch = session.CreateBatchQuery();

var user = batch.Load<User>(userId);
var orders = batch.Query<Order>(s => s.Query<Order>().Where(x => x.CustomerId == userId));
var exists = batch.CheckExists<Invoice>(invoiceId);

await batch.Execute();

var theUser = await user;
var theOrders = await orders;
```

Each method hands back a task that does **not** complete until `Execute` runs, matching the siblings'
contract.

Note that `Query<T>` takes a **function of the session**, not of a queryable — there is no chainable
batched queryable here, so ordering, filtering and paging are ordinary Fisher LINQ inside that lambda.

::: tip
`session.Events.CreateBatchQuery()` is the older spelling and still works, forwarding to this one. It
is where Fisher's batch was born — as the DCB read surface, before [fisher#37](https://github.com/JasperFx/fisher/issues/37)
widened it — and it named the narrowest of the batch's uses. New code should say
`session.CreateBatchQuery()`, which is also where Marten and Polecat put it.
:::

## What a batch is for here, said plainly

::: warning
**This exists for API parity, not for speed, and that is a deliberate choice rather than an unfinished
one.** In Marten and Polecat a batch earns its keep by collapsing several network round trips into
one. SQLite is embedded, so there are no round trips to collapse and Fisher gains essentially nothing
in throughput.

Do not reach for this expecting it to be faster than the same reads issued directly. It is not, and
it is not trying to be.
:::

It is here so that code written against one Critter Stack store runs unchanged against another — and
so Fisher can honestly enroll in the shared batched-query compliance tests with a real implementation
rather than a test-only shim.

The one property that does hold: **the reads run back to back against one connection with nothing
interleaved**, so a set of [DCB boundaries](/events/dcb) is established against a coherent view rather
than drifting apart as each is fetched. It is implemented without statement coalescing on purpose.

## The surface

```cs
Task<T?> Load<T>(Guid|string|int|long|DateOnly id);
Task<IReadOnlyList<T>> LoadMany<T>(params Guid[]|string[] ids);
Task<bool> CheckExists<T>(Guid|string id);
Task<IReadOnlyList<T>> Query<T>(Func<IQuerySession, IQueryable<T>> query);
Task<T> QueryByPlan<T>(IQueryPlan<T> plan);

Task<bool> EventsExist(EventTagQuery query);
Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query);

Task Execute(CancellationToken token = default);
```

The two event methods are the [DCB](/events/dcb) half, which is where a batch is most useful — several
boundaries opened against one coherent view.

### Load by a DateOnly id <Badge type="tip" text="New in 2.3" /> {#load-by-a-dateonly-id}

A document keyed by a `DateOnly`, or by a strong-typed id wrapping one, joins the batch through `Load<T>(DateOnly)`.
Both kinds of id are stored as the date, so the raw date loads either:

<!-- snippet: sample_batch_load_by_date_only -->
<a id='snippet-sample_batch_load_by_date_only'></a>
```cs
await using var query = _store.QuerySession();
var batch = query.CreateBatchQuery();

var tally = batch.Load<DailyTally>(new DateOnly(2026, 12, 21));
var missing = batch.Load<DailyTally>(new DateOnly(2026, 1, 1));

await batch.Execute(Token);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documents/batch_load_by_date_only.cs#L59-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batch_load_by_date_only' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Before 2.3 the batch had no `DateOnly` overload, so such a document was always loaded on its own
([fisher#787](https://github.com/JasperFx/fisher/issues/787)).

### `batch.Events`

The event store reads are on `batch.Events`, in the shape Marten's batch has: `FetchStream`, `FetchStreamState`,
and `FetchForWriting`, `FetchForWriting(id, expectedVersion)`, `FetchForExclusiveWriting` and `FetchLatest`, each by
stream id, strong-typed id or [natural key](/events/natural-keys#batch-queries).
<Badge type="tip" text="New in 2.5" /> `batch.Events.Load(eventId)` loads one event by its id, as
`session.Events.LoadAsync(eventId)` does, tenant filter included.

<!-- snippet: sample_batching_natural_key_fetches -->
<a id='snippet-sample_batching_natural_key_fetches'></a>
```cs
var batch = session.CreateBatchQuery();

var writing = batch.Events.FetchForWriting<Booking, BookingReference>(number);
var view = batch.Events.FetchLatest<BookingSummary, BookingReference>(other);

await batch.Execute();

var bookingStream = await writing;
var otherSummary = await view;
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/natural_key_samples.cs#L201-L213' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batching_natural_key_fetches' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Failure handling

::: tip
**A failing item neither stops the batch nor vanishes.** Every item runs, each task is completed or
faulted, and `Execute` then throws for what failed.

Both halves are load-bearing. Stopping at the first failure would leave later items' tasks
uncompleted, so a caller awaiting one *hangs* rather than seeing an error. Faulting only the item's
task would let a caller who never awaits that particular item conclude the batch succeeded.
:::

One failure rethrows as itself; several become an `AggregateException`.

## Query plans

A reusable read, shared between the batched and unbatched paths:

Derive from `QueryListPlan<T>` and write the query once:

```cs
public class OpenOrdersFor : QueryListPlan<Order>
{
    public required Guid CustomerId { get; init; }

    public override IQueryable<Order> Query(IQuerySession session) =>
        session.Query<Order>().Where(x => x.CustomerId == CustomerId && x.Open);
}
```

```cs
var orders = await session.QueryByPlanAsync(new OpenOrdersFor { CustomerId = id });
var orders = batch.QueryByPlan(new OpenOrdersFor { CustomerId = id });
```

`QueryListPlan<T>` implements both `IQueryPlan<T>` and `IBatchQueryPlan<T>` from that one method,
which keeps the batched and unbatched paths from drifting into two different queries with one name.
For anything that is not a plain LINQ query, implement either interface directly — each has a single
`Fetch` method.
