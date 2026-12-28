# ASP.NET Core Integration

```shell
dotnet add package Fisher.AspNetCore
```

Streaming `IResult` types, ETag handling, event stream results and a daemon health check.

## The streaming results

```cs
app.MapGet("/user/{id:guid}", (Guid id, IQuerySession session) =>
    session.Query<User>().Where(x => x.Id == id).StreamOne());

app.MapGet("/users", (IQuerySession session) =>
    session.Query<User>().Where(x => x.Internal).StreamMany());

app.MapGet("/users/page/{page:int}", (int page, IQuerySession session) =>
    session.Query<User>().OrderBy(x => x.LastName).StreamPaged(page, 20));

app.MapGet("/feed", (string? cursor, IQuerySession session) =>
    session.Query<Order>()
        .OrderByDescending(x => x.PlacedAt).ThenBy(x => x.Id)
        .StreamPagedByCursor(cursor, 20));
```

Every one of these is `new StreamX(...)`, so a handler that wants to configure a result — a different
status, no ETag — constructs it directly.

## Why they are worth more here

They exist to skip a deserialize-then-reserialize round trip. On Marten and Polecat that saves CPU
for data that already crossed a network from a database server, so it is a fraction of the total cost.
**Fisher's database is the web process**, so the round trip *is* the cost — an endpoint reading a
document and returning it goes from "parse JSON, build an object, serialize an object" to "copy
bytes".

::: tip
`StreamMany` uses Fisher's own [JSON array read](/documents/querying/query-json), which concatenates
the stored `data` columns in .NET. Polecat's equivalent reads each row as an object and serializes it
again, which throws away the saving the type exists for.
:::

The bytes are exactly what the serializer wrote. Neither sibling can promise that — `jsonb` normalises
whitespace and key order, and `nvarchar` needs an encoding decision.

## Paging

Both pagers write an envelope around the stored bytes, the same shape as Marten's and Polecat's, and
OpenAPI describes them as `PagedResult<T>` and `CursorPagedResult<T>`:

```json
{"pageNumber":3,"pageSize":25,"totalItemCount":1207,"pageCount":49,"hasNextPage":true,"hasPreviousPage":true,"items":[...]}
{"items":[...],"nextCursor":"v1:..."}
```

`StreamPaged`'s total is a second statement, not `count(*) over ()`. A window function returns no row for
a page past the end, which is exactly when a pager most needs the total. It is also sent in the
`x-total-count` header, and the cursor in `x-next-cursor`, so a client can page without parsing the body.

::: warning Fisher 2.1
Fisher 2.0's `StreamPaged` body was a bare JSON array, with the total only in `x-total-count`. Since 2.1
it is the `PagedResult<T>` envelope above. The header is still sent.
:::

## Event stream results

```cs
app.MapGet("/stream/{id:guid}", (Guid id, IQuerySession session) =>
    session.StreamEventState(id));

app.MapGet("/stream/{id:guid}/events", (Guid id, IQuerySession session) =>
    session.StreamEvents(id, fromVersion: 5));

app.MapGet("/order/{id:guid}", (Guid id, IQuerySession session) =>
    session.StreamAggregate<Order>(id));
```

::: tip
**`StreamAggregate` reads the ETag before folding.** A stream's version moves if and only if an event
was appended, so a matching `If-None-Match` answers `304` having read one row of `fi_streams` and
folded nothing. For a long stream that is the whole value.
:::

<Badge type="tip" text="New in 2.2" /> `StreamAggregate` reads the aggregate with `FetchLatest`, as Marten's does, so an
aggregate projected `Inline` (`Projections.Snapshot<T>(SnapshotLifecycle.Inline)`) is served from its snapshot document
rather than folded again from the whole stream. Anything else is folded live, as before 2.2.

### JSON casing

`StreamEventState`, `StreamEvents` and `StreamAggregate` have no stored JSON to copy, so they serialize
their body. They use the **store's serializer** (`StoreOptions.Serializer`, set with
`ConfigureSerialization`), not ASP.NET Core's `JsonOptions`, so their property names follow the same
casing as the stored JSON that `StreamOne`, `StreamMany` and `StreamPaged` send. Configure another
casing on the store and every result follows it:

```cs
var store = DocumentStore.For(opts =>
{
    opts.ConnectionString = "Data Source=app.db";

    // Every result now writes snake_case: "chart_name", "miles_sailed", "event_type_name", ...
    opts.ConfigureSerialization(casing: Casing.SnakeCase);
});
```

Marten.AspNetCore and Polecat.AspNetCore do the same.

::: warning
Before [fisher#777](https://github.com/JasperFx/fisher/issues/777), these three results wrote with
ASP.NET Core's `JsonOptions`. With the defaults that is camelCase too, so nothing changes unless the
store or the application configured a different casing, enum handling or converters. Then these
results now follow the store, as the document results always did.
:::

::: tip
`IQuerySession` gained `Events`, so an endpoint or a report taking a read session can read streams.
Marten and Polecat narrow theirs to a read-only event surface; Fisher does not, for the same reason
[`QuerySession()` is a convention rather than a guarantee](/documents/sessions).
:::

### The response types come from JasperFx <Badge type="tip" text="New in 2.5" /> {#shared-event-stream-response-types}

`StreamStateResponse` and `EventResponse` live in `JasperFx.Events.AspNetCore` now, shared with Marten and Polecat,
so an HTTP client reads the same shape whichever store is behind the endpoint. `StreamEventState` and `StreamEvents`
write the shared types, and their OpenAPI metadata names them. The JSON is unchanged, field for field and byte for
byte, and the OpenAPI schema names stay `StreamStateResponse` and `EventResponse`.

Fisher's own `Fisher.AspNetCore.StreamStateResponse` and `Fisher.AspNetCore.EventResponse` still compile, but they
are marked `[Obsolete]` and go away in Fisher 3. Code that reads a response back, a test deserializing the body for
example, should switch to the JasperFx types:

```cs
using JasperFx.Events.AspNetCore;

var state = JsonSerializer.Deserialize<StreamStateResponse>(body, options);
var events = JsonSerializer.Deserialize<EventResponse[]>(body, options);
```

A file that imports both `Fisher.AspNetCore` and `JasperFx.Events.AspNetCore` sees two types of each name while the
obsolete ones remain, and the compiler reports the name as ambiguous (CS0104). Qualify the name, or add a using
alias such as `using EventResponse = JasperFx.Events.AspNetCore.EventResponse;`.

## ETags

`StreamOne` emits an ETag and honours `If-None-Match`, returning `304` with no body. A document type with
no version (neither `UseOptimisticConcurrency()` / `IVersioned` nor `UseNumericRevisions()` /
`IRevisioned`) is served without an ETag; before Fisher 2.1 the default answered it with a `500`.

`StreamEventState`, `StreamEvents` and `StreamAggregate` take a `ContentType` (`application/json` by
default, as every other result). `StreamAggregate` takes an `IQuerySession`; Marten's takes an
`IDocumentSession`, which is an `IQuerySession` here, so code written against either signature compiles.

::: tip
It serves a [numeric-revisioned](/documents/concurrency#numeric-revisions) document from its
`revision`, not only a Guid-versioned one from `guid_version`. A revision validates a cached
representation exactly as well as a Guid version — refusing one of them left the whole revisioned half
of a store unable to emit an ETag, with a message recommending the wrong setting.

There are **two read methods where Marten widened one**, because the flavors are two physical columns
here rather than one column read at either width. `queryable.VersionSourceFor<T>()` is how a caller
asks which applies.
:::

Helpers, if you are writing your own result:

```cs
ETagHelpers.Format(guidVersion);
ETagHelpers.Format(revision);
ETagHelpers.IfNoneMatchMatches(httpContext, etag);
```

### Shared with Marten and Polecat

Since JasperFx 3.39 the entity tags, the `404` / `304` / `ETag` decision and the cursor-page envelope come from
the shared `JasperFx.Events.AspNetCore` package, which `Fisher.AspNetCore` references. `ETagHelpers` forwards to
its `HttpETags`, `StreamOne`, `StreamEventState` and `StreamAggregate` decide through `ConditionalResponses`, and
`StreamPagedByCursor` writes its page with `CursorPageEnvelope`, still sending the cursor in `x-next-cursor`. The
responses are the same as before, with two rules that are now the same in all three stores:

- **An empty entity tag never matches**, not even `If-None-Match: *`. Fisher's own results never send an empty tag,
  so this only shows in a result of your own built on `ETagHelpers`.
- **A lower-case `w/` prefix counts as weak**, as `W/` always has.

## Health check

```cs
builder.Services.AddHealthChecks()
    .AddFisherHighWaterHealthCheck(
        staleThreshold: TimeSpan.FromSeconds(30),
        minimumGap: 1);
```

A store registered with `AddFisherStore<T>()` has its own daemon, usually over its own file, so it gets
its own check:

```cs
builder.Services.AddHealthChecks()
    .AddFisherHighWaterHealthCheck()
    .AddFisherHighWaterHealthCheck<IArchiveStore>(staleThreshold: TimeSpan.FromMinutes(1));
```

::: tip
Keep `staleThreshold` comfortably above `EventStoreOptions.HighWaterLivenessInterval` (five seconds by
default), or a healthy agent reports unhealthy between two of its own touches.
:::

**This check has an argument of its own**: Fisher's daemon *warns* rather than refuses when the
journal mode is not WAL, because that misconfiguration presents as a slow projection. This is how an
operator finds out the warning mattered, and its stuck-mark message says so.

What it reads is the **poll-cycle age**, with the gap heuristic as the secondary signal.

Since JasperFx 3.39 the check is JasperFx's shared `HighWaterMarkHealthCheck`, as in Marten and Polecat, judging a
store whose daemon runs in `Solo` or `HotCold` mode. With `HighWaterLivenessInterval` above zero it judges the
poll-cycle age; with the touch turned off it judges the sequence gap. The WAL hint is still added to a stuck mark's
description.

::: warning
The extended progression `heartbeat` column is **not** an option and cannot be used for this. JasperFx
returns early for the high-water shard, so nothing ever writes it for that row — a health check
reading it looks like it has a signal it does not have.
:::

`minimumGap` defaults to 1 because the daemon is always at least one event behind a writer that has
just committed.

## Projection lag health check

::: tip New in Fisher 2.0
`AddFisherAsyncDaemonHealthCheck()` is the same check as Marten's
[`AddMartenAsyncDaemonHealthCheck`](https://martendb.io/events/projections/healthchecks.html), with the same
options ([#728](https://github.com/JasperFx/fisher/issues/728)).
:::

The high-water check above says whether the mark is moving. This one says whether the projections are keeping up
with it:

<!-- snippet: sample_fisher_async_daemon_health_check -->
<a id='snippet-sample_fisher_async_daemon_health_check'></a>
```cs
services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck(maxEventLag: 500);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.AspNetCore.Tests/async_daemon_health_check.cs#L154-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_async_daemon_health_check' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It reads each async projection's progression and the high-water mark from every database file of the store, and
reports a projection as Unhealthy when it lags the mark by `maxEventLag` events **or more**, that is when its
sequence is at or below `HighWaterMark - maxEventLag`. The default `maxEventLag` is 100. With a mark of 1000 and
`maxEventLag: 100`, a projection at 900 is Unhealthy and one at 901 is not. The description names every lagging
shard:

```txt
Unhealthy: Async projection sequence is more than 100 events behind for projection(s): Trip:All
```

It covers every shard of every `Async` projection at its registered version, so a versioned shard such as
`Trip:V2:All` is checked too. Subscriptions are not. A database-per-tenant store is checked file by file, and
because the check only reads the files, it gives the same answer in a process that does not run the daemon.

**On SQLite a lagging projection is usually a slow one rather than a dead one.** The Solo daemon shares the file's
one writer with the application, and a journal mode other than WAL serialises the two. The daemon logs a warning for
that at startup, and this check is how you find out it mattered.

To tolerate a projection that is behind but still moving, add `maxSameLagTime`. A lagging projection is then
Unhealthy only once its sequence hasn't changed for that long. The time is counted from the first check that found it
lagging at that sequence, however often the check runs in between, and starts again whenever the sequence moves or
the projection catches up:

<!-- snippet: sample_fisher_async_daemon_health_check_with_same_lag_time -->
<a id='snippet-sample_fisher_async_daemon_health_check_with_same_lag_time'></a>
```cs
services.AddHealthChecks()
    .AddFisherAsyncDaemonHealthCheck(maxEventLag: 5, maxSameLagTime: TimeSpan.FromSeconds(30));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.AspNetCore.Tests/async_daemon_health_check.cs#L213-L218' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_async_daemon_health_check_with_same_lag_time' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A store registered with `AddFisherStore<T>()` gets a check of its own, with its own settings and lag tracking:

<!-- snippet: sample_fisher_async_daemon_health_check_for_a_separate_store -->
<a id='snippet-sample_fisher_async_daemon_health_check_for_a_separate_store'></a>
```cs
// Registered as "AsyncDaemonHealthCheck:ILagStore"
services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck<ILagStore>(maxEventLag: 5);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.AspNetCore.Tests/async_daemon_health_check.cs#L247-L252' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_async_daemon_health_check_for_a_separate_store' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
This check measures each projection *against* the high-water mark, so it can't see a stopped high-water agent: the
mark freezes, the projections catch up to it, and the check reports Healthy. Run it beside
`AddFisherHighWaterHealthCheck()`.
:::

## What is not here

::: tip
MCP endpoints are deliberately not ported. That surface is moving upstream, and porting it
speculatively would mean maintaining a copy of something about to change.
:::

## Registration

Nothing to register beyond `AddFisher()`. The results take an `IQuerySession` or an `IQueryable<T>`
you already have.
