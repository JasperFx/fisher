# ProjectLatest — Include Pending Events

`ProjectLatest` folds the session's **uncommitted** events on top of the committed state, so a command
handler can see the effect of what it has just appended without saving first.

```cs
await using var session = store.LightweightSession();

session.Events.Append(orderId, new OrderLineAdded("SKU-1", 2));
session.Events.Append(orderId, new OrderLineAdded("SKU-2", 1));

// Includes both pending events
var order = await session.Events.ProjectLatest<Order>(orderId);

if (order!.LineCount > 10)
{
    session.Events.Append(orderId, new OrderFlaggedForReview());
}

await session.SaveChangesAsync();
```

## FetchLatest vs ProjectLatest

| | Reads |
| :--- | :--- |
| `FetchLatest<T>(id)` | The committed state — a stored snapshot if there is one, otherwise a fold |
| `ProjectLatest<T>(id)` | The committed state **plus** this session's pending events |

Both start from the aggregate the session already holds when there is one. See the next section.

## It folds onto the aggregate the session holds <Badge type="tip" text="New in 2.5" /> {#folds-in-place}

`ProjectLatest` does not read the committed state again when the session already has it. It folds the pending
events onto the instance the session holds:

1. For an `Inline` aggregate in an identity or dirty-tracked session, the snapshot document the session tracks.
2. Otherwise the aggregate of the write handle `FetchForWriting` returned in this session, `stream.Aggregate`.
3. Otherwise what `FetchLatest` reads: the `Inline` document, or a fold of the stream.

This is a performance optimization, and it is Marten's behaviour, which Fisher and Polecat follow
(marten#6507). The session has the committed state in hand, and reading it again would cost a query or a
replay of the stream.

The side effect: **a mutable aggregate (one with `void Apply` methods) that you hold shows the pending
events afterwards.** An immutable aggregate can't be changed, so yours keeps the committed state.

<!-- snippet: sample_project_latest_folds_onto_the_write_handle -->
<a id='snippet-sample_project_latest_folds_onto_the_write_handle'></a>
```cs
var stream = await session.Events.FetchForWriting<PunchCard>(cardId, Token);
var punchesBefore = stream.Aggregate!.Punches;

stream.AppendOne(new CardPunched());

// Folds the pending event onto stream.Aggregate rather than reading the card again
var card = await session.Events.ProjectLatest<PunchCard>(cardId, Token);

// PunchCard is mutable (void Apply), so the write handle's aggregate now shows the pending event too.
// Read anything you need from before the append first, as punchesBefore does.
card!.Punches.ShouldBe(punchesBefore + 1);
stream.Aggregate.Punches.ShouldBe(punchesBefore + 1);

await session.SaveChangesAsync(Token);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/project_latest_folds_in_place.cs#L37-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_project_latest_folds_onto_the_write_handle' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The events are still applied once. Having folded onto the instance, the session lets go of it: the write handle
is no longer kept for the next read, and a tracked `Inline` document is taken out of the identity map. So a second
`ProjectLatest`, the commit's inline projection and the
[aggregate write cache](/events/appending#caching-the-aggregate-between-fetches) all start from what is stored.

<Badge type="tip" text="New in 2.5" /> A pending `Store()` of that document stays queued, as it does in Marten, but
the inline projection's write at `SaveChangesAsync()` lands after it, so the `Store()`'s changes are not committed.

`FetchLatest` starts from the write handle too, which matters before the commit:

- **Inline**: it answers the write handle's aggregate as fetched, without the pending events.
- **Live and Async**: the first `FetchLatest` folds the events the write handle holds onto its aggregate and lets
  go of the handle. Before the commit those events are still pending, so that first read shows them, once. Every
  read after it answers the committed state.
- After `SaveChangesAsync()`, every read starts from what is stored.

Fisher keeps the write handle for the session's next read whatever `UseIdentityMapForAggregates` is set to.

## When it is the right tool

- A handler appending several events that each depend on the state after the previous one.
- A validation that must consider what this unit of work is about to write.
- Returning the resulting state from a command handler without a second round of work.

## When FetchForWriting is better

For the ordinary fetch-decide-append shape, [`FetchForWriting`](/events/appending#fetchforwriting) is
the tool — it carries the optimistic concurrency guard, and appending through the stream it hands back
keeps the version bookkeeping correct:

```cs
var stream = await session.Events.FetchForWriting<Order>(orderId);
stream.AppendOne(new OrderShipped(DateTimeOffset.UtcNow));
await session.SaveChangesAsync();
```

`ProjectLatest` is a **read**. It does not open a boundary and does not guard anything.

## ProjectLatestForCommit: the aggregate as the commit writes it {#project-latest-for-commit}

`ProjectLatest` folds the pending events as they are, before the commit has given them a version, a
timestamp or the session's metadata. `ProjectLatestForCommit` gives them those now, the same way
`SaveChangesAsync()` will, and the commit keeps what it assigned. So the aggregate it returns is the one
the commit writes: the inline snapshot, a later `FetchLatest`, and the daemon's async snapshot all agree
with it, versions, timestamps and correlation id included. It stores nothing.

<!-- snippet: sample_project_latest_for_commit -->
<a id='snippet-sample_project_latest_for_commit'></a>
```cs
var stream = await session.Events.FetchForWriting<CommitTrace>(traceId, token);
stream.AppendOne(new TraceScanned("dock"));

// The pending event gets its version, timestamp and metadata now, and the commit keeps them
var trace = await session.Events.ProjectLatestForCommit<CommitTrace>(traceId, token);

// Store the response beside the work, in the same transaction
session.Store(new TraceReceipt { Id = traceId, Version = trace!.LastVersion, At = trace.LastTimestamp });

await session.SaveChangesAsync(token);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/project_latest_samples.cs#L16-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_project_latest_for_commit' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It is for an endpoint that stores its response in the same transaction as its work (wolverine#5721), and it
follows Marten's `ProjectLatestForCommit` (marten#6149).

- **The stream's version has to be known before the commit.** Start the stream with `StartStream`, fetch it
  with `FetchForWriting`, or `Append` with an expected version. Otherwise it throws
  `InvalidOperationException` and leaves the pending events alone.
- **It takes the stream's id.** For a natural key, fetch the stream with `FetchForWritingByNaturalKey` and pass
  its `Id`.
- **The commit refuses a stream whose expected version changed after the call**, by appending with a new
  expected version or fetching it for writing again, because the aggregate it returned would no longer match.
  Call it again after the last change. Appending more events through the same stream is fine; they are just
  not covered by the call.
- **What the call does not settle**: the event sequence (`IEvent.Sequence`) is assigned at commit, and session
  metadata not set at the call (a correlation id set afterwards, say) is filled in at commit.

## Pending events are tracked per stream

Fisher tracks them in a dictionary keyed by stream identity, so several `Append` calls for one stream
in one session accumulate onto the same action rather than replacing each other.

::: warning
That is also why `FetchForWriting` reuses an already-tracked action rather than constructing a fresh
one — replacing the entry would silently drop events an earlier `Append` had queued for the same
stream.
:::

## Tenancy

A [tenant scope](/documents/multi-tenancy#writing-across-tenants) keeps its **own** pending-stream map,
because the map is keyed by stream id and two tenants may reuse one. So
`session.ForTenant("globex").Events.ProjectLatest<Order>(id)` sees globex's pending events, not
acme's.
