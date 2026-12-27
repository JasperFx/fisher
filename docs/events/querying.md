# Querying Events

## Reading a stream

```cs
var events = await session.Events.FetchStreamAsync(streamId);
var events = await session.Events.FetchStreamAsync(streamId, version: 10);
var events = await session.Events.FetchStreamAsync(streamId, fromVersion: 5);
var events = await session.Events.FetchStreamAsync(streamId, timestamp: cutoff);

var state = await session.Events.FetchStreamStateAsync(streamId);
// state.Version, state.Created, state.LastTimestamp, state.AggregateType, state.IsArchived
```

## Loading one event

```cs
var @event = await session.Events.LoadAsync(eventId);
```

<Badge type="tip" text="New in 2.5" /> Under conjoined tenancy, `LoadAsync()` only finds events of the session's
tenant: loading another tenant's event by id returns `null`, as in Marten. <!-- Jeremy to review -->

## Aggregating

```cs
var order = await session.Events.AggregateStreamAsync<Order>(streamId);
var order = await session.Events.AggregateStreamAsync<Order>(streamId, version: 10);
var order = await session.Events.AggregateStreamToLastKnownAsync<Order>(streamId);
```

See [Live Aggregations](/events/projections/live-aggregates).

## Unknown event types

<Badge type="tip" text="New in 2.4" /> A stored event reads back as the event type **registered under its stored
type name** first, and only falls back to its `dotnet_type` when no registered type has that name, as in Marten
and Polecat. So an event type moved to another namespace, keeping its class name, reads back as the new type even
while the old one is still loaded. Register the type up front (`Events.AddEventType<T>()`) when the reading side may
not have appended it yet.

<Badge type="tip" text="New in 2.4" /> **An event whose type resolves to nothing fails the read** with
`JasperFx.Events.UnknownEventTypeException`, naming its `dotnet_type` and sequence: a stream read, `LoadAsync` of
one event, a raw event query (`QueryEventsAsync`, `QueryRawEvents()`) and a DCB tag read. Before 2.4 those reads
left the event out, so an aggregate folded without it
([fisher#795](https://github.com/JasperFx/fisher/issues/795)). The
[async daemon](/events/projections/async-daemon) is unchanged: it honours `SkipUnknownEvents` and otherwise throws.

A body that *will not parse* is a different matter and is never skipped by a stream read: it surfaces
as `JasperFx.Events.EventDeserializationFailureException`, carrying the sequence, the stored event
type alias and the serializer's own exception. Only the daemon can be told to skip one, through
[`SkipSerializationErrors`](/events/projections/async-daemon#unreadable-event-bodies).

## Querying event metadata

`QueryEventsAsync` pages over `fi_events` filtering on the *row's* columns:

```cs
var page = await session.Events.QueryEventsAsync(new EventQuery
{
    StreamId = streamId.ToString(),
    EventTypeNames = ["OrderPlaced"],
    TimestampFrom = cutoff,
    CorrelationId = correlationId,
    PageNumber = 1,
    PageSize = 50
});

page.Events;
page.TotalCount;
```

Two things in it are load-bearing:

::: tip
**A `StreamId` filter is parsed and re-rendered under Guid identity.** `fi_events.stream_id` holds the
lowercase canonical form and SQLite's default collation is case-sensitive, so binding a caller's
uppercase Guid string directly would match nothing — and a monitoring tool would render an existing
stream as empty.
:::

::: tip
**The three metadata filters are gated on the options that create their columns.** `correlation_id`,
`causation_id` and `user_name` do not exist unless the matching `Enable*` option is on, so an ungated
filter would be `no such column` rather than an empty result. An unavailable filter is ignored, which
is what the query shape asks for and what Polecat does.
:::

The count is a **second statement**, not `count(*) over ()` — a window function returns no row at all
for a page past the end, and "page 9 of a 3-page result" is exactly when a tool most needs the real
total.

### Filtering by tags

Two spellings, and they are alternatives rather than a combination — supplying both is an
`ArgumentException`.

`TagValues` is the lossy name/value form. Entries are **AND'd**: an event matches when it carries
every named tag at the given value, and that selection is then AND'd with every other filter, so a
tag query keeps paging and a truthful `TotalCount`.

```cs
var page = await session.Events.QueryEventsAsync(new EventQuery
{
    // Either the registered table suffix or the tag type's CLR name, case-insensitively.
    TagValues = { ["shipment"] = shipmentId.ToString(), ["CarrierCode"] = "Acme" },
    EventTypeNames = ["CargoLoaded"],
    PageSize = 50
});
```

`TagConditions` is the rich CLR-typed form, and its conditions are **OR'd**. Reach for it when the
caller holds the tag types; reach for `TagValues` when it holds only a name — an HTTP query string, a
CritterWatch console, the `event-query --tags` flag.

::: tip
**An unregistered tag name is refused, not answered empty.** "That tag type does not exist here" and
"no event carries that tag" must not read alike, or a caller with a typo concludes the events are
gone. The message lists what *is* registered.
:::

::: warning
**A string-valued tag is matched case-insensitively, and pays a scan of its tag table for it.** A Guid
or numeric tag has a canonical stored form, so the value you pass is normalised to it and the tag
table's primary key serves the lookup. A string tag's stored text is your own casing, so the
comparison carries `collate nocase` — and SQLite reaches an index only under the index's own
collation. Note also that SQLite's `NOCASE` folds ASCII only.
:::

## Querying event bodies

`QueryEventsAsync` filters on metadata. To filter on what an event *says*, name its type:

```cs
var events = await session.Events.QueryEventDataAsync<OrderPlaced>(e => e.Total > 1000m);
```

An event body is a JSON document in a TEXT column, structurally identical to a stored document, so the
same member locators apply verbatim — including the
[`strftime` wrapper](/documents/querying/linq/operators#timestamps) for a timestamp *inside* a body.

::: tip
There is no `DocumentMapping` involved, and that is not laziness. Most event types have no identity
member, and asking for a mapping would *register* the event type as a document — giving it a table in
the next migration.
:::

::: warning
A body member called `Id` is **not** the event's own `id` column. That column is the event's identity,
so resolving to it would compare against the wrong column and return rows rather than an error.
:::

The type filter uses the short `type` alias, not `dotnet_type` — short and stable where the other is
assembly-qualified and brittle across a rename.

::: warning
**This is a scan**, and honestly so: there is no index over `fi_events.data`.
[Expression indexes](/documents/indexing/indexes) are the mechanism if one ever needs to be fast, and
they would apply here unchanged.
:::

A [binary event](/events/storage#binary-event-bodies) is refused by name — `data` is null for those
rows, so the query would match nothing and report that as an answer.

### As an `IQueryable<T>`

`IReadOnlyEventStore.QueryEventData<T>()` (jasperfx#1073, JasperFx 2.94) is the same read as a
composable queryable, for a console that builds its query a clause at a time:

```cs
var reader = ((IEventStore)store).OpenReadOnlyEventStore();

var heavy = await reader.QueryEventData<OrderPlaced>()
    .Where(e => e.Total > 1000m)
    .OrderByDescending(e => e.Total)
    .Take(20)
    .ToListAsync(); // JasperFx.Events.Documents.DocumentQueryableExtensions
```

It answers every event stored as exactly `OrderPlaced`, across every stream, leaving out
[archived events](/events/archiving#reading-archived-events). The member locators and the `type` filter are
the ones above, so a same-shaped event of another type never matches. `Where`, `OrderBy`/`ThenBy` (and their descending forms), `Skip` and `Take`
translate. Anything else, including an untranslatable member, fails the query by name rather than
matching every event. Execute it with the shared async terminators (`ToListAsync`, `CountAsync`,
`AnyAsync`, `FirstOrDefaultAsync`), as for `QueryStreamStates()`. With no `OrderBy` the order is append
order (`seq_id`), which is also the tiebreak under one, so paging is stable.

The tenant rule is `QueryStreamStates()`'s. An omitted tenant falls back to the tenant the tier was
opened for, and an explicit one wins. Under database-per-tenant the read goes to that tenant's file. A
tenant on a store with no tenant dimension is a `NotSupportedException`.

## The read-only event store

```cs
await using var events = store.OpenReadOnlyEventStore();
```

::: tip
`FisherReadOnlyEventStore` **owns its session lifetime** rather than capturing one — the one divergence
from Polecat here, and it is dialect-forced. Polecat returns `QuerySession().Events` directly, and
since the interface is not `IDisposable`, nothing ever disposes that session. A Fisher session caches
its connection for its whole lifetime, so the same shape would leak a pooled connection against a
single database file on every call — to a method whose caller is a polling monitoring tool.
:::

## Explorer reads

For a monitoring console:

```cs
var streams = await eventStore.GetRecentStreamsAsync(…);
var metadata = await eventStore.GetStreamMetadataAsync(streamId);
```

These are on the `IEventStore` tooling interface, implemented **explicitly** on `DocumentStore` — so
you cast to reach them, which is the point of implementing them explicitly. See
[Diagnostics](/diagnostics).

::: tip
Rows are **materialised inside** the resilience pipeline, not streamed out of it. A retried
`SQLITE_BUSY` re-executes the whole delegate, so yielding a live reader to the caller would let a
retry resume against a connection the previous attempt had already disposed.
:::
