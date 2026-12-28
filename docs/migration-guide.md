# Migration Guide

Fisher's API mirrors [Marten](https://martendb.io)'s and
[Polecat](https://polecat.jasperfx.net)'s, so most code ports by changing a registration line and a
connection string. This page is about the parts that do not.

[Polecat 6 and Fisher 2: SQL Server and SQLite as First-Class Stores](https://jasperfx.net/news/polecat-6-and-fisher-2) summarizes what is new in Fisher 2. If you would like help with an upgrade, see the [JasperFx support plans](https://jasperfx.net/support-plans/).

## What's new in Fisher 2.0

Fisher 2.0 is Fisher's part of the Critter Stack's .NET 11 release, beside JasperFx 3, Weasel 10, Marten 10,
Polecat 6 and Wolverine 7.

- **Targets `net10.0` and `net11.0`.** `net9.0` is dropped. The `net11.0` build uses the .NET 11 GA packages. Fisher
  2.0's own assemblies are not compiled with runtime-async, so that ReadyToRun publishing works; 2.1 turns it back on
  (see [below](#runtime-async-on-net11-0)).
  <!-- Jeremy to review -->
- **Dependencies:** JasperFx 3.23.0, Weasel.Sqlite and Weasel.Storage 10.0.1, and on `net11.0`
  `Microsoft.Data.Sqlite` 11.0.0. The new `Fisher.Aspire.Hosting` package is the AppHost side of
  [Aspire](/configuration/aspire).
- **A failing async projection identity is parked** instead of skipping its event, with a health check that names
  what is parked and goes Unhealthy at the cap. See [parking](/events/projections/async-daemon#parking-a-failing-identity).
- **A projection-lag health check**, `AddFisherAsyncDaemonHealthCheck()`, matching Marten's
  `AddMartenAsyncDaemonHealthCheck`. See [projection lag health check](/documents/aspnetcore#projection-lag-health-check).
- **Defaults follow Marten 10**: extended progression tracking, parking and inline projection side effects are on.
  Event metadata and the document metadata columns stay opt-in, as Marten 10 decided in marten#6144.
  `RestoreV1Defaults()` puts Fisher 1's defaults back.
- **`ProjectLatestForCommit`**: the aggregate as `SaveChangesAsync()` will write it, versions, timestamps and
  metadata included. See [ProjectLatestForCommit](/events/projections/project-latest#project-latest-for-commit).
- **Reading your own writes**: `session.LastAppendedPosition` and `store.WaitForProjectionsAsync(...)`. See
  [reading your own writes](/events/projections/async-daemon#reading-your-own-writes).
- **Rewriting stored events in bulk** with `RewriteStoredEventsAsync` and `AddRewriteTransform<T>()`. See
  [rewriting](/events/rewriting#rewriting-stored-events-in-bulk).
- **`Advanced.QueryAcrossAllDatabasesAsync`** runs one query against every tenant database. See
  [querying every database](/configuration/multitenancy#querying-every-database).
- **LINQ:** `SelectMany` over a document's own collections, `Any`/`All` over primitives, computed ordering keys,
  indexes into arrays and lists, `LeftJoin` and `RightJoin`, and C# union-typed members on `net11.0`. A wave of
  fixes makes ordering, paging, `Distinct`, nulls, decimals and floats answer what LINQ to Objects answers.
- **Projections:** a new projection version gets its own table, `RebuildSingleStreamAsync` goes through a running
  daemon, and DCB boundaries see tombstones, archiving and `AssignTagWhere`.
- **Waiting for the write lock** goes through a 1 ms busy handler.
- **Natural keys at parity with Marten 10:** mapped keys (`[MappedNaturalKey<T>]`), so an async read model is
  reachable by key; `FetchForWriting(key, expectedVersion)`; `FetchManyForWriting` by key; natural key fetches on a
  batch's `Events`; and `TKey?` keys. See [natural keys](/events/natural-keys).
- **An unknown natural key starts a new stream** when you fetch it for writing, as in Marten 10 and Polecat 6. See
  [a key no stream has yet](/events/natural-keys#unknown-key).
- **The exclusive methods lock.** `FetchForExclusiveWriting`, `AppendExclusive` and `WriteExclusivelyToAggregate`
  hold the database's write lock until the commit, so a competing writer waits instead of failing. See
  [exclusive writes](/events/appending#exclusive-writes).

- **CritterWatch diagnostics** (JasperFx 3.20): a `DcbConcurrencyException` says which event and which tag moved
  the boundary, events read back can carry all their DCB tags, a tag's values can be listed by value, and
  `DescribeIndexUsageAsync` lists a document type's indexes. See [Dynamic Consistency Boundary](/events/dcb) and
  [the document tooling surface](/diagnostics#the-document-tooling-surface).
- **`IEventStore.RebuildSingleStreamAsync(Type | projection name, …)`**: the store-agnostic route to
  `Advanced.RebuildSingleStreamAsync<T>` (fisher#710), so a console can rebuild one stream's projection document on
  any store.
- **DCB tag types from projection identities**: a projection keyed by a strong-typed id makes that id a tag type
  without `RegisterTagType`, as in Marten (fisher#721). See [tag types from projection identities](/events/dcb#discovered-tag-types).
- **Storage for rebuilding a projection by identity.** The plan and queue tables, and `mode` and
  `rebuild_threshold` on the progression table, ship now so the schema change lands with the major. Nothing uses
  them yet. See [below](#storage-for-rebuilding-by-identity).

Some of this changes behaviour in an existing application. [Upgrading from Fisher 1 to Fisher 2](#upgrading-from-fisher-1-to-fisher-2)
says what, what it does to an existing database file, and how to opt out.

## Registration

```cs
// Marten
builder.Services.AddMarten(opts => opts.Connection("Host=…"));

// Polecat
builder.Services.AddPolecat(opts => opts.Connection("Server=…"));

// Fisher
builder.Services.AddFisher(opts => opts.Connection("Data Source=app.db"));
```

## Name changes

| Marten / Polecat | Fisher |
| :--- | :--- |
| `AddMarten` / `AddPolecat` | `AddFisher` |
| `IConfigureMarten` / `IConfigurePolecat` | `IConfigureFisher` |
| `ConfigureMarten` / `ConfigurePolecat` | `ConfigureFisher` |
| `AddMartenStore<T>` / `AddPolecatStore<T>` | `AddFisherStore<T>` |
| `DocumentMetadata` (the read result) | `StoredDocumentMetadata` |
| `IChangeSet.Deleted` is `IEnumerable<IDeletion>` | `IEnumerable<IDocumentDeletion>` |

::: tip
The last two are collision avoidance rather than preference. Fisher already has a `DocumentMetadata`
one namespace away doing the opposite job, and `Weasel.Storage.IDeletion` is already in scope as the
storage *operation* that deletes. In both cases the members are unchanged, so a body ports; only a
declaration naming the type has to be edited.
:::

## Schemas become prefixes

```cs
opts.DatabaseSchemaName = "reporting";   // reporting_fi_doc_order, not reporting.fi_doc_order
```

SQLite has no schemas. Nothing renders as qualified SQL, and the prefix is what isolates two logical
stores in one file.

## Marten features Fisher does not have

These are absent rather than different, so a ported file naming one will not compile. They are listed
here because **Fisher's parity work was measured against Polecat, not Marten** — a feature Marten has
and Polecat does not was invisible to that tracking, which is exactly the set below and exactly the set
a migrating Marten user hits first.

| Marten | Status on Fisher | Instead |
| :--- | :--- | :--- |
| Compiled queries — `ICompiledQuery<T>`, `ICompiledListQuery<T>`, `ICompiledQuery<TDoc,TOut>` | **Absent, and decided** — see [fisher#195](https://github.com/JasperFx/fisher/issues/195) for the measurement. | Nothing. Building the SQL is 4–11% of an ordinary Fisher query and 22.5% of the cheapest one it can run; the work is real but the absolute saving is ~2 µs. A filter-shape query plan cache would collect nearly all of it with no public API, which is the move that comes first. |
| Child-collection LINQ | **Partly landed** ([fisher#166](https://github.com/JasperFx/fisher/issues/166)). | See the [operators page](/documents/querying/linq/operators) — the shipped and missing halves are below. |

### Child collections: what ships and what does not

Querying *into* a document's own collection members works over correlated `json_each` sub-queries:

- `Contains(value)` over **scalar** element collections — strings, numbers, Guids, enums, bools.
- `Any()`, and `Any(c => …)` with a predicate over a complex element's own members, or over a scalar
  element itself (`x.Numbers.Any(n => n > 3)`, `x.Tags.Any(t => t.StartsWith("a"))`).
- `All(c => …)`, vacuously true over an absent, empty or JSON-null collection.
- `Count()` compared to a value in either operand order, the `.Count` property, an array's `.Length`,
  and `Count(c => …)`.
- Nesting — `x.Stops.Any(s => s.Cargo.Contains("fuel"))` — one alias deeper per level.
- `SelectMany(x => x.Children)` over values, enums, strings and child documents, with `Where`, ordering,
  paging, `Distinct` over values and a `Select` after it (fisher#641).

Still missing against Marten, and refused by name rather than answered wrongly:

- **Dictionary members.** `IDictionary<,>` and `IReadOnlyDictionary<,>` are excluded outright, so
  querying a dictionary member is not expressible at all.
- **Some shapes around `SelectMany` over a child collection** (fisher#641 added the operator): a second
  `SelectMany`, `Distinct` over child documents or after a result selector, ordering after a result selector
  or a `Select`, and `LastAsync` or streaming over it. See the
  [operators page](/documents/querying/linq/operators#selectmany-over-a-collection).
- **`Select` projecting a child collection.**
- A null member follows **SQL null semantics** <Badge type="tip" text="2.4" />: `x.N != 3`, `!(x.N > 3)` and a
  string method's negation leave out a row whose `x.N` is null, as Marten and Polecat do. Fisher 2.0 to 2.3
  answered a comparison as C# does; write `x.N == null || x.N != 3` for that
  ([null semantics](/documents/querying/linq/#null-semantics)).

::: tip
The one to check in ported code is the last bullet, because it compiles either way. The rest are
`BadLinqExpressionException` at the call, naming the operator — Fisher's LINQ surface refuses rather
than falling back to client-side evaluation, which is the invariant, not the size of the surface.
:::

### A note on string ordering

Marten's string-named ordering — `OrderBy(string property, StringComparer)` — exists **only on its
batched queryable**, not on `IQueryable`, so it is a narrower difference than it looks. Fisher's
batched query takes a lambda instead (`Query<T>(session => session.Query<T>().OrderBy(x => x.Name))`),
which expresses the same thing with the member checked at compile time.

## What is not here, and will not be

Unlike the list above, these are settled decisions rather than unbuilt features.

| | Why |
| :--- | :--- |
| **A message bus** | The [side-effect seam](/events/projections/side-effects) exists; delivery is a bus integration's job here as on both siblings. |
| **Table partitioning** | SQLite has no partition functions or schemes. So `PartitionOn`, `MultiTenantedWithPartitioning`, `SoftDeletedWithPartitioning*` and `DoNotPartition` have nothing to mean. |
| **Row-level security** | `UseRowLevelSecurity` / `DisableRowLevelSecurity` are PostgreSQL policies. SQLite has no such concept; isolate with [database-per-tenant](/configuration/multitenancy#database-per-tenant), which is a file per tenant. |
| **GIN indexes over the JSON body** | `GinIndexJsonData` and its member form are PostgreSQL's. SQLite indexes an [expression](/documents/indexing/indexes) instead, which is cheaper and needs no column. |
| **`UniqueIndexType` / `TenancyScope` / `IsConcurrent` / index sort order and casing** | Every one of them describes a *computed column* and a PostgreSQL index. A Fisher index is an expression index and a duplicated field is a `VIRTUAL` generated column that cannot drift, so there is nothing for `Computed` vs `DuplicatedField` to choose between, no direction worth naming, and no casing to apply — SQLite's default collation is case-sensitive and the [string operators](/documents/querying/linq/strings) are ordinal to match. |
| **`PropertySearching`, `DdlTemplate`, `StructuralTyped`, per-type `DatabaseSchemaName`** | Not SQLite concepts. `DatabaseSchemaName` is store-wide here and folds into the table prefix. |
| **`UseIdentityKey`** | A database-assigned identity would need the write path to read the id back rather than assign it client-side. [`IdStrategy`](/documents/identity#supplying-the-identity-strategy) is the seam for a custom strategy; a database-assigned one is a different write path. |
| **`DaemonMode.HotCold`** | Leader election across nodes means several processes sharing one file. |
| **Newtonsoft.Json** | System.Text.Json only. |
| **A binary event serializer** | The [seam exists](/events/storage#binary-event-bodies); choosing an encoding is your decision. |

## Behaviour that differs

These are the ones that compile and then behave differently, so they are worth checking in ported code.

### The exclusive methods lock the file, not the stream

::: warning
`AppendExclusive`, `FetchForExclusiveWriting` and `WriteExclusivelyToAggregate` wait their turn, as on Marten and
Polecat, but the lock they hold is SQLite's write lock on the **whole database file**. While one session holds it,
every other writer on the file waits, whatever stream it writes to. Readers carry on under WAL.

Code that holds a session open between the fetch and `SaveChangesAsync`, for an HTTP call or a slow computation,
holds up every writer in the process for that long. Keep the window short.
:::

See [exclusive writes](/events/appending#exclusive-writes).

### `Include()` is an extension method, not a builder

Fisher [includes related documents](/documents/querying/linq/includes), and covers the same three
plan kinds Marten does — a callback or `IList`, a dictionary keyed by the related identity, and a
dictionary of lists grouped by a mapping member — in both join directions, with an optional filter on
each. What differs is the call shape, so **a ported line needs editing even though the feature is
there**:

```cs
// Marten
query.Include<Boat>(boats).On(x => x.BoatId);
query.Include<Catch>(x => x.Id, catches).On(x => x.Id, c => c.AnglerId);

// Fisher
query.Include(x => x.BoatId, boats);
query.Include(x => x.Id, (Catch c) => c.AnglerId, catches);
```

There is no `IMartenQueryable`-equivalent interface to hang members off, so there is no fluent
`.On(…)` builder; the id source, the optional id mapping and the destination are all arguments of one
extension method. The filter is a trailing optional argument rather than a separate overload.

Two behavioural differences to plan for. Fisher resolves an include with a **second statement** rather
than Marten's temp-table join, because an embedded store has no round trip to amortise — so the reads
are not atomic with each other unless you wrap them in a transaction. And an `Include` combined with a
`Select`, a `GroupBy`, a join, or a terminal that returns no documents is **refused by name** rather
than silently leaving the destination empty.

### Full-text search is FTS5, and relevance is `OrderByRelevance()`

Fisher has [full-text search](/documents/querying/linq/full-text) over SQLite's FTS5, with all six of
Marten's operators — `Search`, `PlainTextSearch`, `PhraseSearch`, `WebStyleSearch`, `PrefixSearch`
and `NgramSearch` — plus `[FullTextIndex]` and `Schema.For<T>().FullTextIndex(...)`. Four things
differ from Marten, and all but the third are what a ported line needs edited for:

- **No `regConfig` argument.** Marten's overloads take a PostgreSQL text-search configuration name;
  FTS5 has no equivalent, and its nearest relative — the tokenizer — is fixed on the *index* rather
  than chosen per query. So the second argument is gone and
  `FullTextIndex(FullTextTokenizer.Porter, …)` is where the choice is made.
- **One index per document type.** Marten permits several and carries
  `AmbiguousFullTextIndexException` for a search that cannot tell which one it meant; here a search
  operator names no index, so with one there is nothing to disambiguate. A second declaration is
  refused — put every searchable member in the one.
- **`NgramSearch` needs a `Trigram` index and the word operators refuse one.** Marten reaches ngram
  search through a separate index type and has the same requirement; what is different is that Fisher
  refuses the mismatch by name in both directions rather than returning nothing.
- **Relevance is `OrderByRelevance()`, not `OrderByTextRank(term, function)`.** FTS5's `bm25()`
  reads its match from the query's own `MATCH`, so Fisher's ordering repeats neither the term nor the
  search function. Column weights are a query argument (`OrderByRelevance(10.0, 1.0)`, in index
  declaration order) rather than Marten's `WeightedFullTextIndex` at declaration time, and
  `OrderByNgramRank` has no counterpart because `bm25()` ranks a `Trigram` index like any other.
  `Snippet()` and `Highlight(column)` project FTS5's `snippet()` and `highlight()` inside a `Select`.
  See [Full-Text Search](/documents/querying/linq/full-text).

The index itself is an external-content FTS5 table kept in step by database triggers, so it survives
writes that never went through Fisher — and it is created and populated by the ordinary schema
migration, including on a store that already holds documents.

### Vector search shares the contracts, not the index

Fisher has [vector search](/documents/querying/vector-search),
[vector projections](/events/projections/vector) and [hybrid search](/documents/querying/hybrid-search)
on [Marten.PgVector](https://martendb.io/documents/pgvector)'s API shape, and the types a ported line
names — `IEmbeddingProvider`, `DistanceFunction`, `VectorMatch<T>` — are the store-neutral ones in
`JasperFx.Events.Vectors` that all three stores share. What a port has to edit:

- **No `UsePgVector()`, and no HNSW index.** Marten.PgVector's
  `opts.VectorIndex<T>(x => x.Embedding, dimensions, distance, m, efConstruction)` declares an HNSW
  index that schema migrations track, and one index serves one metric. Fisher deliberately has none:
  `Schema.For<T>().VectorIndex(x => x.Embedding, dimensions)` or `[VectorIndex(dimensions)]` declares
  the member, and the search is brute force — every row's distance computed in full — so `m` and
  `efConstruction` have nowhere to go, and one declaration serves whichever metric a call names. See
  [why there is no side table](/documents/querying/vector-search#how-it-works-and-why-there-is-no-side-table).
- **The embedding provider is already shared, from Marten 9.36.** Marten.PgVector's projection and
  search run on `JasperFx.Events.Vectors.IEmbeddingProvider`, which returns `ReadOnlyMemory<float>[]`,
  so a provider written against it ports unchanged. Older Marten.PgVector had its own
  `IEmbeddingProvider` returning `Pgvector.Vector[]`; it survives only as an `[Obsolete]` compatibility
  type, and a provider still implementing it needs its return type changed, because Fisher takes only
  the shared contract.
- **`VectorProjection<TDoc, TId>` writes a document, not a table.** The document implements
  `IVectorized<TId>` and declares its own vector index, and it is searched with `VectorSearchAsync`
  like any other — there is no `VectorProjectionSearchAsync`. `TId` is any identity Fisher stores,
  where Marten's is `Guid` only.
- **A delete always takes an id selector.** Marten.PgVector's `Delete<TEvent>()` falls back to the
  stream id when no selector is given; `map.Delete<TEvent>(e => …)` here has no such overload, so a
  line relying on that default gains `e => e.StreamId`.
- **Selectors take the event envelope.** Marten.PgVector's `Map` and `Delete` selectors receive the
  event's data (`e => e.Text`); Fisher's receive `IEvent<TEvent>` (`e => e.Data.Text`), so the
  stream id and metadata are in reach without a second overload.
- **Register it `Async`.** Nothing refuses `Inline`, but an inline projection would hold SQLite's one
  write lock across the model call. The embedding commits in the daemon's batch transaction, not on a
  connection of its own.

[Hybrid search](/documents/querying/hybrid-search) needs both a full-text and a vector index on the
type, and refuses a type with only one rather than degrading to the leg it has.

### String searching is ordinal and case-sensitive

Fisher uses `instr`/`substr` rather than `LIKE`, because SQLite's `LIKE` is case-**insensitive** for
ASCII while `=` is case-**sensitive** — a LIKE-based `Contains` would contradict `==` in the same
`Where` clause. See [Searching on String Fields](/documents/querying/linq/strings).

### Timestamp equality is normalised

A document's `DateTimeOffset` member is compared through SQLite's date parser, folding the offset into
UTC at millisecond precision. Two spellings of one instant compare equal — which costs sub-millisecond
discrimination on `==`, as it does on the siblings.

### Numeric revisions follow Marten, not Polecat

::: warning
The guard requires the supplied revision to be **strictly greater** than the stored one. Polecat
diverged to an equality rule; ported Polecat code that re-stores an instance carrying its current
revision gets a `ConcurrencyException` here.
:::

See [Optimistic Concurrency](/documents/concurrency#numeric-revisions).

### Batched queries are not a performance feature

They exist for API parity. SQLite is embedded, so there are no round trips to collapse. The ordering
property still holds. See [Batched Queries](/documents/querying/batched-queries).

### `QueryForNonStaleData` waits for the whole store

Where Polecat waits for the projections feeding the queried type. Stricter, not weaker.

### An event-raising projection actually raises events

::: warning
Polecat **no-ops** the three members involved, so an event-raising projection there drops its events
with no signal. Fisher appends them, inside the batch's transaction, with the optimistic guard.
:::

### `MaybeArchived()` lives in `Fisher.Events.Archiving`

[Archived events](/events/archiving#reading-archived-events) are left out of event reads unless a
predicate opts in, as on Marten, and `MaybeArchived()` and `x.IsArchived` work the same way.
`LoadAsync(eventId)` returns an archived event here and on Marten, where Polecat's leaves it out. One read
differs from Marten: `FetchForWriting` always folds the stream here and on Polecat, so an archived stream's
aggregate is null even for an Inline aggregate, where Marten can hand back the stored document.

### Inner-side join predicates are applied

::: warning
Polecat silently drops the inner query's own predicates, so
`GroupJoin(session.Query<Catch>().Where(...))` there returns rows the caller excluded. Fisher applies
them — which means a ported query may return **fewer** rows here, correctly.
:::

## Things that are cheaper here

Worth revisiting when you port, because the workaround you carried may no longer be needed:

- **[Duplicated fields](/documents/indexing/duplicated-fields)** are generated columns — no backfill
  when added to a populated table, and a [patch](/documents/partial-updates-patching) has nothing to
  refresh.
- **[Indexes](/documents/indexing/indexes)** are expression indexes — no computed column, no
  `JSON_VALUE` index.
- **[Patching](/documents/partial-updates-patching)** needs no server-side function installed.
- **[JSON reads](/documents/querying/query-json)** are byte-exact and save the whole round trip rather
  than a fraction of it.
- **[Joins](/documents/querying/linq/joins)** are plain SQL and there is no round trip they are
  competing against.
- **[Database-per-tenant](/configuration/multitenancy#database-per-tenant)** is a file per tenant, and
  it buys **concurrency** as well as isolation.

## Things to plan for

- **One writer per file.** If several processes or many concurrent writers need the same data, either
  split across files or use Marten or Polecat.
- **[Transaction participants](/documents/transaction-participants)** and
  [`QueueSqlCommand`](/documents/querying/raw-sql) stop being conveniences and become the way you write
  your own tables alongside Fisher's without contending with yourself.
- **[WAL](/configuration/sqlite#wal)** must stay on if you run the async daemon.
- **[Guid casing](/documents/identity#guids-are-lowercase-canonical-text)** matters in any SQL you
  write by hand.

## Testing against Fisher, deploying elsewhere

An integration suite with no server at all is an appealing idea, and it is a **narrow** one. Read the
scope before adopting it.

::: danger
**Fisher is not a test double for Marten or Polecat.** The section above is a list of behaviours that
compile and then differ — which is the exact failure mode of a stand-in: the suite compiles, goes
green, and production behaves another way.

Several of those divergences fall squarely in the territory integration tests exist to cover.
Concurrency under contention differs (the exclusive methods lock the whole file, not one stream), the
numeric-revision guard differs from Polecat's, `QueryForNonStaleData` is stricter here — so a real
staleness race in the deployed store can stay hidden — and both ordinal string comparison and
inner-side join predicates change which rows come back.
:::

What a suite on Fisher **can** honestly cover for an application deployed elsewhere: wiring,
registration, projection shape, and that your handlers and endpoints hold together. What it **cannot**
cover: concurrency, ordering, collation, and staleness semantics. Those have to be tested against the
store you deploy on, and the hard part is that knowing in advance which of your tests are sensitive to
them is not obvious.

Fisher's own positioning is **SQLite in production** — edge, embedded, desktop, single-node. That is
where it is a first-class answer rather than a compromise.

See [Integration Testing](/testing/integration).

## Upgrading from Fisher 1 to Fisher 2

Fisher 2.0 is the Fisher half of the Critter Stack's .NET 11 release train: JasperFx 3, Weasel 10.0,
Marten 10.0, Polecat 6.0, Fisher 2.0 and Wolverine 7.0 move together. Each entry below says what changes,
what it does to an existing database file, and how to opt out.
[The last entry](#what-a-fisher-1-file-gains-on-its-first-migration) lists every table and column a Fisher 1 file
gains.

### Target frameworks: `net10.0` and `net11.0`

Fisher, `Fisher.AspNetCore`, `Fisher.EntityFrameworkCore` and the new `Fisher.Aspire.Hosting` now target `net10.0;net11.0`. **`net9.0` is
dropped**, so an application still on .NET 9 stays on Fisher 1.x. Nothing about the on-disk format depends
on the target framework.

JasperFx 3's `net11.0` build depends on the .NET 11 `Microsoft.Extensions.*` packages, so an application
targeting `net11.0` has to reference the matching 11.x hosting and dependency-injection packages, or
restore fails with `NU1605`.

<!-- Jeremy to review -->
Fisher's `net11.0` build uses the .NET 11 GA packages (11.0.0): `Microsoft.Data.Sqlite`, the
`Microsoft.Extensions.*` hosting and dependency-injection packages, and for `Fisher.EntityFrameworkCore`,
`Microsoft.EntityFrameworkCore.Relational`. The `net10.0` build uses the 10.x versions:
`Microsoft.Data.Sqlite` 10.0.15 (Fisher 1.29 had 10.0.9) and EF Core 10.0.0. No .NET 11 preview or release
candidate is left in Fisher's dependencies.

<!-- Jeremy to review -->
**`Fisher.EntityFrameworkCore` moves from EF Core 9 to EF Core 10 on `net10.0`.** Fisher 1 referenced EF Core
9.0.14 on both of its targets, `net10.0` included. Fisher 2 references EF Core 10.0.0 on `net10.0` and 11.0.0 on
`net11.0`, so a `net10.0` application that references EF Core 9 packages itself, such as a provider or
`Microsoft.EntityFrameworkCore.Design`, moves them to 10.x with the upgrade. An application on `net11.0` moves
to EF Core 11.

Test projects move with the stack: xunit.v3 4.x on Microsoft Testing Platform 2 (Fisher's own suite did,
which is why the old "stay on MTP 1.x" note is gone).

### Runtime-async on `net11.0` {#runtime-async-on-net11-0}

**From 2.1**, the `net11.0` packages of Fisher are compiled with the C# compiler's **runtime-async** feature, so
Fisher's async methods run as runtime-async methods on .NET 11 instead of compiler-built state machines. Nothing
changes on `net10.0`, and nothing in Fisher's API depends on it either way.

**Fisher 2.0** shipped without it. The 2.0 prereleases from 2.0.0-alpha.2 through 2.0.0-rc.5 had it (fisher#550), but
crossgen2 (ReadyToRun) crashed on some runtime-async code
([dotnet/runtime#137734](https://github.com/dotnet/runtime/issues/137734)), so JasperFx
([jasperfx#1338](https://github.com/JasperFx/jasperfx/issues/1338)), Marten
([marten#6222](https://github.com/JasperFx/marten/issues/6222)) and Fisher turned it off for the .NET 11 release. For
2.1 each store decides on its own ReadyToRun result ([#727](https://github.com/JasperFx/fisher/issues/727)): a
`net11.0` application referencing Fisher, Fisher.AspNetCore and Fisher.EntityFrameworkCore publishes with
`PublishReadyToRun=true`, crossgen2 compiles every one of them, and the application runs. Fisher's CI publishes that
application on every change (the `ready-to-run` job), so a crossgen2 that rejects a Fisher assembly fails Fisher's
build rather than yours.

If a future SDK's crossgen2 does reject one, your publish fails with an error that names a method in it. Leave that
one assembly out of ReadyToRun compilation; it is still JIT compiled at runtime and works as before:

```xml
<ItemGroup>
  <!-- Leave one assembly out of ReadyToRun if crossgen2 fails on it -->
  <PublishReadyToRunExclude Include="Fisher.dll" />
</ItemGroup>
```

There is nothing to migrate and no table or column is involved. To build Fisher from source without runtime-async,
pass `-p:FisherRuntimeAsync=false` and clean `bin/` and `obj/` first, since changing the switch does not trigger a
recompile. It only affects the `net11.0` build, because the .NET 10 runtime cannot load runtime-async code. The
setting governs only the assemblies it compiles; your own projects decide for themselves.

### JasperFx 3 and Weasel 10

<!-- Jeremy to review -->
Fisher 2 requires JasperFx 3.23.0 and Weasel.Sqlite / Weasel.Storage 10.0.1. An
application referencing either directly has to move them together; mixing a 2.x JasperFx with Fisher 2 does not
restore. Weasel.Sqlite 10 depends on `Microsoft.Data.Sqlite` 10.0.15 on `net10.0` and 11.0.0 on `net11.0`, the same
versions Fisher uses, so the two never pull different SQLite providers into one application. JasperFx's own
[migration guide](https://shared-libs.jasperfx.net/migration-guide) lists every 3.x change.

Two things in JasperFx 3.12 can show up in an application:

- **A natural key has to be an `int`, `long` or `string`**, or a strong-typed identifier wrapping one. Anything
  else, a `Guid` included, is now refused when the projection is registered, with an
  `InvalidProjectionException` naming the aggregate and the member. Fisher 1 accepted a `Guid` key and stored it
  as text. Use the key's string form, or wrap it in a strong-typed identifier over a `string`.
- **A failed rebuild of a composite projection throws.** It used to return normally with the composite's shard
  paused or stopped.

### JasperFx 3.9.0: culture-independent names, and bare `case` labels in `Evolve()`

JasperFx 3.9.0 stops lowercasing names with the machine's culture ([details](https://shared-libs.jasperfx.net/migration-guide#key-changes-in-3-9-0)).
Nothing changes for Fisher: its event type names, tag table names and duplicated-field columns come from Fisher's
own snake casing, which never depended on the culture. Separately, `Evolve()` methods may now use bare `case Foo:`
labels, and the source generator bundled in the Fisher package picks them up.

### The native SQLite build

**No change of provider.** Fisher stays on the `SQLitePCLRaw.bundle_e_sqlite3` 3.0.x bundle that
`Microsoft.Data.Sqlite` brings (3.0.5, the version Microsoft.Data.Sqlite 11 also depends on). It does not
switch to SQLite3MC and does not cap `Microsoft.Data.Sqlite`. Fisher needs SQLite 3.44 or newer for the
json1 functions, and its tests assert that floor against the bundle in use.

An application that wants encryption at rest references `SQLite3MC.PCLRaw.provider` itself, which is built
on the same SQLitePCLRaw 3.0.x line. See [SQLite configuration](/configuration/sqlite#the-native-sqlite-build).
There is no schema effect.

### Event-store defaults: `GateSideEffectsBehindPriorVersion`

jasperfx#1075 turns `GateSideEffectsBehindPriorVersion` **on by default for every event store** in
JasperFx 3.0, Fisher included. Fisher does not set it itself, so the default arrives with the JasperFx
bump.

**What it does.** It matters only when you raise a projection's `Version` (a blue/green or rolling deploy of
a changed projection). The new version replays the event store to build its own documents, in its own table
(see [a new projection version gets its own table](#a-new-projection-version-gets-its-own-table)). With the gate on, it
does that with **side effects suppressed** up to where the previous version's progression stopped, and
publishes messages and raises events only for events the previous version never processed. In Fisher 1 the
new version re-published everything it replayed, so every message the old version had already sent went out a
second time.

**Effect on an existing database: none.** No table or column changes. The gate reads the previous
version's row in `fi_event_progression`, which the version-qualified shard name (`Quest:V2:All` beside
`Quest:V1:All`) already keeps apart. A projection whose `Version` never changes, or that starts from the
present, behaves exactly as before.

**Opting out** is per projection, on the projection:

```cs
public class QuestProjection : SingleStreamProjection<Quest, Guid>
{
    public QuestProjection()
    {
        Version = 2;

        // Fisher 1's behaviour: re-publish side effects over the whole replay.
        GateSideEffectsBehindPriorVersion = false;
    }
}
```

`side_effect_gate_behind_prior_version` in Fisher's own suite runs both cases against a real file and the
real daemon. `RestoreV1Defaults()` (below) turns the gate off for every registered projection at once.

### DCB boundaries see tombstones, archiving and `AssignTagWhere`

Landed in fisher#635, the port of marten#6035 and marten#6078. A boundary from `FetchForWritingByTags` now
fails its commit with `DcbConcurrencyException` when, after it read, a tombstone, an archive or un-archive,
an `AssignTagWhere`, or a compaction changed the events it read. In Fisher 1 those went through, because the
check only looked for events appended after the boundary's last sequence. See
[Dynamic Consistency Boundary](/events/dcb#writing-against-a-boundary).

<!-- Jeremy to review -->
**Effect on an existing file.** A store with a tag type gets two new tables, `fi_dcb_tag_version` and
`fi_dcb_tag_version_sequence`. That includes a tag type discovered from a projection's strong-typed identity,
which `Events.AutoDiscoverTagTypes` does by default in Fisher 2 (see the
[defaults table](#store-defaults-that-follow-marten-10-and-restorev1defaults)), so a store that never called
`RegisterTagType` gets them too when an aggregate projection has a strong-typed id. Under `AutoCreate.All` or `CreateOrUpdate` they are
created the first time the store touches the event tables. Under `AutoCreate.None`, apply the migration
first, or the first `FetchForWritingByTags` fails with `no such table`. Nothing is back-filled: a tag with
no row reads as version 0, and Fisher checks that the events a boundary read are still there whenever one
of its tags has no row.

### A new projection version gets its own table

Landed in fisher#638, matching Marten. An aggregation projection (single or multi stream) with `Version`
above 1 now writes its documents to a table with the version on the end: `fi_doc_quest_2` for version 2 of a
projection of `Quest`. Version 1 keeps `fi_doc_quest`. The members of a composite projection take the
composite's `Version`, so bumping the composite gives every member new progression rows and new tables. The
exception, from Fisher 2.1, is a single-stage composite that
[keeps its unchanged members](/events/projections/composite#keeping-members-that-didn-t-change): its members keep
their own versions.

In Fisher 1 the new version wrote into the old version's table. An aggregation loaded the document the old
version had built and applied every event to it again, so a projection that counted events ended up with
double the count. A composite bump was worse: the members kept their own version, reused the old progression
rows, and the composite stopped with `ProgressionProgressOutOfOrderException`.

**Effect on an existing file.** A projection that has `Version` above 1 reads and writes a new, empty table
after the upgrade. Its progression row (`Quest:V2:All`) is already where Fisher 1 left it, so the daemon
will not fill the new table on its own: rebuild the projection (`RebuildProjectionAsync`) once after the
upgrade. The old table stays where it is with its data; drop it yourself once nothing reads it. Under `AutoCreate.None`, apply the migration first to create the new table. Code that reads the table by
name in raw SQL needs the new name. Projections at version 1, and documents that no projection writes, keep
their tables.

Because the new table starts empty and Fisher runs no projection backfills (fisher#643), an async single-stream or
multi-stream projection above `Version` 1 that calls `Options.SubscribeFromPriorVersionMark()`, or a composite above
`Version` 1 that calls it and projects an aggregate, is refused with an `InvalidProjectionException` when the store is
built (fisher#696, as Marten 10). The method is new in JasperFx 3.7, so only an application that adopted it on a 2.0
preview meets this. Remove the call so the new version catches up over the whole history. See
[starting a new version from the prior version's mark](/events/projections/async-daemon#starting-a-new-version-from-the-prior-version-s-mark).

### Store defaults that follow Marten 10, and `RestoreV1Defaults()`

Fisher 2.0 takes the default changes Marten 10 made in marten#5812 wherever Fisher has the same option
(fisher#621), and the review Marten 10 made of them before release in marten#6144 (fisher#682). That review put
event metadata and the document metadata columns back to opt-in, so they are not in the table below.
`StoreOptions.RestoreV1Defaults()` puts every change back, so call it first if you want Fisher 1's behaviour
and add your own settings after it:

```cs
var store = DocumentStore.For(opts =>
{
    opts.ConnectionString = connectionString;
    opts.RestoreV1Defaults();

    // then anything you want on, for example
    opts.Events.EnableExtendedProgressionTracking = true;
});
```

<!-- Jeremy to review -->
::: danger Inline projections now run their side effects
**`Events.EnableSideEffectsOnInlineProjections` is on by default. An application whose inline projections
publish messages or raise events starts doing so on upgrade, inside `SaveChangesAsync`.** In Fisher 1
those side effects were dropped for inline projections. Messages go to `Events.MessageOutbox`, which drops
them unless you configured one. Before you upgrade, check every inline projection that publishes a
message or raises an event, and set `opts.Events.EnableSideEffectsOnInlineProjections = false` (or call
`RestoreV1Defaults()`) to keep Fisher 1's behaviour. When the store is built, Fisher logs a warning naming
each inline projection that overrides `RaiseSideEffects()` (fisher#682), so the projections this affects show
up in your own log. The warning needs the host's logger factory, so it comes from a store registered with
`AddFisher` and not from one built with `DocumentStore.For(...)`. Side effects run inside every `SaveChangesAsync()` that touches the projection, in its
transaction, which is their cost. Their value for CritterWatch is that a side-effect message carries the
triggering event's correlation id.
:::

| Setting | Fisher 1 | Fisher 2 | Effect on an existing file | Restored by `RestoreV1Defaults()` |
| :--- | :--- | :--- | :--- | :--- |
| `Events.EnableExtendedProgressionTracking` (fisher#664, marten#5763) | off | **on** | Adds the extended columns to `fi_event_progression` (also created whatever the flag says, see below). The daemon writes `heartbeat`, `agent_status`, `pause_reason`, `running_on_node`, the `failure_*` columns and `parked_count`. | yes, the flag; the columns stay |
| `Events.EnableSideEffectsOnInlineProjections` | off | **on** | None on the file. See the warning above. | yes |
| The `fisher.events.appended` counter | after `OpenTelemetry.TrackEventCounters()` | **on** | None. With nothing listening it costs one check per commit. | yes |
| System.Text.Json `AllowOutOfOrderMetadataProperties` on Fisher's `Serializer` | `false` | **`true`** | None. Reads accept `$type` anywhere in the object. | yes, applied when the store is built |
| `GateSideEffectsBehindPriorVersion` (JasperFx 3.0, above) | off | **on** | None. | yes, on every registered projection, applied when the store is built |
| `Projections.Errors.ApplyErrors` and `SerializationErrors` ([parking](/events/projections/async-daemon#parking-a-failing-identity), [JasperFx docs](https://shared-libs.jasperfx.net/events/parked-identities), fisher#652) | skip the event and dead-letter it | **park the failing identity, or pause the shard where the projection can't park** | Adds `fi_parked_identities`, and `parked_count` to the progression table. An event projection, a flat table, a composite or a multi-stream projection grouped by a delegate now **pauses** on a bad event instead of skipping it. | yes |
| `Events.AutoDiscoverTagTypes` ([DCB](/events/dcb#discovered-tag-types), fisher#721, jasperfx#1349) | off: only `RegisterTagType` made a tag type | **on: each aggregate projection's strong-typed identity is a tag type too** | Adds an empty `fi_event_tag_<suffix>` table per discovered tag type. A tag of that type, refused on append in Fisher 1, is now stored. | yes |
| A projection batch that fails transiently, such as `SQLITE_BUSY` ([JasperFx 3.11.0](https://shared-libs.jasperfx.net/migration-guide#key-changes-in-3-11-0), jasperfx#1256) | the shard pauses, or under skip goes round again without limit when several identities fail at once | **the daemon builds the batch again through the store's Polly pipeline (five retries by default), under every error policy; when the retries run out, the shard pauses with `ShardFailure.IsTransient` true** | None. A transient failure never parks or skips anything. | no. `ConfigurePolly` changes the retries, for every command Fisher runs |

**The new columns are an ordinary migration.** Under `AutoCreate.All` or `CreateOrUpdate`, Fisher adds them
to existing tables the first time the store touches them. Under `AutoCreate.None`, apply the migration
first (`ApplyAllConfiguredChangesToDatabaseAsync`, `db-apply` or the generated DDL). Otherwise the first
write fails with `table … has no column named correlation_id`. Adding a column does not rewrite the table.

**The cheap event-store columns are created whatever the flags say** (fisher#664, following marten#5765).
`fi_events` always gets `correlation_id`, `causation_id`, `headers` and `user_name`, and
`fi_event_progression` always gets the extended tracking columns. The flags only decide whether Fisher writes
and reads them. When the flags decided the schema, two stores over one file with different settings dropped
each other's columns every time either one migrated. `RestoreV1Defaults()` puts the flags back, not the old
table shape, so a Fisher 1 file gains these columns on its first migration either way. Every column is
nullable, so it's a plain `ALTER TABLE ADD COLUMN`. Under `AutoCreate.None`, apply the migration before you
deploy, as for the other new columns.

#### Event and document metadata stay opt-in {#metadata-stays-opt-in}

Fisher 2.0 previews turned event metadata and the four document metadata columns on by default. Marten 10's
review (marten#6144) measured what they cost and put them back to opt-in, and Fisher follows (fisher#682):

- **Event metadata** (`Events.EnableCorrelationId`, `EnableCausationId`, `EnableHeaders`, `EnableUserName`, or
  all four with `Events.EnableAllEventMetadata()`) is **off**. Each flag adds a value to every append. Turn it on
  for CritterWatch, whose event query filters on correlation id, causation id and user name, and to link a
  Wolverine conversation to the events it appended. The `fi_events` columns exist either way (below).
- **Document metadata columns** (`correlation_id`, `causation_id`, `last_modified_by`, `headers`) are **off**
  unless a type asks for them, with `Schema.For<T>().Metadata(m => m.CorrelationId.Enabled = true)`, a
  metadata attribute, `ITracked`, or a policy. They cost every document write and every projection rebuild.
  Turn them on for CritterWatch's document explorer filters and saved filter watches.

If you ran a 2.0 preview with the defaults, a store's metadata stops being written on upgrade. Set the flags
above to keep writing it. Columns a preview added stay in the file.

What marten#5812 changed that has **no Fisher equivalent**, so nothing changes here:

- Event skipping in projections and subscriptions. Fisher has no `is_skipped` column or skipping filter, and no
  high-water skip tracking: SQLite has one writer, so the high-water mark never has a gap to skip.
- `FetchForWriting` metrics. Fisher has no such instruments.
- Indexes that start with the tenant id for conjoined documents. A conjoined Fisher table's primary key
  already starts with `tenant_id`, and Fisher has no option to lead secondary indexes with it.
- Archived-stream partitioning and strict stream identity enforcement. SQLite has no partitioning.
- The sticky connection lifetime option and the store-wide "all documents multi-tenanted with
  partitioning" policy. Fisher never had either.

### Types that move to shared packages

Landed in 2.0.0-alpha.1 (fisher#465 via #538, fisher#530 via #544), and `StreamLockedException` in 2.0.0-alpha.2
(fisher#530 via #556). The Fisher 1 names are gone.

| Fisher 1 | Fisher 2 |
| :--- | :--- |
| `Fisher.BulkInsertMode` | the shared `Weasel.Core.BulkInsertMode`. Its new `OverwriteIfVersionMatches` value is refused with `NotSupportedException` |
| `Fisher.Patching.IPatchExpression<T>` | `JasperFx.Events.IPatchExpression<T>` (three defaults change, see [patching](#patching-follows-the-shared-contract)) |
| `Fisher.Pagination.IPagedList<T>`, what `ToPagedListAsync` returns | `JasperFx.Pagination.IPagedList<T>` |
| `Fisher.Linq.BadLinqExpressionException` | `JasperFx.BadLinqExpressionException`, thrown directly |
| `Fisher.Exceptions.*` types that derived from a `JasperFx.Events` exception: `ExistingStreamIdCollisionException`, `NonExistentStreamException`, `UnknownEventTypeException`, `EventDeserializationFailureException`, `ArchivedStreamException`, `DuplicateNaturalKeyException`, `StreamLockedException` | the `JasperFx.Events` type itself, thrown directly |

That includes `StreamLockedException`: `Fisher.Exceptions.StreamLockedException` is gone and Fisher throws
`JasperFx.Events.StreamLockedException`, whose `StreamIds` lists every stream in the unit of work (jasperfx#1172).
It derives from `JasperFx.ConcurrencyException` now (jasperfx#1169), so a `catch (ConcurrencyException)` also catches
a write-lock timeout.
The mechanical change is a `using` and, for the exceptions, a `catch` of the JasperFx type; members are unchanged.
No table or column is involved.

The messages are JasperFx's now, so a test or a log query that matches Fisher 1's wording needs updating. For
example, the archived-stream message ends "or start a new stream", and the unknown event type message starts
"Unknown event type name alias".

<!-- Jeremy to review -->
`UnknownTenantException`, `DisabledTenantException` and `TenantMigrationException` stay Fisher's, as does
`UnknownNaturalKeyException` (which nothing throws any more, see [below](#natural-keys-at-parity-with-marten-10)).
Their messages gain a last line, "See https://fisher.jasperfx.net/errors/…", naming the exception's page in
Fisher's error reference, and `HelpLink` is set to the same address (fisher#719). Two tag-type registration errors
change with the shared tag registry (fisher#574): a tag type Fisher cannot infer throws `InvalidOperationException`
instead of `JasperFx.Core.Reflection.InvalidValueTypeException`, and registering a tag type a second time with a
different inner type is refused, where Fisher 1 kept the first registration. `InvalidValueTypeException` was never
Fisher's own type, and `RegisterValueType` still throws it.

### Patching follows the shared contract

Landed in 2.0.0-alpha.1 (fisher#465 via #538). `Patch<T>()` returns the shared `IPatchExpression<T>`, which adds
dictionary operations, element-predicate `Remove`/`AppendIfNotExists`/`InsertIfNotExists`, `Set` and `Delete`
relative to a parent member, and `float` `Increment`. Three calls that compile either way do something different:

- `Insert` with no index **appends**. Fisher 1 inserted at the front. Pass `index: 0` for the old behaviour.
- `Remove` takes the **first** match. Fisher 1 removed every match. Pass `RemoveAction.RemoveAll`.
- `Duplicate` copies the source member's stored value and takes no value of its own. Fisher 1's
  `Duplicate(source, value, destinations)` is `Set(source, value).Duplicate(source, destinations)`.

The nullable `Increment` overloads are extension methods in `Fisher.Patching`. See
[the operations](/documents/partial-updates-patching#the-operations). No table or column is involved.

### Appending: the expected version is the version after the append

Landed in 2.0.0-alpha.1 (fisher#464 via #537), with the shared `EventOperationsBase`.

::: warning
`Append(streamId, expectedVersion, events)` now reads `expectedVersion` as the version of the stream **after** the
append, as Marten and Polecat do. Fisher 1 read it as the version **before**. Add the number of events you append
to the value you were passing. A value smaller than the number of events throws `ArgumentOutOfRangeException` at
the call, so `Append(id, 0, e)` on a new stream is now `Append(id, 1, e)`. `FetchForWriting` and
`AppendOptimistic` are unaffected.
:::

The same change makes every append and start-stream overload check its arguments the same way:

- `Guid.Empty` and an empty string key are refused as a stream identity.
- `StartStream` with no events is refused, and so is `StartStream` with a non-zero expected version.
- Under conjoined tenancy, appending to a stream that holds another tenant's events is refused.
- A session header no longer overwrites an event's own header of the same name.

See [optimistic concurrency](/events/appending#optimistic-concurrency). No table or column is involved.

### Union-typed properties and events (`net11.0` only)

Landed in 2.0.0-alpha.1 (fisher#466 via #536). Unions are a C# 15 / .NET 11 language feature, so this is
available on the `net11.0` build only. Fisher supports union-typed events and union-typed document members:

- **Events:** a union-typed event is unwrapped to its active case when it is appended. The case is stored
  under its own event type name, with its own JSON. Registering the union with `Events.AddEventType` registers
  each case. An aggregate can take the union in one `Apply(TUnion)`, which the source generator splits per
  case. Query a case with `QueryEventDataAsync<TCase>`, not the union. A default union is refused. See
  [Union-typed events](/events/appending#union-typed-events).
- **LINQ over a union-typed document member** goes through the union's `Value`, with `json_extract` /
  `json_type` underneath. Fisher translates a type test (`x.Payment.Value is Card`), case access
  (`((Card)x.Payment.Value).Last4`, `(int)x.Code.Value`) and null tests. The compiler refuses a union pattern
  in an expression tree, which is why the query reaches through `Value`.
- Fisher refuses with `BadLinqExpressionException`, rather than guessing, the shapes SQLite cannot answer:
  a type that is no case, cases the stored JSON cannot tell apart, a nested union, and a union compared,
  ordered or grouped as a whole. See [Union-typed members](/documents/querying/linq/operators#union-typed-members).
- **Since 2.5, which union cases can be told apart follows Marten and Polecat** (weasel#978). Fisher now uses
  Weasel's shared `UnionShape`, so a query that worked on 2.4 can be refused on 2.5, and the other way round:
  - **Now translated** (2.4 refused them): two object cases told apart by a not-null reference property (`string
    Code`, not `string? Code`) under the default `WhenWritingNull` or under `WhenWritingDefault`, and a `Half`,
    `Int128` or `UInt128` case beside a `string` case, which are numbers.
  - **Now refused** (2.4 translated them): an object case beside a `Dictionary<,>` case, any case beside a type with a
    custom `[JsonConverter]` (2.4 assumed it wrote a string), and the cases beside a nested union (2.4 refused only the
    nested union itself). 2.4 matched rows of the wrong case for these whenever a row happened to look like the other
    case, such as a dictionary row with the object case's keys.
  - The refusal text changed, and the required and absent properties in the generated SQL are no longer sorted.

  If a query is now refused, give the cases shapes the stored JSON can tell apart, or load the documents and test the
  case in memory.

On `net10.0` no type is a union, so none of this applies, and nothing changes for an application that does
not use unions.

### Hosting: `AddFisher(name)` and .NET Aspire

Landed in 2.0.0-alpha.1 (fisher#468 via #541) as the new `Fisher.Aspire.Hosting` package: an AppHost-side
`AddFisher(name, path)` that publishes the file path as a connection-string resource, `WithVolume` for the
file's volume, and [Aspire](/configuration/aspire) documents the `CommunityToolkit` `AddSqliteConnection`
path, OpenTelemetry registration and the high-water health check. The existing
`AddFisher(...)` registration in this guide is unchanged.

### Stream compaction waits for async projections and subscriptions

Landed in fisher#634, the port of marten#6050. `CompactStreamAsync()` now throws an `InvalidOperationException`
while an asynchronous projection or subscription has not processed the events it would delete, including one that
has never run. Nothing is compacted; compact again once they caught up. A single stream projection of the compacted
type is not checked, since it reads the `Compacted<T>` snapshot. In Fisher 1 those events were deleted anyway, and a
multi-stream projection or a subscription that was behind never saw them ([compacting](/events/rewriting#stream-compacting)).

### `RebuildSingleStreamAsync` goes through the daemon, or refuses

Landed in fisher#629, on JasperFx 3.6.0's per-identity rebuild (jasperfx#1201). This only matters for a document
written by an **asynchronous** single-stream projection. Inline and live projections rebuild one stream the way
they always did.

In Fisher 1, `Advanced.RebuildSingleStreamAsync<T>(id)` always aggregated the stream and stored the result on its
own connection, whether or not a daemon was running that projection. If the daemon was running, the two could
race. Now Fisher picks one of three paths:

1. A daemon of this store in this process is running the projection, hosted by `AddAsyncDaemon()` or built with
   `BuildProjectionDaemonAsync()` (fisher#710, as Marten does): the rebuild goes through it,
   `IProjectionDaemon.RebuildIdentityAsync`, and commits with the shard's next batch. Nothing races.
2. The projection's progression row was written by a running agent in the last 30 seconds, and Fisher cannot
   reach that agent: the call throws `IdentityRebuildRefusedException` with
   `Reason == IdentityRebuildRefusal.ShardLiveOnAnotherNode`. That is a daemon of another store object, or a
   second process on the same file.
   Rebuild through that daemon instead:

   ```cs
   await daemon.RebuildIdentityAsync("Trip", tenantId: null, identity: tripId, token);
   ```

3. Otherwise the stream is rebuilt offline, as before. That is only safe when no daemon is running the
   projection.

The refusal is the behaviour change. Code that called `RebuildSingleStreamAsync` next to a daemon another store
object runs used to succeed and now throws. Without extended progression tracking, an idle shard stops rewriting its row, so
it reads as stopped after 30 seconds and the offline path runs. With it on, a stopped agent writes `Stopped` and
the offline path runs straight away.

A projection whose documents live in storage registered through `Projections.StorageProviders` (EF Core) cannot
be rebuilt one identity at a time. The daemon refuses with `IdentityRebuildRefusal.NotSupportedByStore`. Use
`RebuildProjectionAsync`.

### LINQ: computed ordering keys, indexes, `LeftJoin` and `RightJoin`

Landed in fisher#666, the port of marten#5957, #5968, #5949 and #5910. Fisher 1 refused all of these by name;
Fisher 2 translates them. See [ordering by a computed key](/documents/querying/linq/operators#ordering-by-a-computed-key),
[indexing](/documents/querying/linq/operators#indexing-into-arrays-and-lists) and [joins](/documents/querying/linq/joins).

Two shapes that Fisher 1 answered without complaint are refused now, because the answer was wrong:

- A cast around an ordering key that changes the value, such as `OrderBy(x => (byte)x.Number)` or
  `ThenBy(x => (int)x.Price)`. Fisher 1 ordered by the member underneath the cast.
- A key comparer on `Join` or `GroupJoin`. Fisher 1 ignored it and compared the stored keys.

### LINQ answers that were wrong in Fisher 1

Landed in 2.0.0-alpha.3 (fisher#588 to #615, from a sweep of Marten's LINQ fixes for anything that also bites
Fisher). Each of these compiled on Fisher 1 and returned a different answer from LINQ to Objects, with nothing to
signal it. Fisher 2 matches LINQ to Objects or refuses the shape by name with a `BadLinqExpressionException`. None of
them changes a table, but a query in this list can return different rows after the upgrade:

- **A second `OrderBy` re-sorts.** `OrderBy(a).OrderBy(b)` orders by `b`, then `a`. Fisher 1 rendered `order by a, b`.
- **An operator after `Take` or `Skip` applies to the page**, for documents and for `QueryRawEvents()`,
  `QueryStreamStates()` and `QueryEventData<T>()`. Fisher 1 ran a later `Where` or `OrderBy` before the `LIMIT`.
- **`Distinct()` and an identity `OrderBy` after a computed `Select`** act on the computed value.
  `Select(x => x.Number % 3).Distinct()` returns three rows, not one per document.
- **A static member or a captured local is a value.** Fisher 1 read it as a JSON path when its name matched a
  document member. On a join, an ordering key that is a constant is dropped rather than refused.
- **Comparing two document members** (`x.A < x.B`) translates. Fisher 1 failed with an internal
  `InvalidOperationException`.
- **A null member follows SQL null semantics** since 2.4 ([fisher#803](https://github.com/JasperFx/fisher/issues/803)):
  `x.N != 3` and `!(x.N > 3)` leave out a row whose `x.N` is null, as on Marten and Polecat. 2.0 to 2.3 answered as
  C# does. See [null semantics](/documents/querying/linq/#null-semantics).
- **Decimals are exact.** Comparisons, ordering, `Distinct`, `GroupBy`, join keys and the aggregates read a
  `decimal` as the text System.Text.Json wrote and compare or compute it as a `decimal`, not as SQLite's REAL.
  Two decimals that differ past the fifteenth digit are two values. An `OrderBy` over a `decimal` sorts by an exact
  key now, so an index on the member no longer serves it. `Where` comparisons still use the index.
- **Arithmetic on a `decimal` or `float` member** in a predicate: a member plus or minus constants is folded in
  .NET in `decimal`, and every other shape is refused. Fisher 1 computed it in SQLite's `double`.
- **A `float` comparison** binds the `double` its stored text reads back as. `x.Weight == 0.3f` matched nothing on
  Fisher 1 and matches the row that stored `0.3f` now.
- **A `[DuplicateField]` collection member** works with `Contains()`, `Any()` and `Count()` again.
  <!-- Jeremy to review -->
- **Keyset paging over a nullable ordering key** seeks the way SQLite sorts NULL, first ascending and last
  descending (fisher#717, the port of marten#5836). Fisher 1 repeated the page of NULLs without end, and after a
  descending value it dropped the rows whose key was NULL. See [keyset paging](/documents/querying/linq/paging#keyset-cursor-paging).

See [Decimals](/documents/querying/linq/operators#decimals) and
[`decimal` is a JSON number](/configuration/sqlite#decimal-is-a-json-number-and-it-compares-as-one).

### Parking, health checks and the `projections` CLI

Parking a failing identity is the 2.0 default (the [defaults table](#store-defaults-that-follow-marten-10-and-restorev1defaults)
has the row). Around it (fisher#652, #655, #658, #660, #661, #667, #671):

- **`AddFisherParkedIdentitiesHealthCheck()`** in `Fisher.AspNetCore` is new. It is Degraded while anything is
  parked and lists the parked identities, ten per projection, with the natural key when the aggregate has one. It
  is Unhealthy while a shard is paused at the parking cap, which it can only see with extended progression
  tracking on, the 2.0 default. See [health checks](/diagnostics#health-checks).
- **`ShardState` carries more under extended tracking.** `AllProjectionProgress` fills `ParkedCount`,
  `LastHeartbeat`, `AgentStatus`, `PauseReason`, `RunningOnNode` and `Failure`. Fisher 1 filled only the name,
  sequence and last update.
- **A shard that fails before its first commit gets a progression row.** A pause, or the parking cap on the first
  batch, writes a row at the shard's start position with the failure. Fisher 1 wrote nothing, so code that reads
  `fi_event_progression` directly can now see a row for a shard that has never committed.
- **A daemon built without a logger logs through the host's `ILoggerFactory`.** That covers
  `BuildProjectionDaemonAsync()` and Wolverine-managed distribution. Fisher 1 used `NullLogger` there, so parking
  and the parking cap were not logged. A store built with `DocumentStore.For(...)` still has no logger factory.
- **`EventStoreUsage.SubjectUri` is the store's uri**, as on Marten and Polecat. Fisher 1 put the database uri
  there, so the JasperFx `projections parked` and floor commands found no Fisher store. `FetchParkedIdentitiesAsync`
  fills `ParkedIdentity.NaturalKey`, so `projections parked` shows it.

### Exclusive writes take the write lock

::: warning
`AppendExclusive`, `FetchForExclusiveWriting` and `WriteExclusivelyToAggregate` now take SQLite's write lock
(`BEGIN IMMEDIATE`) before they read, and the session holds it until `SaveChangesAsync` commits or the session is
disposed (fisher#689). A competing exclusive writer **waits** its turn. In Fisher 1 they were the optimistic methods,
and all but one of a set of concurrent writers failed with `EventStreamUnexpectedMaxEventIdException`.
:::

What to check in an existing application:

- **Every writer on the file waits while the lock is held**, not just writers to the same stream, because SQLite's
  lock is the file's. Keep the time between the fetch and `SaveChangesAsync` short, and dispose the session promptly
  when it ends up writing nothing.
- **Two exclusive fetches in sequence on two sessions in one flow now deadlock** until the busy timeout, because the
  second waits for the first session's commit. Commit (or dispose) the first session before the second fetch.
- **A writer that waits too long gets `StreamLockedException`**, after the busy timeout and the resilience
  pipeline's retries, rather than `EventStreamUnexpectedMaxEventIdException`.
- **A document type first stored after the lock is taken needs its table already**, and a Hi-Lo document can't
  reserve a new block of ids under the lock. Both would need a second connection, which would wait on the lock, so
  Fisher refuses them by name. Apply the schema at startup.
- A session enlisted with `SessionOptions.ForTransaction` takes no lock: your transaction already holds whatever it
  holds.

No table or column is involved. See [exclusive writes](/events/appending#exclusive-writes).

### Natural keys at parity with Marten 10

Fisher 2.0 has the natural key work Marten 10 shipped in marten#6150, on JasperFx's shared definitions
(jasperfx#1281, fisher#679, fisher#688). Everything here is additive; the one behaviour change is listed last.

- **Mapped natural keys.** `[MappedNaturalKey<TSource>]` (or `[NaturalKey(SourceProjection = ...)]`) makes an
  aggregate reachable by a key another aggregate owns, through that aggregate's lookup. An async read model needs no
  inline component of its own. See [mapped natural keys](/events/natural-keys#mapped-keys).
- **`FetchForWriting<T, TKey>(key, expectedVersion)`** checks the version before anything is enlisted and throws a
  `ConcurrencyException` when it is stale. It takes a stream id or a strong-typed id too.
- **`FetchManyForWriting<T, TKey>(keys)`** resolves every key in one statement.
- **`batch.Events`** has `FetchForWriting`, `FetchForExclusiveWriting` and `FetchLatest`, by stream id or by key,
  and `FetchStream` and `FetchStreamState`, in the shape Marten's batch has.
- **`TKey?` keys.** A struct key can be declared nullable on the aggregate and returned nullable by a key source.
- **Stricter registration checks from JasperFx.** Two owned keys on one aggregate, two keys of one type, a key no
  event sets, a non-public `[NaturalKeySource]`, an owned key on a member of a composite projection, and a mapped key
  whose source is missing or keyed differently all throw `InvalidProjectionException` when the store is built. The
  JasperFx analyzers report most of them at build time (`JFXEVT010` to `JFXEVT018`).

::: warning
**A fetch by `Nullable<TKey>` throws `ArgumentException`, and a null key value is refused for writing.** Fetch by
`TKey`. A null key, including a strong-typed key whose inner value is null, makes `FetchLatest` return null without
a query and makes `FetchForWriting` and `FetchForExclusiveWriting` throw `ArgumentOutOfRangeException`. Fisher 1
threw `ArgumentNullException` for both.
:::

::: danger A natural key of the stream identity type is refused
**A bare `string` natural key on a store with `StreamIdentity.AsString` throws `InvalidProjectionException` when the
store is built** (fisher#692), as Marten 10 and Polecat 6 do. A fetch
by such a key can't be told apart from a fetch by stream id. Fisher 1 read it as the stream id, which found nothing
or started a new stream named after the key. Wrap the key in a strong-typed identifier, such as
`public readonly record struct OrderNumber(string Value);`. The lookup table stores the inner value either way, so
existing rows keep resolving. A bare `string` key on a Guid-identity store is unaffected. See
[natural keys and stream identity](/events/natural-keys#stream-identity).
:::

::: warning An unknown natural key starts a new stream
**`FetchForWriting` by a natural key that no live stream has now starts a new stream at version 0** (fisher#694), the
same as a fetch by a stream id that doesn't exist, and the same as Marten 10 and Polecat 6. Fisher 1 and Fisher 2.0's
release candidates threw `UnknownNaturalKeyException`. It covers `FetchForWriting` with or without an expected
version, `FetchForExclusiveWriting`, `FetchManyForWriting`, the batch forms and mapped keys. An expected version other
than 0 on an unknown key throws `EventStreamUnexpectedMaxEventIdException`. If you caught `UnknownNaturalKeyException`
to return a 404 or to start the stream yourself, check `FetchLatest(...) is null` first, or let the fetch start the
stream. The exception type is still there, so the `catch` compiles, but nothing throws it any more. See
[a key no stream has yet](/events/natural-keys#unknown-key).
:::

No table or column is involved: a mapped key reads its source's existing `fi_natural_key_*` table.

<!-- Jeremy to review -->
### A duplicated field and an index on the same member are one index

Landed in fisher#745 (fisher#744). A member that is duplicated with its default index and also gets an unnamed
index, for example `Duplicate(x => x.Email)` with `UniqueIndex(x => x.Email)`, `[DuplicateField]` with
`[UniqueIndex]`, or `ForeignKey<T>(x => x.AccountId)` with `UniqueIndex(x => x.AccountId)`, gave both indexes
the name `idx_<table>_<column>`. Only the first, plain index was created, so **the unique index was never
enforced**, and every later schema comparison against that file failed with
`ArgumentException: An item with the same key has already been added`. Fisher 2 makes them one index: a unique
declaration over the same single column with no predicate replaces the duplicated field's plain index, and a
non-unique one is the same index. Any other index that renders the same name, such as a partial index or a
composite, now throws `InvalidOperationException` ("Give one of the two an explicit name") when the type's table is
built.

**Effect on an existing file.** The first migration replaces the plain index with the unique one. If the table
already holds duplicate values, which the missing constraint allowed, the migration drops the plain index and
then fails with `UNIQUE constraint failed`, leaving the column with no index. Before you upgrade, look for
duplicates in each affected column and remove them; then run the migration again. Under `AutoCreate.None`, apply
it before you deploy.

<!-- Jeremy to review -->
### Tenants that share one file

Database-per-tenant stores now decide whether two tenants share a file by the file SQLite opens, not by the
connection-string text (fisher#726, fisher#733, fisher#737). `./tenants/acme.db`, `tenants/acme.db`, a `file:` URI
and the same path with other options such as `Pooling` are one file. The rules for
[several tenants per file](/configuration/multitenancy#sharding-several-tenants-per-file) apply to every such
pair: the events must be conjoined and every document type `MultiTenanted()`, or Fisher throws the guard's
`InvalidOperationException`.

- **Configured tenants.** Fisher 1 grouped tenants by connection-string text, so two spellings of one file were
  two databases over the same file, and the guard did not see them. Now the store fails to build if the sharing
  rules are not met. If they are met, both tenants get one database, opened with the first connection string
  configured.
- **Tenants that appear at runtime** (an `InMemoryTenantSource` or the tenant registry). Fisher 1 did not check
  them at all. Now the store fails to build for the tenants it knows up front, and a tenant resolved or refreshed
  later that would share a file in a store not set up for it is refused and never gets a database. A refresh
  registers every other tenant first and then throws. Tenants that do share a file in a conjoined store share one
  database, with one connection pool and one projection daemon, and `AllDatabases()` lists the file once with no
  `TenantId` of its own.

If a store refuses to build after the upgrade, give each tenant its own file, or make the events conjoined and
the document types `MultiTenanted()`. No table or column is involved. See
[tenants that appear at runtime](/configuration/multitenancy#tenants-that-appear-at-runtime).

### Smaller behaviour changes

- **The order of the commit hooks.** `SaveChangesAsync` and the async daemon's projection batch run the message
  outbox's `BeforeCommitAsync` after every transaction participant, Fisher's own and the shared ones. Fisher 1 ran it
  first in both (fisher#464, fisher#581). The session also implements the shared contract's `StoreObjects`,
  `AddTransactionParticipant(IDbTransactionParticipant)` and `AddSaveListener`, which threw
  `NotSupportedException` in Fisher 1 when Wolverine called them.
- **The per-feature schema scripts are named `Document.<type>.sql` and `FlatTable.<table>.sql`.**
  `WriteScriptsByTypeAsync` and `db-dump --by-feature` wrote `Document:<type>.sql` and `FlatTable:<table>.sql`
  in Fisher 1. On Windows that colon made each script an NTFS alternate data stream of an empty file called
  `Document` or `FlatTable`, so no visible file was written (fisher#746). The `.read` lines of `all.sql` change
  with them. Nothing in the database file changes: regenerate the scripts, and update anything that names
  one of the old files.
- **`AdvancedSql` with an `object` result** returns the provider's own value: `long`, `double`, `string`, `byte[]`
  or null. Fisher 1 deserialized it as JSON, which gave a `JsonElement` for a number and threw for plain text
  (fisher#613).
- **Waiting for the write lock** goes through a busy handler that retries every 1 ms until
  `PragmaSettings.BusyTimeout`, in place of SQLite's default back-off, when the provider is the bundled `e_sqlite3`.
  The deadline and the `SQLITE_BUSY` at the end of it are unchanged (fisher#547). See [the busy handler](/configuration/sqlite#the-busy-handler).
- **Startup.** One store activator replaces the three startup hosted services. `SeedInitialDataOnStartup()` no
  longer has to come after `ApplyAllDatabaseChangesOnStartup()`: seeding always runs after the schema step.
- **One `ActivitySource` and one `Meter` per store.** Fisher 1 built a second of each for the event store, so a
  listener on `Fisher` heard both.
- **A `Func` masking rule reaches a hierarchy.** A rule from `AddMaskingRuleForProtectedInformation<T>(Func<T, T>)`
  registered against an interface or base class now masks every event body implementing it, as the `Action`
  overload already did (fisher#574). Fisher 1 applied it to `T` exactly. It has to return something the event can
  hold, or the masking pass fails. See [both overloads reach a hierarchy](/events/rewriting#both-overloads-reach-a-hierarchy).
- **Generated Guid ids** come from JasperFx's `SequentialGuid` in PostgreSQL `uuid` order, not from
  `Guid.CreateVersion7()`. Both are time-ordered, and existing ids are untouched.
- **Batched queries.** `EventsExist` and `FetchForWritingByTags` in a batch fault their own item when the read
  throws, and a cancelled `Execute` throws one `OperationCanceledException` instead of an aggregate (fisher#633).
- **`AssignTagWhere` under conjoined tenancy** only tags the session's tenant's events (fisher#632).
- **`FetchLatest` of an Inline immutable aggregate after a commit** on an identity or dirty-tracked session returns
  the new snapshot. Fisher 1 returned the one from before the commit (fisher#645).
- **`AggregateStreamToLastKnownAsync`** folds the stream once instead of rebuilding from the first event for every
  event it walks back, and a version past the end of the stream answers null (fisher#687).
- **A null from an explicit natural key source removes the key** (fisher#684, jasperfx#1287). A
  `[NaturalKeySource]` static method returning the key type, or a `NaturalKeyFor()` registration, that returns
  `null` now deletes the stream's lookup row, so the old key stops resolving and is free for another stream.
  Fisher 1 ignored every null. A null from a source discovery inferred (a key read off the event, or an `Apply`
  run against a blank aggregate) still leaves the key alone. See
  [a null from a key source](/events/natural-keys#null-keys).
- **An `IRevisioned`, `IVersioned`, `ISoftDeleted` or `ITracked` member inherited from a base class in another
  assembly is mapped** (fisher#677). Fisher 1 missed it when the base property was not virtual, so a Wolverine
  saga implementing `IRevisioned` over `Saga.Version` always loaded at revision 0.

### `ProjectLatest` and `FetchLatest` fold onto the aggregate the session holds <Badge type="tip" text="New in 2.5" />

Landed in 2.5 for marten#6507, with JasperFx 3.43. Fisher now follows Marten: `ProjectLatest` folds the pending
events onto the instance the session already holds, the write handle's `stream.Aggregate` from `FetchForWriting` or
an `Inline` snapshot document an identity or dirty-tracked session tracks, instead of folding onto a fresh replay of
the stream. It is a performance optimization: no query, no replay. Two things a caller can see:

- **A mutable aggregate (`void Apply`) you hold shows the pending events after `ProjectLatest`.** Before 2.5,
  `stream.Aggregate` kept the committed state. If your code compares the aggregate before and after, read what you
  need from it before calling `ProjectLatest`, or use an immutable aggregate. An immutable aggregate is unchanged.
- **Live and Async `FetchLatest` after `FetchForWriting` and an append, before the commit,** answers with the pending
  events the first time (folded onto the write handle's aggregate), and the committed state after that. Before 2.5 it
  always answered the committed state. Inline `FetchLatest` is unchanged.

The events are still applied once: the session lets go of the instance it folded onto, so the commit, the next read
and the aggregate write cache start from what is stored. `UseIdentityMapForAggregates` plays no part: Fisher keeps
the write handle for the session's next read either way. See
[it folds onto the aggregate the session holds](/events/projections/project-latest#folds-in-place).

### Storage for rebuilding by identity

Landed in fisher#708, beside marten#6212 and polecat#1167. JasperFx#1321 will add a resumable rebuild that folds a
single-stream projection one identity at a time instead of replaying the whole event sequence. Its storage ships in
Fisher 2.0, so the schema change comes with the major rather than a minor, but **nothing reads or writes it yet**:

- `fi_rebuild_plan`, one row per (shard, tenant) being rebuilt: the ceiling sequence, identity counts, status and
  timestamps.
- `fi_rebuild_queue`, the identities still to fold, keyed by (shard, tenant, ordinal).
- `mode` (TEXT, default `'none'`) and `rebuild_threshold` (INTEGER, default 0) on `fi_event_progression`, as Marten
  has them.

**Effect on an existing file.** The two tables are created with the event tables and stay empty, and the two
columns are added with `ALTER TABLE ADD COLUMN`; existing progression rows keep their positions and read `'none'`
and 0. Under `AutoCreate.None`, apply the migration before you deploy, as for the rest of the list below.

### What a Fisher 1 file gains on its first migration

All of it is additive: new tables, and nullable columns added with `ALTER TABLE ADD COLUMN`. Under `AutoCreate.All`
or `CreateOrUpdate` Fisher applies it the first time the store touches the tables. Under `AutoCreate.None`, apply
the migration before you deploy.

<!-- Jeremy to review: the fi_dcb_tag_version row now says "or discovered", and the fi_event_tag_<suffix> row is new -->
| Table or column | When |
| :--- | :--- |
| `correlation_id`, `causation_id`, `headers`, `user_name` on `fi_events` | always |
| The extended tracking columns and `parked_count` on `fi_event_progression` | always |
| `correlation_id`, `causation_id`, `last_modified_by`, `headers` on a document table | when the type turns them on |
| `fi_parked_identities` | always, with the event tables |
| `mode` and `rebuild_threshold` on `fi_event_progression` | always |
| `fi_rebuild_plan`, `fi_rebuild_queue` | always, with the event tables |
| `fi_event_range_marks` | always, with the event tables |
| `fi_dcb_tag_version`, `fi_dcb_tag_version_sequence` | when a tag type is registered or discovered |
| `fi_event_tag_<suffix>` | for each tag type discovered from a projection's strong-typed identity (`Events.AutoDiscoverTagTypes`, on by default) |
| `fi_slice_index_<projection>` | for a projection with `UseSliceIndex()` |
| `fi_doc_<type>_<version>` | for an aggregation projection with `Version` above 1 (rebuild it once, see [above](#a-new-projection-version-gets-its-own-table)) |

<!-- Jeremy to review -->
One change is not additive: a document table whose duplicated field also has an unnamed unique index gets the
unique index that Fisher 1 never created, in place of the plain one. That step fails if the column already holds
duplicate values, so remove them first. See
[a duplicated field and an index on the same member are one index](#a-duplicated-field-and-an-index-on-the-same-member-are-one-index).
