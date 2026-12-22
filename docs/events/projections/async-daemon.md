# Asynchronous Projections

The async daemon runs projections in the background, off the request path.

```cs
builder.Services.AddFisher(opts =>
{
    opts.Connection("Data Source=app.db");
    opts.Projections.Snapshot<Order>(SnapshotLifecycle.Async);
    opts.Projections.Add(new SalesByCustomer(), ProjectionLifecycle.Async);
})
.ApplyAllDatabaseChangesOnStartup()
.AddAsyncDaemon(DaemonMode.Solo);
```

Or build one by hand:

```cs
var daemon = await store.BuildProjectionDaemonAsync();
await daemon.StartAllAsync();
```

::: danger
**`DaemonMode.HotCold` is refused, and it is a real limitation rather than an omission.** Hot-cold
failover means several nodes competing for a leadership lease through the database, and a Fisher store
is a file SQLite does not make safe to share across nodes. Accepting the mode and running `Solo` would
give an application the opposite of the guarantee it asked for — every node projecting at once.

The same layout reached through `Solo` is unsupported too: **one process should host the daemon for a
given file.** Two processes each running a `Solo` daemon over the same file would both apply the same
events. Fisher detects it rather than letting it pass silently. Every progression write is guarded on
the position its batch started from, so the second process's batch fails, rolls back, and stops that
shard with `ProgressionProgressOutOfOrderException`, as it would on Marten.
:::

## WAL matters here

::: warning
**WAL is what lets the daemon read while a session writes.** It is on by default; if you turn it off,
Fisher logs a warning at startup rather than refusing to run, because a non-WAL store projects
correctly — it just serialises the daemon against every writer, which presents as a *slow projection*
rather than as a misconfiguration.

The [health check](/documents/aspnetcore#health-check) is how an operator finds out the warning
mattered.
:::

## The high-water mark is simply max(seq_id)

Marten and Polecat must distinguish the highest sequence *issued* from the highest safe to *read*,
because a PostgreSQL sequence or a SQL Server IDENTITY hands out numbers outside the transaction — a
writer can hold 7 uncommitted while 8 commits ahead of it.

On SQLite, one writer per file plus `BEGIN IMMEDIATE` means a transaction's sequences fully commit
before the next writer allocates any, and a rollback returns the number. **Committed sequences are
contiguous**, so there is no separate answer to give.

::: warning
If you are extending Fisher: **do not reintroduce gap-skipping.** It would guard a state that cannot
occur.
:::

## Liveness

```cs
opts.Events.HighWaterLivenessInterval = TimeSpan.FromSeconds(5);   // 0 turns it off
```

The mark's row moves when the mark *advances*, which is a different question from whether the loop is
*running* — a quiet store advances nothing and would otherwise be indistinguishable from a dead
daemon. So the high-water agent re-stamps its row on an idle cycle, and **that is the only liveness
signal there is**.

::: warning
The extended progression `heartbeat` column does **not** answer it. JasperFx returns early for the
high-water shard, so nothing ever writes that column for that row — and a health check reading it
looks like it has a signal it does not have.
:::

::: tip
It is **throttled**, where Marten's per-tenant equivalent writes on every cycle. That difference is
SQLite's: a write takes the file's one write lock, so touching at the slow-polling interval would make
an otherwise read-only store a permanent 1 Hz writer with a WAL to checkpoint.
:::

## The batch is atomic

Each batch commits the projection's document writes **and** the progression row in one transaction.

::: danger
Splitting them lets a crash between the two either replay events already applied or skip events never
applied — permanently, and with nothing to signal it.
:::

Sessions are collected rather than merged, and each flushes its own operations into the shared
transaction, because an operation is configured against a session as its storage context and that is
what carries tenancy.

## Unknown event types

The daemon **does not** skip an event whose type it cannot resolve, and since 2.4 neither does a
[stream read](/events/querying#unknown-event-types). Silently skipping one would leave the
projection permanently wrong.

A projection or subscription that names its event types filters the daemon's page by the stored event type name,
not the `dotnet_type`, so an event written before its type moved to another namespace is still loaded, and since
2.4 it reads back as the registered type ([fisher#795](https://github.com/JasperFx/fisher/issues/795)).

```cs
opts.Projections.Errors.SkipUnknownEvents = true;   // if you really want that
```

Otherwise it throws, and the exception is classified as a shard failure without the daemon needing to
know Fisher's exception types.

## Unreadable event bodies

A body the serializer cannot read is a different problem from a type it cannot resolve — a data or
serializer fix rather than a deployment one — and it has its own policy:

```cs
opts.Projections.Errors.SkipSerializationErrors = true;
```

Fisher 2 parks the stream of an unreadable event instead, for a single-stream projection (see
[parking](#parking-a-failing-identity) below). Setting `SkipSerializationErrors` to `true` goes back to skipping.

With it on, the row is quarantined into [`fi_dead_letters`](/events/storage#dead-letters) and the
shard carries on. With it off the loader throws `JasperFx.Events.EventDeserializationFailureException`
— the shared JasperFx type itself, with no Fisher subclass — carrying the sequence, the stored event
type alias and the serializer's own exception, and the shard pauses classified `EventSerialization`
rather than `Other`.

::: warning
A **missing `IEventBinarySerializer`** is deliberately not covered by this policy. That is a
misconfiguration of the whole store rather than one unreadable row, so it is refused by name whatever
the flag says — quarantining it would turn every binary event in the store into a dead letter and bury
the one thing worth saying.
:::

## Errors and dead letters

```cs
opts.Projections.Errors.SkipApplyErrors = true;
```

A skipped poison event is quarantined into [`fi_dead_letters`](/events/storage#dead-letters) rather
than stopping the shard. Skipping is not the default in Fisher 2: it parks the failing identity (see
[below](#parking-a-failing-identity)), and setting `SkipApplyErrors` to `true` is how you ask for skipping back.
Setting it to `false` means Pause, not Park: the shard stops at the failing event. Skip, pause or park: see
[Turning it on](https://shared-libs.jasperfx.net/events/parked-identities#turning-it-on) in the JasperFx
documentation.

::: tip
The dead letter write goes on **its own connection, outside the failing batch's transaction** — that
batch is about to roll back, and a dead letter written inside it would roll back with the very failure
it is recording.
:::

Read them back:

```cs
foreach (var db in eventStore.AllDatabases())
{
    var letters = await db.QueryDeadLetterEventsAsync(…);
}
```

::: warning Behaviour change in JasperFx 2.93
With `SkipApplyErrors` on, a **permanent** `SqliteException` thrown from projection code — a missing
column, a constraint the projection's own SQL violates — used to be dead-lettered event by event. It now
**pauses the shard** with `ShardFailure.IsTransient = false`, because it would fail every following
event the same way (jasperfx#1029). Transient errors (`SQLITE_BUSY`, `SQLITE_LOCKED`, timeouts) are
retried as before, and a projection's own exceptions are still dead-lettered.
:::

## Parking a failing identity

When an async projection fails on an event, Fisher 2 parks the identity that failed and keeps going with
everything else. The batch drops that identity's events, writes a row to `fi_parked_identities` in the same
transaction as the shard's progress, and holds back every later event for it. Its document stays at the last
good state until you replay it or discard it. This is the default:

```cs
opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;          // the default in Fisher 2
opts.Projections.Errors.SerializationErrors = ProjectionErrorAction.Park;  // the default in Fisher 2

// Fisher 1's behaviour: skip the event and dead-letter it
opts.RestoreV1Defaults();
```

A projection can only park when one identity's events can be found again on their own:

- single-stream projections,
- multi-stream projections grouped with `IdentityFromStream<TEvent>()` or `IdentityFromTag<TTag>()`,
- any multi-stream projection that turns on the slice index with `Options.UseSliceIndex()`.

Everything else **pauses** instead: event projections, flat tables, composite projections, and multi-stream
projections grouped by an `Identity`/`Identities` delegate or custom grouping without the slice index. A
composite doesn't park in Fisher 2, because a parked document upstream would feed stale data to the stages after
it. The daemon logs which way each projection goes when it starts.

Replay or discard from the node that runs the shard, or from anywhere with a durable request:

```cs
await daemon.ReplayParkedIdentityAsync("Trip", null, tripId, token);
await daemon.DiscardParkedIdentityAsync("Trip", null, tripId, token);

await store.Database.RequestParkedActionAsync(new ParkedActionRequest
{
    ProjectionName = "Trip",
    Action = ParkedAction.Replay
}, token);
```

The rest (the cap, the slice index and its retention, rebuilding one identity, the command line) is shared with
Marten and Polecat and described in the
[JasperFx documentation](https://shared-libs.jasperfx.net/events/parked-identities).

What's Fisher's own:

- **The slice index is a table per projection version**, `fi_slice_index_<projection>` (`_v2` and up for later
  versions), keyed by tenant, identity and sequence. Its rows are written in the batch's transaction.
- **Parked rows and slice index rows are cleaned up with the projection**: a rebuild clears them, a rewind deletes
  the ones above the new floor, `DeleteAllTenantDataAsync` takes a tenant's, and ejecting a retired version's
  progression takes that version's.
- **Extended progression tracking** keeps the count in a `parked_count` column, so a console can see it for a
  daemon that isn't running. `AllProjectionProgress()` reads it back as `ShardState.ParkedCount`. It is counted
  from the parked rows in the same transaction that parks or unparks, so it goes back to 0 after a replay or a
  discard. <Badge type="tip" text="New in 2.4" /> The daemon's own progression writes set it too, zero included,
  and a write that carries no count leaves it alone, as in Marten and Polecat. Before 2.4 those writes only filled in
  an empty column, so a count once stored could only change through the parked rows
  ([fisher#794](https://github.com/JasperFx/fisher/issues/794)). A shard paused at the cap comes back from `AllProjectionProgress()` with a `ShardState.Failure` whose
  category is `ParkedLimitReached`, which is what the
  [parked identities health check](/diagnostics#health-checks) reports as Unhealthy.
- **The parked list shows a natural key.** When the aggregate of a single-stream projection has a
  [natural key](/events/natural-keys), `FetchParkedIdentitiesAsync` reads it from `fi_natural_key_<aggregate>`
  and sets `ParkedIdentity.NaturalKey`, matched on the stream id and, under conjoined tenancy, the tenant. So
  `projections parked` shows `ORD-1001` in its Natural Key column next to the stream id. It stays empty for an
  aggregate without a natural key, or a stream that never got one. `--identity` for a replay or a discard still
  takes the stream id. The command's flags are described under
  [Command line](https://shared-libs.jasperfx.net/events/parked-identities#command-line).
- **There is no high-water skip tracking to think about.** SQLite has one writer, so the high-water mark never
  waits on a gap.

## Projection start floors

A floor is the sequence below which a projection has no meaningful history: a continuous start begins at
`max(progress, floor)` and a rebuild replays from it. `AsyncOptions.SubscribeFromFirstRun()` pins the
high-water mark as the floor the first time the projection starts, and every later start and rebuild
honours it:

```cs
public class RecentOrders : SingleStreamProjection<OrderSummary, Guid>
{
    public RecentOrders() => Options.SubscribeFromFirstRun();
}
```

Floors live in `fi_projection_floors`, keyed by the projection's name without its version (so a version
bump inherits the floor) and a tenant. **A floor outlives a rebuild's teardown, `ResetAllDataAsync`,
`DeleteAllEventDataAsync` and a tenant wipe**, which is why it is not a column on the progression row a
rebuild deletes. An operator can set or clear one per database through `IEventDatabase`:

```cs
var database = (await ((IEventStore)store).AllDatabases()).First();
await database.SetProjectionFloorAsync("OrderSummary", null, 5_000, token); // or null to clear
```

A stored floor wins over a code-configured `SubscribeFromSequence` or `SubscribeFromTime`, which is what
lets one database be fixed without a deploy. Neither setting nor clearing reprocesses anything by itself.

### Starting a new version from the prior version's mark

`AsyncOptions.SubscribeFromPriorVersionMark(backfillName)` starts a new `Version` of a projection where the
prior version left off, at an event-range mark stored in `fi_event_range_marks`, and leaves every event up
to that mark to a backfill job of the same name. **Fisher does not run projection backfills yet**
([fisher#643](https://github.com/JasperFx/fisher/issues/643)), so nothing would ever apply those events.

That matters for an aggregate projection, because its new version writes to a new, empty table (`_2` on the
alias for Version 2). Started from the mark, it would build every document from the events after the mark
only. So the store refuses it when it is built, with an `InvalidProjectionException` naming the projection
([fisher#696](https://github.com/JasperFx/fisher/issues/696), as Marten 10 does), for:

- an async single-stream or multi-stream projection above `Version` 1 that calls
  `SubscribeFromPriorVersionMark()`, and
- a composite above `Version` 1 that calls it and projects an aggregate.

Remove `SubscribeFromPriorVersionMark()` to let the new version catch up over the whole event history, or
rebuild it. Left alone: an event projection (the documented use: a new version that works on the documents
the prior version wrote), `Version` 1 (with no prior version, the mark is the projection's own progress)
and an inline projection (the daemon never starts one).

## Rebuilds

```cs
var daemon = await store.BuildProjectionDaemonAsync();
await daemon.RebuildProjectionAsync("SalesByCustomer", token);
await daemon.RebuildProjectionAsync<Order>(token);
```

Teardown clears the projection's documents *and* its progression rows in **one transaction** — doing
one without the other replays a projection on top of rows it already wrote.

::: warning
Test a rebuild with a row the replay **cannot** recreate. A replay rewrites every row it can still
produce, so a broken teardown is invisible against live data.
:::

A full rebuild **never parks**. It runs under `opts.Projections.RebuildErrors` rather than
`Projections.Errors`, and those options pause on a failing event, so a rebuild stops where the problem is.
Its teardown also clears the projection's parked rows, because the rebuild re-folds every identity anyway.
See [What fails and what parks](https://shared-libs.jasperfx.net/events/parked-identities#what-fails-and-what-parks).

### Rebuilding one identity

When one document is wrong, rebuild just that identity instead of the whole projection:

```cs
var result = await daemon.RebuildIdentityAsync("Trip", tenantId: null, tripId, token);
```

The rebuild runs inside the shard that already runs the projection on this node, without stopping it. It is
bound to the next batch the shard builds, which re-folds the identity from nothing, with side effects
suppressed, and commits it with the shard's progression. It works for a single-stream projection and for a
multi-stream projection whose identities can be found exactly (see the list under
[Parking a failing identity](#parking-a-failing-identity)); `RebuildIdentityByScanAsync` covers the rest by
reading every event of the projection's types.

A rebuild that cannot run is refused before anything is written, with an `IdentityRebuildRefusedException`
naming the reason. Fisher adds one refusal of its own: a projection whose documents live in storage registered
through `Projections.StorageProviders` (an [EF Core](/events/projections/efcore) entity, say) is refused with
`NotSupportedByStore`, because Fisher cannot clear that storage inside the shard's batch. Rebuild those with
`RebuildProjectionAsync`. The JasperFx documentation covers the rest under
[Rebuilding one identity](https://shared-libs.jasperfx.net/events/parked-identities#rebuilding-one-identity).

### Two projections publishing one document type

Teardown clears **the whole of** every table the named projection publishes into. Two projections
that publish the same document type share one `fi_doc_*` table, so rebuilding either one deletes
**both** projections' rows — and the rebuild then replays only the projection it was asked for. The
rebuild succeeds, the rebuilt projection is correct, and the other read model is left empty.

Marten behaves the same way. Fisher warns about it at rebuild time, naming the table and the other
projections that write into it:

```
warn: Rebuilding projection LandedTally will clear 1 table(s) that another registered projection
      also publishes into: fi_doc_tally is also published by ReleasedTally. ...
```

::: danger
**Rebuilding the other projection afterwards does not fix it.** There is no operation that rebuilds
two projections together — every `RebuildProjectionAsync` overload names one — so a second rebuild
clears the shared table *again* and discards what the first one wrote. Only the projection rebuilt
last keeps its rows.

Rewind instead. `RewindSubscriptionAsync` replays a projection onto the rows that are already there
rather than clearing first:

```cs
await daemon.RewindSubscriptionAsync("ReleasedTally", token, sequenceFloor: 0);
```
:::

Sharing a published type between two projections is legal and costs nothing until somebody rebuilds,
so Fisher warns rather than refusing.

## Previewing and advancing the high-water mark

`IEventStore.PreviewHighWaterAdvanceAsync` and `AdvanceHighWaterMarkToLatestAsync` (jasperfx#1031) move a
database's mark to `max(seq_id)` through the store-agnostic interface, which is how a monitoring console
reaches them without naming Fisher. Preview first, then advance against the mark the operator was shown:

```cs
IEventStore events = store;
var database = (await events.AllDatabases()).First();

var preview = (await events.PreviewHighWaterAdvanceAsync(database, null, token)).Single();
// preview.CurrentMark, preview.CommittedCeiling, preview.MissingSequenceCount

var advance = (await events.AdvanceHighWaterMarkToLatestAsync(database, null, preview.CurrentMark, token)).Single();
// advance.Outcome: Advanced, AlreadyAtCeiling, or RefusedStaleExpectation
```

- **The comparison and the write are one `BEGIN IMMEDIATE` transaction**, so a running detector cannot
  move the mark between them. A mark that moved since the preview is refused and nothing is written.
- **The mark never moves backwards.** A mark already above `max(seq_id)` — the newest events were
  deleted — is left where it is; `Advanced.TryCorrectProgressInDatabaseAsync()` is what pulls one down.
  `Advanced.AdvanceHighWaterMarkToLatestAsync()` shares this path, so it no longer lowers a mark either.
- **A tenant is refused.** Every Fisher database keeps one mark: conjoined tenants share their file's
  sequence, and under database-per-tenant the database you pass already names the tenant.
- **`MissingSequenceCount` counts holes a delete left.** On SQLite nothing is ever in flight below
  `max(seq_id)`, so the count is usually zero.

## Reaching the running daemon

`AddAsyncDaemon()` registers a JasperFx `IProjectionCoordinator`, which is how application code gets
at the daemons the host is running. <Badge type="tip" text="New in 2.3" /> Calling it twice for the same store, from
two places in an application's setup, registers one coordinator and runs one daemon
([fisher#790](https://github.com/JasperFx/fisher/issues/790)):

```cs
var coordinator = services.GetRequiredService<IProjectionCoordinator>();

var daemon = coordinator.DaemonForMainDatabase();
await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(30));

// Under database-per-tenant, one daemon per file.
var forTenant = await coordinator.DaemonForDatabase("tenant-a");
var all = await coordinator.AllDaemonsAsync();
```

`PauseAsync()` stops every agent without disposing anything, and `ResumeAsync()` restarts them — which
is what a maintenance window or a test fixture wants:

```cs
await coordinator.PauseAsync();
// ... do the thing the daemon must not be running for ...
await coordinator.ResumeAsync();
```

::: tip
The coordinator **is** the hosted service, registered once and resolved from both places. Two
registrations would be two daemons over one file, which on SQLite is two writers contending for the
single write lock.
:::

::: tip
Pausing stops the tenant poller too. It builds and starts daemons of its own, so leaving it running
would let a tenant appearing mid-pause quietly begin projecting.
:::

::: warning
The coordinator's daemons exist only once the **host has started** — it is a hosted service. Resolving
it while the container is still being built and calling `DaemonForMainDatabase()` throws saying so.
`DaemonMode.Disabled` and `DaemonMode.ExternallyManaged` register no coordinator at all.
:::

## Resetting data under a running daemon

`Advanced.ResetAllDataAsync()` pauses a daemon this process is hosting, wipes, and resumes it.

Without that the wipe **strands the daemon**: the delete takes `fi_event_progression` out from under
agents holding their positions in memory, so they carry on from where they were, record nothing
against an event store that now starts at zero, and every later `WaitForNonStaleData` times out saying
shards have recorded no progress. Silent until something waits — which for the spec suite that
reported it ([#138](https://github.com/JasperFx/fisher/issues/138)) was the next scenario.

::: warning
Only a daemon **this process is hosting** is paused, because that is the only one the store knows
about. `DaemonMode.ExternallyManaged`, a store built with `DocumentStore.For(...)`, or a daemon in
another process all keep the hazard — pause them yourself around the wipe.
:::

::: tip
This is a deliberate divergence from Marten, which leaves its daemon alone here. The reason to take it
is that the alternative was unreachable rather than merely manual: before #138 there was no way to get
at the running daemon at all, so the caller this method overwhelmingly has — a test fixture resetting
between scenarios — could not have paused it by hand.
:::

## Catching up and waiting

```cs
await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(5));
```

Or from a query:

```cs
await session.Query<CustomerSales>().QueryForNonStaleData(TimeSpan.FromSeconds(5)).ToListAsync();
```

Non-stale means **every registered async shard** has reached the current high-water mark. A shard that
has not started yet counts as behind — it has no progression row, and a row is evidence about a shard
rather than the definition of one. So the wait blocks until it reports, and a store with no async
projections returns immediately.

::: warning
**Non-stale does not imply a post-commit listener has run.** The progression row is written *inside*
the batch's transaction, so non-stale is true the moment that commits — strictly before any listener.
Wait on the listener's own signal instead.
:::

::: warning
**Waiting without a running daemon throws `TimeoutException`.** Nothing will advance a registered
shard, so there is no honest early return; the message names the shards that have recorded nothing so
"never started" reads differently from "still catching up". A progression row for a projection that is
no longer registered is ignored rather than waited on — that is what
`DeleteProjectionProgressByShardNameAsync` is for.
:::

### Reading your own writes

The waits above are for the high-water mark, which includes every other writer's events. To read back what you
just wrote, wait for your own events instead. `session.LastAppendedPosition` says where the last commit's events
are, and `WaitForProjectionsAsync` waits for the named asynchronous projections to get that far:

```cs
await using var session = store.LightweightSession();
session.Events.StartStream(Guid.NewGuid(), new QuestStarted("Destroy the ring"));
await session.SaveChangesAsync();

var result = await store.WaitForProjectionsAsync(
    session.LastAppendedPosition!, [typeof(QuestParty)], TimeSpan.FromSeconds(5));

if (result.Reached)
{
    // read the projected documents
}
```

The result is a value, not an exception. `TimedOut` means the projection is still behind your events, and
`Shards` says how far each shard got. A paused or rebuilding projection returns right away with `Paused` or
`Rebuilding`. The wait polls `fi_event_progression`, so another process on the same file can do it too. You
can pass projection names instead of types. The position carries the database, so under database-per-tenant it
reads the right file, and `ToString()` / `EventStorePosition.Parse()` give a compact text form for a header.

## Event-emitting projections

A projection can raise events, and they are appended inside the batch's own transaction.

Two SQLite-shaped decisions in that:

- **The version comes from a read under the write lock.** A slice pre-assigns versions client-side from
  its own event count, which is only the stream's real version when the projection has seen every event
  on it. Fisher re-reads inside the batch's `BEGIN IMMEDIATE` and the optimistic guard runs there, so a
  projection raising events onto a stream another writer has moved on **fails the batch** instead of
  writing a wrong version.
- **Raised events are taggable.** They are routed through Fisher's own append operation, which is the
  only thing that supplies the sequence a [tag row](/events/dcb) is keyed by. Queuing bare per-event
  operations would silently make raised events untaggable.

::: warning
Polecat **no-ops** the equivalent members rather than throwing, so an event-raising projection there
drops its events with no signal. Fisher does not.
:::

## Multi-tenancy

Under [database-per-tenant](/configuration/multitenancy#database-per-tenant) the daemon runs one
instance per tenant database:

```cs
var all = await store.BuildProjectionDaemonsAsync();
var one = await store.BuildProjectionDaemonAsync("acme");
```

`AddAsyncDaemon()` hosts them all. N daemons over N files do not contend, which is the same property
that makes that tenancy a performance feature.

::: warning
The no-argument `BuildProjectionDaemonAsync()` projects the **default** file and says nothing about the
others.
:::

## What Fisher supplies, and what it does not

The daemon itself is JasperFx's — coordinator, subscription agents, shard tracker, throttled and
resilient loaders, roughly 10,500 lines. What Fisher supplies is the storage seam: progress reads and
writes, the high-water detector, the event loader, the projection batch, and the session and shard
plumbing. That is why a projection ports between the three stores unchanged. JasperFx's
[Event Store Abstractions](https://shared-libs.jasperfx.net/events/) page describes the shared side.
