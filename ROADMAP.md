# Fisher Roadmap

Where Fisher is, what comes next, and why in this order. See [CLAUDE.md](CLAUDE.md) for
architecture and the SQLite-specific decisions.

Status: **six open issues: one for 2.1, one LINQ item the 2.4.0 batch leaves open, and four adoption and parity items for the next train.** The 2026-12-26 batch scopes `Events.LoadAsync(eventId)` and a batch's new `Events.Load(eventId)` to the session's tenant under conjoined tenancy ([#818](https://github.com/JasperFx/fisher/issues/818), marten#6464), puts back the full `SqlNullSemantics()` refusals in the document diagnostics criteria ([#808](https://github.com/JasperFx/fisher/issues/808)), and closes [#805](https://github.com/JasperFx/fisher/issues/805) (the opposite of #808) and [#800](https://github.com/JasperFx/fisher/issues/800) (its remainder is #804). The issue sweep of 2026-12-25 on main adds `DeleteExpectedVersion` / `DeleteExpectedRevision` ([#806](https://github.com/JasperFx/fisher/issues/806)), pins that a deleted document leaves the identity map and lets `Delete<T>(id)` reach a strong-typed id ([#809](https://github.com/JasperFx/fisher/issues/809)), translates three of #804's shapes, and ports the Marten 10.7 fixes that applied to Fisher. 2.1 on main adds `KeepUnchangedMembers` for composite projections
([#109](https://github.com/JasperFx/fisher/issues/109)), documents union-typed events
([#752](https://github.com/JasperFx/fisher/issues/752)) and turns runtime-async back on for the `net11.0` assemblies
([#727](https://github.com/JasperFx/fisher/issues/727)): the `ready-to-run` lane publishes Fisher, Fisher.AspNetCore and
Fisher.EntityFrameworkCore with `PublishReadyToRun=true` and runs them, so the default no longer waits for a crossgen2
fix, and `-p:FisherRuntimeAsync=false` opts out. 2.0.0 is the GA release, on JasperFx 3.23.0 and Weasel 10.0.1. It fixes
`Insert()` of an id that is already stored, which now throws `DocumentAlreadyExistsException` as Marten and Polecat do
rather than SQLite's `UNIQUE constraint failed` ([#751](https://github.com/JasperFx/fisher/issues/751)), and Weasel
10.0.1's weasel#928 rebuilds a table to add a column with a non-constant default, so `CreatedAt` metadata can be turned
on for a document type whose table already holds rows. From 2.0.0-rc.6 through 2.0.0, the
`net11.0` assemblies were compiled without runtime-async unless a build opted in with `-p:FisherRuntimeAsync=true`,
matching JasperFx and Marten, because crossgen2 (ReadyToRun) crashed on some runtime-async code
([dotnet/runtime#137734](https://github.com/dotnet/runtime/issues/137734)). 2.0.0-rc.5 was the
release candidate, on JasperFx 3.21.1. It brings full DCB
parity with Marten 10 (tag rules, `[DcbTag]`, `HasTag` LINQ, `IdentityFromTag`, tag type discovery; [#716](https://github.com/JasperFx/fisher/issues/716),
[#721](https://github.com/JasperFx/fisher/issues/721)), error reference links ([#719](https://github.com/JasperFx/fisher/issues/719)), nullable-key cursor paging
([#717](https://github.com/JasperFx/fisher/issues/717)) and a serialized daemon coordinator ([#718](https://github.com/JasperFx/fisher/issues/718)). The two intermittent tests,
[#703](https://github.com/JasperFx/fisher/issues/703) and [#704](https://github.com/JasperFx/fisher/issues/704), are closed. 2.0.0-rc.4, on
JasperFx 3.20.0, added the CritterWatch 2.0 diagnostics: a `DcbConcurrencyException` that names the event and the
tag values that moved the boundary ([#706](https://github.com/JasperFx/fisher/issues/706)), DCB tags on events read
back ([#707](https://github.com/JasperFx/fisher/issues/707)), a tag's values listed by value ([#709](https://github.com/JasperFx/fisher/issues/709)), and
`DescribeIndexUsageAsync` ([#705](https://github.com/JasperFx/fisher/issues/705)), and the store-agnostic
single-stream rebuild ([#710](https://github.com/JasperFx/fisher/issues/710)). It also ships the storage for
rebuilding a projection by identity, which nothing uses yet ([#708](https://github.com/JasperFx/fisher/issues/708)).
2.0.0-rc.2 was the release candidate on JasperFx 3.15.1, Weasel 10.0.0 and the .NET 11 GA packages, bundling the 3.15.1 source
generator so applications get the natural key analyzers ([#690](https://github.com/JasperFx/fisher/issues/690)). It carries the port of
Marten 10.0's burn-down: event and document metadata back to opt-in ([#682](https://github.com/JasperFx/fisher/issues/682)),
aggregate stream stats ([#678](https://github.com/JasperFx/fisher/issues/678)), the null natural key rule and the
LINQ support summary ([#684](https://github.com/JasperFx/fisher/issues/684)), tests clearing the fetch-plan bug
shapes ([#683](https://github.com/JasperFx/fisher/issues/683)), interface conventions over a base class in another
assembly ([#677](https://github.com/JasperFx/fisher/issues/677)), and two docs sweeps
([#680](https://github.com/JasperFx/fisher/issues/680), [#681](https://github.com/JasperFx/fisher/issues/681)).
It also closes the rest of the 2.0 milestone: natural keys at parity with Marten 10 and exclusive writes that lock
([#679](https://github.com/JasperFx/fisher/issues/679), [#688](https://github.com/JasperFx/fisher/issues/688),
[#689](https://github.com/JasperFx/fisher/issues/689)), `ProjectLatestForCommit`
([#685](https://github.com/JasperFx/fisher/issues/685)), and a linear `AggregateStreamToLastKnownAsync`
([#687](https://github.com/JasperFx/fisher/issues/687)). The docs review
([#657](https://github.com/JasperFx/fisher/issues/657)) is done.
Since 2.0.0-alpha.7, main turns extended progression tracking on by default
([#664](https://github.com/JasperFx/fisher/issues/664)), adds `QueryAcrossAllDatabasesAsync`
([#665](https://github.com/JasperFx/fisher/issues/665)), translates computed ordering keys, array indexes, `LeftJoin`
and `RightJoin` ([#666](https://github.com/JasperFx/fisher/issues/666)), and finishes the parking follow-ups
([#658](https://github.com/JasperFx/fisher/issues/658), [#660](https://github.com/JasperFx/fisher/issues/660),
[#661](https://github.com/JasperFx/fisher/issues/661), [#667](https://github.com/JasperFx/fisher/issues/667),
[#671](https://github.com/JasperFx/fisher/issues/671)). Since 2.0.0-alpha.4, main implements the stored-event
rewrite seam over the event-range marks, so only the projection backfill half of
[#643](https://github.com/JasperFx/fisher/issues/643) is left (deferred: Jeremy is holding projection backfill, and
the first attempt, #648, was reverted). 2.0.0-alpha.7 moves to JasperFx 3.11.0 and Weasel 10.0.0-alpha.13: a projection
batch that fails transiently is built again through the store's Polly pipeline (jasperfx#1256). Parking a failing projection identity
([#652](https://github.com/JasperFx/fisher/issues/652), JasperFx 3.10.0) is done, and is the 2.0 default. Main also
fixes `FetchLatest` of an Inline immutable aggregate
after a commit on an identity session ([#645](https://github.com/JasperFx/fisher/issues/645)). 2.0.0-alpha.4 moves to
JasperFx 3.8.0 and Weasel 10.0.0-alpha.11 and implements 3.7.0's event-range marks. JasperFx 3.6.0's per-identity rebuild
([#629](https://github.com/JasperFx/fisher/issues/629)) is done. 2.0.0-alpha.3 moves to Weasel 10.0.0-alpha.10. Fisher 2.0's share of Marten 10's default changes
([#621](https://github.com/JasperFx/fisher/issues/621)), the Marten parity helper
([#619](https://github.com/JasperFx/fisher/issues/619)) and the busy-handler docs correction
([#624](https://github.com/JasperFx/fisher/issues/624)) are done. 1.28.0 took JasperFx
2.100's compliance additions ([#519](https://github.com/JasperFx/fisher/issues/519)). 1.5.0 closed both of 1.4.0's
follow-ups and the whole of JasperFx 2.69.x's compliance wave; 1.6.0 added hybrid search; 1.7.0 closed
the vector story; 1.8.0 through 1.10.0 settled how a Fisher store identifies itself and which Event
Model canvas it contributes to; 1.11.0 finished the search wave; 1.12.0 was a correctness wave.

**Since 2.0.0-alpha.2, main moves to Weasel 10.0.0-alpha.7 and is mostly a LINQ correctness wave**, out of a sweep
of Marten's fixes for anything that also bites Fisher. Every one of these answered differently from LINQ to
Objects, silently, and now matches it or is refused by name:
- A second `OrderBy` re-sorts ([#588](https://github.com/JasperFx/fisher/issues/588)).
- An operator after `Take`/`Skip` applies to the page, for documents ([#589](https://github.com/JasperFx/fisher/issues/589))
  and for the event tables ([#599](https://github.com/JasperFx/fisher/issues/599)).
- `Distinct()` after a computed `Select` acts on the computed value ([#590](https://github.com/JasperFx/fisher/issues/590)).
- A static or captured local is a value, not a JSON path, including after a join
  ([#591](https://github.com/JasperFx/fisher/issues/591), [#596](https://github.com/JasperFx/fisher/issues/596)).
- Two document members can be compared ([#595](https://github.com/JasperFx/fisher/issues/595)), and two decimal
  members are compared exactly ([#615](https://github.com/JasperFx/fisher/issues/615)).
- `!=` and a negation keep a null member's row, as C# does ([#608](https://github.com/JasperFx/fisher/issues/608)).
- Decimals are exact end to end: arithmetic is folded in .NET ([#603](https://github.com/JasperFx/fisher/issues/603)),
  the aggregates are computed in `decimal` ([#606](https://github.com/JasperFx/fisher/issues/606)), and reads,
  comparisons, ordering and grouping read the number as written ([#609](https://github.com/JasperFx/fisher/issues/609)).
  ⚠️ An index no longer serves `OrderBy` over a decimal; comparisons still use it.
- A `float` comparison binds the value its stored text reads back as ([#605](https://github.com/JasperFx/fisher/issues/605)).

Outside LINQ:
- Writers wait for SQLite's write lock through a 1 ms busy handler instead of SQLite's default schedule
  ([#547](https://github.com/JasperFx/fisher/issues/547)). Same `busy_timeout` deadline, no change for callers, and
  2-3x the throughput at 8-16 writers in #586's measurements. The `Channel<T>` single-writer queue measured beside it
  is **not** adopted: it moves a failure away from the call, loses the caller's async flow, cannot cover the daemon
  or enlisted sessions, and raised hot-stream version conflicts to 75-93 %. Fisher 2.0 only, no 1.x backport.
- Fisher serializes connection opens per connection string, because Microsoft.Data.Sqlite's pool could hand one
  native connection to two sessions ([#576](https://github.com/JasperFx/fisher/issues/576)). The gate is a `Lock`
  around a synchronous open, so a burst of synchronous Hi-Lo stores no longer starves the thread pool
  ([#587](https://github.com/JasperFx/fisher/issues/587)).
- `EventGraph` uses `EventRegistry`'s registries instead of hiding them ([#574](https://github.com/JasperFx/fisher/issues/574)).
- The shared contract's `StoreObjects`, `AddTransactionParticipant(IDbTransactionParticipant)` and `AddSaveListener`
  are implemented ([#581](https://github.com/JasperFx/fisher/issues/581)).
- The daemon's allow list binds as one parameter past 1,000 event types ([#583](https://github.com/JasperFx/fisher/issues/583)).
- Raw SQL's `object` result reads the provider's value instead of crashing the process
  ([#613](https://github.com/JasperFx/fisher/issues/613); the document-selector half is weasel#863).
- The diagnostics criteria refuse only a negated string method on a nullable member ([#612](https://github.com/JasperFx/fisher/issues/612)).
- Docs: a Personal Data and GDPR Erasure page pointing at Tayra ([#552](https://github.com/JasperFx/fisher/issues/552)).

Fisher 2.0 takes Marten 10's default changes where Fisher has the same option
([#621](https://github.com/JasperFx/fisher/issues/621)): event and document session metadata, side effects on
inline projections, the event counter and STJ's `AllowOutOfOrderMetadataProperties` are on, and
`StoreOptions.RestoreV1Defaults()` puts them back. ⚠️ Inline projections now run their side effects.
`EnableAllEventMetadata()` turns on all four event metadata flags in one call
([#619](https://github.com/JasperFx/fisher/issues/619)).

The diagnostics page, the SQLite configuration page and CLAUDE.md now say which layer waits at
`BEGIN IMMEDIATE` ([#624](https://github.com/JasperFx/fisher/issues/624)): SQLite's busy handler first, bounded by
`busy_timeout`, then Microsoft.Data.Sqlite's own retry, bounded by `Default Timeout`. #586 measured it; the old
text said `busy_timeout` did not cover it.

[#569](https://github.com/JasperFx/fisher/issues/569) was pinned to a regression test, and
[#570](https://github.com/JasperFx/fisher/issues/570) measured and declined JasperFx 3.3.0's pooled binary-serializer
members.

**2.0.0-alpha.2 moves to JasperFx 3.3.0 and Weasel 10.0.0-alpha.2** and closes the rest of the train's
issues but one. [#465](https://github.com/JasperFx/fisher/issues/465)'s last item adopts Weasel's closed-shape
document storage family (#566); [#530](https://github.com/JasperFx/fisher/issues/530) deletes Fisher's last
derived exception, `StreamLockedException` (#556); [#550](https://github.com/JasperFx/fisher/issues/550) turns
runtime-async on for `net11.0` (#561); [#551](https://github.com/JasperFx/fisher/issues/551) revokes tenants from
Weasel's new eviction hook (#560); [#468](https://github.com/JasperFx/fisher/issues/468) measures the Community
Toolkit's SQLite connection string and moves `Aspire.Hosting` to 13.6.5 for CVE-2026-120006 (#565);
[#469](https://github.com/JasperFx/fisher/issues/469) measures `GateSideEffectsBehindPriorVersion` on a Fisher
file and leaves the migration guide with nothing pending (#562). [#459](https://github.com/JasperFx/fisher/issues/459),
[#460](https://github.com/JasperFx/fisher/issues/460), [#466](https://github.com/JasperFx/fisher/issues/466),
[#543](https://github.com/JasperFx/fisher/issues/543), [#546](https://github.com/JasperFx/fisher/issues/546) and
[#555](https://github.com/JasperFx/fisher/issues/555) closed too, the last two by measuring and declining.

**2.0.0-alpha.1 is the first package of the .NET 11 train**, on JasperFx 3.0.1 and Weasel 10.0.0-alpha.1,
targeting `net10.0;net11.0`. It closed six of the train's issues on 2026-11-10:
[#461](https://github.com/JasperFx/fisher/issues/461) the small runtime cleanups,
[#462](https://github.com/JasperFx/fisher/issues/462) the SQLite bundle decision,
[#463](https://github.com/JasperFx/fisher/issues/463) the single-writer queue audit (the benchmark itself is
[#547](https://github.com/JasperFx/fisher/issues/547)),
[#464](https://github.com/JasperFx/fisher/issues/464) adopting the lifted event bases (`EventLoaderBase`,
`ProjectionBatchBase`, the append planner, masking and compaction), and
[#467](https://github.com/JasperFx/fisher/issues/467) the dependency pins, and
[#542](https://github.com/JasperFx/fisher/issues/542) the Native AOT consumer smoke, red from the move onto
`ProjectionBatchBase` until JasperFx 3.0.1 carried the `MessagePublishing` fix (jasperfx#1173). It also packs and
publishes `Fisher.Aspire.Hosting` ([#549](https://github.com/JasperFx/fisher/pull/549)).

**1.29.0 moves to JasperFx 2.102.0 and Weasel 9.50.0.** It implements JasperFx 2.102.0's
`IEventDatabase.FetchFirstEventTimestampsAfterAsync` ([#527](https://github.com/JasperFx/fisher/pull/527)), the
age of the oldest event a shard has not processed, so a monitoring console can report projection lag as time.
It answers every position in one statement with one index seek per position, and enrolls `PendingEventAgeCompliance`.
JasperFx 2.101.0 runs the command line from a Native AOT binary, and Weasel 9.50.0 adds the `db-*` commands to it
([#526](https://github.com/JasperFx/fisher/pull/526), [#528](https://github.com/JasperFx/fisher/pull/528)).

**1.28.0 frees a tombstoned stream's natural key** ([#522](https://github.com/JasperFx/fisher/issues/522)), so a new
stream can claim it, and takes JasperFx 2.100's compliance additions ([#519](https://github.com/JasperFx/fisher/issues/519)),
including tenant switching and the suite inventory. `SupportsHoldingAnAppendOpen` stays off, because a held append
takes SQLite's only write lock. `EventStoreUsage` reports the event store's `TenancyStyle`. On JasperFx 2.100.0 and
Weasel 9.49.0.

**1.27.0 leaves archived events out of every default event read**, as Marten and Polecat do
([#511](https://github.com/JasperFx/fisher/pull/511)), and only a predicate's own parameter can opt back in
([#513](https://github.com/JasperFx/fisher/pull/513)). That is a breaking behaviour change: an application reading
archived events through a default read gets fewer rows with no error. It moves to JasperFx 2.98.0 and Weasel 9.48.0,
and publishes through NuGet trusted publishing rather than a stored API key. 1.26.0 was tagged but never reached
NuGet, because that key had expired, so 1.27.0 is the first package carrying 1.26.0's work.

**1.26.0 comes out of a sweep of a month of Marten issues for anything that also bites Fisher**, closing
[#483](https://github.com/JasperFx/fisher/issues/483) through [#494](https://github.com/JasperFx/fisher/issues/494)
and [#507](https://github.com/JasperFx/fisher/issues/507), on the same JasperFx 2.97.0 / Weasel 9.47.1 as 1.25.0.
`AddFisherHighWaterHealthCheck<T>()` health-checks a store registered with `AddFisherStore<T>`. LINQ translates
`Nullable.Value`, `HasValue`, `string.Length` and date parts, plus grouped `Count(predicate)` and `LongCount()`,
and refuses every other member below a scalar by name where it used to render a path that matched nothing. A
`Select` of an object or collection member builds it from its JSON. `IsNullOrWhiteSpace` matches every white
space character rather than only spaces. A foreign key between two `MultiTenanted()` documents keys on the tenant.
DCB tag reads leave archived events out. `FetchForWriting`'s fold is bounded by the version it read. A tenant
another process suspended or removed is revoked on refresh, and its daemon stops. Rewriting an upcast event stores
it under the type it is written as. DCB tag tables are indexed on `seq_id`. An undelete moves `last_modified`
strictly forward, so a restored and re-deleted row cannot reproduce a version a console already holds.

**1.25.0 implements `QueryRawEvents`**, an `IQueryable<IEvent>` over the raw events, on JasperFx 2.97.0 and
Weasel 9.47.1, with jasperfx#1087's required members on a missing aggregate from JasperFx 2.96.1 and Bobcat's
Supervisor at 1.0.0.

**1.24.1 moves to JasperFx 2.95.1**, which put `RegisteredShardNames()` back to startable shards only after
2.95.0's composite members made Wolverine start an agent per member. `AllAsyncProjectionShardNames()` follows it,
and `AllAsyncProjectionShardNames(includeCompositeMembers: true)` keeps the members for accounting.

**1.24.0 implements everything JasperFx 2.95.0 added** (from 2.94.0), the CritterWatch 1.1 checklist
[#475](https://github.com/JasperFx/fisher/issues/475), and closes [#372](https://github.com/JasperFx/fisher/issues/372).
A metadata filter on a type that does not capture the column is refused rather than ignored (jasperfx#1077), and
each descriptor says whether its index and duplicated-field lists are complete and which metadata its table
captures (jasperfx#1081). `ExplainDocumentQueryAsync` runs `EXPLAIN QUERY PLAN` over the exact page statement a
query builds (jasperfx#1078). `QueryStreamStatesForAllTenants()` reads every tenant's streams from one file, and
`StreamState.TenantId` is populated and translatable (jasperfx#1079). `AggregateDocumentJsonAsync` rebuilds a
projected document from its stream as Fisher would store it (jasperfx#1082). `AllAsyncProjectionShardNames()`
lists composite members, matching the new `RegisteredShardNames()` (jasperfx#1080). A `Contains()` over more than
1,000 values binds one JSON array instead of a parameter per value, and an enum array's `Contains()` translates on
net10.0, where C# 14 binds it to the three-argument `MemoryExtensions.Contains`.

**1.23.0 implements everything JasperFx 2.94.0 added** (from 2.93.0), the three CritterWatch asks
jasperfx#1070, #1071 and #1073. `DocumentTypeRef.IsSoftDeleted` reports each type's delete style, with a
sub-class reporting its root's. `PreviewDocumentJsonAsync` is a dry run of the diagnostics save: the same
deserialize and id check, then the store's serializer, with nothing read or written.
`IReadOnlyEventStore.QueryEventData<T>()` is an `IQueryable<T>` over the event bodies of one type, built on
the same provider base as `QueryStreamStates()` and the member factory `QueryEventDataAsync` already used.
`EventDataQueryCompliance` is newly enrolled: 63 of 64, 762 shared tests, 2795 tests green.

**1.22.0 implements everything JasperFx 2.93.0 added** (from 2.91.0, spanning 2.92.x), in
[#472](https://github.com/JasperFx/fisher/pull/472), closing [#470](https://github.com/JasperFx/fisher/issues/470)
and [#471](https://github.com/JasperFx/fisher/issues/471). It adds the store-agnostic high-water preview and
advance on `IEventStore` (jasperfx#1031), a compare-and-set that never moves a mark backwards. That also
changes `Advanced.AdvanceHighWaterMarkToLatestAsync`, which no longer lowers a mark. Projection start floors
live in a new `fi_projection_floors` table that survives rebuilds and data cleaning, so
`SubscribeFromFirstRun()` works (jasperfx#809). The document diagnostics gain `UndeleteDocumentAsync`
(jasperfx#1059) and `OrderByMetadata` (jasperfx#1058). `ITracked` documents carry the session's metadata by
convention (jasperfx#785). Three suites are newly enrolled: 62 of 63, 747 shared tests, 2768 tests green.

**1.21.2 is a rebuild on JasperFx 2.91.0** (from 2.90.2) and Weasel 9.46.0, so Fisher ships in a matched
set with Marten 9.51.0. No Fisher behaviour changed and no compliance suite moved. 2.91.0's per-tenant
rewind (jasperfx#1025) and per-tenant high-water fix (jasperfx#1026) only apply to stores that set
`DistributesAgentsPerTenant`. Fisher does not: one file has one event sequence however many tenants share
it, and database-per-tenant runs a daemon per file. So Fisher needs no companion to marten#5700. The
release also carries the fixes merged since 1.21.1: post-commit hooks run once, after the commit
([#455](https://github.com/JasperFx/fisher/pull/455)), and an enlisted session's Hi-Lo block reservation
is refused instead of hanging ([#457](https://github.com/JasperFx/fisher/pull/457)).

**1.21.1 lets the daemon retry what 1.21.0 classified.** On JasperFx **2.90.1** (jasperfx#1019,
jasperfx#1020). 1.21.0's classifier only labelled a paused shard; the daemon's own choice between retrying a
projection's exception and dead-lettering the event still came from a list of registered types, and Fisher
registers none. So a `SQLITE_BUSY` thrown from projection code was a poison event on the first throw, and
under `SkipApplyErrors` it dead-lettered an event that would have applied fine on retry. That choice now
consults the same classifier, so BUSY, LOCKED and PROTOCOL are rethrown and a missing column still
dead-letters. `sqlite_transient_failures` pins both decisions code for code.

**1.21.0 tells the daemon which SQLite failures are worth retrying.** On JasperFx **2.90.0**.
[#443](https://github.com/JasperFx/fisher/pull/443) registers a classifier for jasperfx#1016's
`ShardFailure.IsTransient`. Microsoft.Data.Sqlite never sets `DbException.IsTransient`, so
`SQLITE_BUSY`, Fisher's most common transient fault, read the same as "no such column".
Wolverine's sweep (wolverine#4986) restarts a paused shard only when that flag is true, so on Fisher it never did.
BUSY, LOCKED and PROTOCOL are transient; IOERR, FULL and CANTOPEN are not. The retry
pipeline now retries PROTOCOL too, from the same table of codes. Shipping it closes
[#447](https://github.com/JasperFx/fisher/issues/447).

**1.21.0 also adds** a warning-free `RegisterTagType<TTag, TInner>(unwrapper)` for trimmed and Native AOT
applications, with the inferring overloads now annotated as reflection-dependent (jasperfx#1012);
`TombstoneStream` on the shared `IEventStoreOperations`, enrolled in its compliance suite (jasperfx#1014);
`IEventStore.TryDescribeDatabasesAsync` answered straight from the tenancy, so Wolverine's leader
heartbeat no longer pays for the high-water read (#440, wolverine#5002); a rebuild-mode run that fails
partway and then restarts and finishes, pinned against jasperfx#1015
([#441](https://github.com/JasperFx/fisher/issues/441)); and a guard keeping a commit that only starts
streams from reading the inline snapshot table, which Fisher already avoided three layers down and now
states where it is depended on ([#446](https://github.com/JasperFx/fisher/issues/446), marten#5671).

**1.20.2 answers `IEventStore.FindDatabaseForTenantAsync` from Fisher's own tenancy.**
[#437](https://github.com/JasperFx/fisher/issues/437), over JasperFx **2.86.0** (jasperfx#1005): a known
tenant under database-per-tenant resolves to its own file, and every tenant resolves to the one database
under conjoined or default tenancy. An unknown or suspended tenant answers `null` without provisioning
anything, through fisher#390's lookup-only path, so asking never creates or migrates a file.

**1.20.1 takes Weasel 9.42.0**, which carries nothing Fisher acts on: SQL Server advisory locks,
PostgreSQL storage parameters, and Native AOT rooting for an identity factory Fisher does not call.

**1.20.0 lets a console filter and order documents by their properties.**
[jasperfx#869](https://github.com/JasperFx/jasperfx/issues/869): `IDocumentStoreDiagnostics.QueryDocumentsAsync`
applies `Where` / `OrderBy` text through `Query<T>()` instead of refusing it, reading the stored row —
byte-exact JSON and its metadata — from the statement Fisher's LINQ provider builds, so the page, its
order and the total come from one statement. Shapes the provider would answer wrongly without saying so
are refused by name: parts of a date or time, `.Value` off a nullable member, and `<>` or `not` on a
member that can be null unless the text says what null should do. fisher#304's decimal comparison was
re-measured and is right.

**1.20.0 also bounds a stopping subscription, and changes when it redelivers.** On JasperFx **2.84.0**,
which carries jasperfx#953: a subscription's shard stopping — shutdown or a hand-over — finishes the page
in flight and leaves the queued pages to the next run, and waits for that page only as long as
`DaemonSettings.StopAndDrainTimeout` (**5 seconds** by default). A page still running then is cancelled;
its writes and its progression roll back together and it is processed again, so **a subscription whose
pages are slower than the timeout sees more redelivery — raise the timeout.**
[#434](https://github.com/JasperFx/fisher/issues/434) checked Fisher's runner against that and found one
real gap: a drain timing out after the commit cancelled the post-commit listener's token, and a listener
that honoured it gave up for good, because the committed progression meant nothing would ask again. The
post-commit listener, transaction participants and the outbox flush now run on a token the drain does not
cancel; a drain cancelled before the commit was already safe, and is now pinned.

**1.19.0 measures the last paths Native AOT had never run, and fixes the one that failed.**
[#430](https://github.com/JasperFx/fisher/issues/430): the hosted daemon, subscriptions, messages and
events raised from a projection, and raw SQL all run in a native image unchanged. A second store did not:
`AddFisherStore<T>()` builds its marker as a `DispatchProxy`, which a native image cannot create. The new
`AddFisherStore<T, TImplementation>()` takes an empty `DocumentStore` subclass the application declares
instead, and the one-argument overload refuses by name under Native AOT. On Weasel **9.41.0**.

**1.18.0 finishes Native AOT for the event store and fixes two silent cross-file and first-use gaps.**
[#412](https://github.com/JasperFx/fisher/issues/412): the async daemon, keyset cursor paging,
`Include()`, full-text ranking and projection step-through run in a native image, and so does an
aggregate keyed on a strong-typed id, through the new `Projections.Snapshot<T, TId>()` and
`Projections.LiveStreamAggregation<T, TId>()`. That last part needed two JasperFx fixes, jasperfx#942 and
jasperfx#950, the second written from here. [#415](https://github.com/JasperFx/fisher/issues/415):
`ForTenant` refuses a tenant whose database is another file, where under database-per-tenant it used to
write that tenant's rows into the session's own file. [#422](https://github.com/JasperFx/fisher/issues/422):
a full-text index is created on first use like its table, so `Search()` works on a store that never ran
the full migration. [#426](https://github.com/JasperFx/fisher/issues/426): live aggregation stamps a
strong-typed aggregate id instead of leaving it at its default. [#423](https://github.com/JasperFx/fisher/issues/423):
on JasperFx **2.80.2**, with five previously skipped mapped-version compliance facts now running (678 in
all).

**1.17.0 batches `FetchManyForWriting` and closes a lost-registration gap.**
[#374](https://github.com/JasperFx/fisher/issues/374), second half: `FetchManyForWriting` reads every
stream's version and every stream's events in two statements in total, where JasperFx's default made
two per id. Each handle still guards its own version. [#378](https://github.com/JasperFx/fisher/issues/378):
an append through a `FetchForWriting` handle no longer recreates a stream that was tombstoned after the
fetch. A missing stream row now fails a non-zero expected version, as on Polecat, so a late writer gets
a concurrency failure instead of a stream holding only its own events.
[#379](https://github.com/JasperFx/fisher/issues/379): `IEventStoreOperations` is pinned as the
interface a reflective caller resolves `FetchLatest<T>` from under Native AOT. Fisher needed no new
type; the remaining change is in Wolverine.Fisher.

**1.16.0 takes JasperFx 2.79.1.** [#375](https://github.com/JasperFx/fisher/issues/375):
`IDocumentStoreDiagnostics.DocumentTypesAsync` lists every sub-class registered under a hierarchy root,
right after the root and naming it in `DocumentTypeRef.RootTypeName`, so a console's type picker can
offer what the reads already accept. [#374](https://github.com/JasperFx/fisher/issues/374), first half:
the store-agnostic `IDocumentReadOperations.LoadManyAsync` is one `json_each` statement rather than
JasperFx's one-load-per-id default — Fisher's own `params` overloads never implemented it. On JasperFx
**2.79.1** / Weasel **9.36.0**.

**1.15.0 grows the document diagnostics surface into something a console can edit through, and fixes
two reads that disagreed with themselves.** [#364](https://github.com/JasperFx/fisher/issues/364) /
[#365](https://github.com/JasperFx/fisher/issues/365): `IDocumentStoreDiagnostics` implements JasperFx
2.77.0's grown contract — rows carry their version, tenant and soft-delete state, database-per-tenant
reads the tenant's own file, and the new `IDocumentStoreDiagnosticsWriter` saves and deletes through a
session, with the expected version checked under Fisher's own write lock.
[#368](https://github.com/JasperFx/fisher/issues/368): `DocumentQueryOptions.AllTenants` (JasperFx
2.78.0) reads every tenant's documents in one paged query, fanning out across tenant databases.
[#369](https://github.com/JasperFx/fisher/issues/369): a projected `IRevisioned` document's revision is
now its stream version, so `LoadAsync` and a LINQ `Select` of `Version` agree — before, the column
counted writes. [#361](https://github.com/JasperFx/fisher/issues/361): a LINQ `Select` of a `Uri`,
`TimeSpan`, `DateOnly`, `TimeOnly` or string-stored enum no longer throws.
[#362](https://github.com/JasperFx/fisher/issues/362) / [#363](https://github.com/JasperFx/fisher/issues/363)
wire two new compliance facts. On JasperFx **2.78.0** / Weasel **9.36.0**.

**1.14.0 finishes strong-typed identifiers in LINQ and answers two new JasperFx contracts.**
[#356](https://github.com/JasperFx/fisher/issues/356): a wrapper registered with `RegisterValueType`
is now **serialized as the primitive it wraps**, so a wrapper-typed member that is not the identity can
be filtered, ordered, projected and matched with `Contains` like the primitive itself. Rows written in
the old `{"value":…}` shape still load, so registering on a live store needs no migration; unregistered
wrappers and types with their own `[JsonConverter]` keep their shape.
[#351](https://github.com/JasperFx/fisher/issues/351): `Select(x => x.Id)` over a strong-typed id no
longer throws `InvalidCastException`. [#354](https://github.com/JasperFx/fisher/issues/354):
`IEventStore.HasEventStore` answers honestly for a document-only store, and `CompactStreamAsync` takes a
tenant. ⚠️ [#353](https://github.com/JasperFx/fisher/issues/353): a document store's
`IDocumentStoreUsageSource.Subject` / `SubjectUri` is now the store (`fisher://{store}`), matching the
event side, rather than the database file — two stores in one file were indistinguishable, and a
consumer keyed on the old file URI sees a new value.
[#329](https://github.com/JasperFx/fisher/issues/329): every test that waits on the daemon shares one
ceiling, raised on CI. On JasperFx **2.76.0** / Weasel **9.36.0**.

**1.13.0 is a first-use and tenancy wave, and two of its changes refuse at startup what used to fail
silently.** [#333](https://github.com/JasperFx/fisher/issues/333): the event tables are created on
first use, as document tables have been since #74 — the first append on a fresh file failed with
`no such table: fi_streams` under every `AutoCreate`, which is how a CritterWatch console failed every
message it handled. [#332](https://github.com/JasperFx/fisher/issues/332): the monitoring reads answer
"no results" rather than throwing on a store whose schema has not been applied yet.
[#335](https://github.com/JasperFx/fisher/issues/335): conjoined events projected into a single-tenant
aggregate document are **refused when the store is built** ("Tenancy storage style mismatch", as
Marten does) — two tenants sharing a stream id folded into one row, silently, and the guard found an
existing test doing exactly that; the rest of the issue's list is now pinned by tests.
[#334](https://github.com/JasperFx/fisher/issues/334): EF-backed projections write and scope by tenant,
accept a `(TenantId, Id)` key, and refuse an entity that cannot carry a tenant.
[#325](https://github.com/JasperFx/fisher/issues/325): measured on a Windows runner rather than argued,
`*DEFAULT*.db` could not be opened, so directory tenancy did not work on Windows at all; the default
tenant's file is `(default).db` now, an existing `*DEFAULT*.db` keeps being used, and a path-filtered
Windows workflow keeps it true. [#337](https://github.com/JasperFx/fisher/issues/337) asserts the source
generator is attached in every project that needs it and smoke-tests the **packed** nupkg as a consumer
would; [#329](https://github.com/JasperFx/fisher/issues/329)'s non-stale timeout now says what each
lagging agent last reported; [#345](https://github.com/JasperFx/fisher/issues/345) turned out to be stale
files from interrupted runs, and the leak check can now tell. On JasperFx **2.75.2** / Weasel **9.35.2**.

**1.12.0 is a correctness wave, and three of its nine items were silently wrong rather than
missing.** [#304](https://github.com/JasperFx/fisher/issues/304): a LINQ comparison against a
`decimal` member returned the wrong rows — `>` and `==` matched nothing and `<` matched everything,
with no error either way, because the provider binds a raw `decimal` as TEXT and SQLite orders every
number below every string. [#318](https://github.com/JasperFx/fisher/issues/318): a tenant id was
concatenated into a file path unchecked, so `LightweightSession(tenantId)` could create a database
outside the configured directory. [#303](https://github.com/JasperFx/fisher/issues/303): `AddFisher`
never registered `IDocumentStoreDiagnostics` or `IDocumentStoreUsageSource`, so a monitoring console
read the document half of a Fisher store as *empty* rather than as unavailable.

The rest close things that were already suspected. [#311](https://github.com/JasperFx/fisher/issues/311)
had been one unreproduced intermittent with two candidate mechanisms; the mechanism is now confirmed
deterministically — a connection returned to the pool carrying a transaction the wrapper had lost
track of — and closed at the source. [#305](https://github.com/JasperFx/fisher/issues/305) was filed
to *confirm* that Fisher disposed an EF-backed projection's `DbContext`; it does, on the async path,
and the confirmation found the inline path leaking one per commit, with
[#319](https://github.com/JasperFx/fisher/issues/319) closing the accumulation behind it.
[#307](https://github.com/JasperFx/fisher/issues/307) and
[#321](https://github.com/JasperFx/fisher/issues/321) adopt two exceptions JasperFx 2.74.0 lifted —
and both lifts took **Fisher's** type as the canonical shape, over Marten's and Polecat's.
[#302](https://github.com/JasperFx/fisher/issues/302) documents unit testing an event-sourced handler
with the new store-agnostic `StubEventStream<T>`, framed for Fisher rather than copied from the
siblings: the usual "avoid paying for a database" pitch argues against Fisher's own best feature.

**1.11.0 finishes the search wave and empties everything that was actionable.**
[#289](https://github.com/JasperFx/fisher/issues/289) gave the hybrid search's text leg per-column
weights, on the shared `HybridSearchOptions` (jasperfx#854, JasperFx **2.72.0**) so all three stores
read one definition — Fisher honours them; Marten and Polecat refuse a non-null value BY NAME rather
than ignoring it, because a silently unweighted ranking still looks like an answer.
[#288](https://github.com/JasperFx/fisher/issues/288) widened the unsupported-vector-type refusal to
all nine accepted types, with the message now DERIVED from the list rather than hand-written beside
it. [#284](https://github.com/JasperFx/fisher/issues/284) closed with no Fisher code at all: the
Event Model name default was reading the wrong `ServiceName`, fixed upstream in wolverine#4448 and
shipped in **Wolverine 6.38.0**, so all three stores inherit it.

**1.10.0 is where store identity stopped being wrong in two places at once.**
[#279](https://github.com/JasperFx/fisher/issues/279): `IEventStore.Subject` was the *database* uri,
so two logical stores in one file — the layout `AddFisherStore<T>` exists to support — answered an
identical Subject; and `Identity` was built from `DatabaseSchemaName`, so it ignored the one property
documented as making stores distinguishable. Both are keys a monitoring tool uses: CritterWatch
resolves every explorer read through the Subject and builds shard progression ids from it, so
co-located stores clobbered each other's recorded progress. Now `fisher://{storename}`, matching
Polecat's spelling exactly.

⚠️ **Breaking for anything persisting a Fisher store's `Subject` or `Identity`** — which is the point
of the change rather than a side effect, since both were unusable as keys.

**[#280](https://github.com/JasperFx/fisher/issues/280) is the actual fix for #271, two releases
later.** The store-derived Event Model source fell back to the literal `"EventModel"` — the one
default guaranteed to be wrong for every host. Every other contributor to a canvas defaults to
something meaningful: Wolverine's chains and HTTP endpoints to the service name, a Bobcat
spec assembly to its own name. So the overwhelmingly common host — Wolverine plus one store —
assembled two models out of the box, and every host had to restate a name it had already declared.
The chain is now `EventModelName` → `ServiceName` → the literal.

⚠️ **That `ServiceName` is `JasperFxOptions`', and it took #284 to notice Wolverine does not set it.**
Wolverine names its own model from `WolverineOptions.ServiceName` and only ever read *from* JasperFx,
so a host naming its Wolverine service left the JasperFx side at the entry assembly name and the
canvas split in two regardless. It looked right only where the assembly name and the service name
coincide. Fixed upstream in wolverine#4448 rather than here — Fisher does not reference Wolverine, so
the alternative was a loose type lookup repeated in all three stores — which means #284 needs no
Fisher change and closes when that ships.

The history behind that is worth keeping, because it took three goes to find the real defect.
[#271](https://github.com/JasperFx/fisher/issues/271) surfaced as a consuming project's spec suite
going 18/18 → 15/18 on a version bump alone, with `Expected exactly one assembled model, but got
[Stoat, EventModel]` — a message naming neither Fisher nor the line that caused it. 1.8.0 answered it
with an optional `eventModelName` parameter on every registration overload;
[#276](https://github.com/JasperFx/fisher/issues/276) replaced that within hours with
`StoreOptions.EventModelName`, because an optional parameter on an existing public method breaks
**binary** compatibility — it binds at the call site — and on Marten was not additive at the *source*
level either, an optional string on the parameterless `AddMarten()` outranking
`AddMarten(connectionString)` for a lone string argument. **1.8.0 is unlisted.** Both of those fixed
the symptom; #280 fixed the default.

⚠️ Also breaking, quietly: a host that had settled on the literal `EventModel` now contributes to its
service's canvas instead. Set `StoreOptions.EventModelName` to keep the old name.

**The same traps were on both siblings**, and all three now agree: Marten
(JasperFx/marten#5405, JasperFx/marten#5409) and Polecat (JasperFx/polecat#618) moved the same way,
which is what keeps store-agnostic docs and samples reading alike.

[#265](https://github.com/JasperFx/fisher/issues/265) is done, and it is why this line can be
trusted: `scripts/check_roadmap_status.py` holds the region below to the real open-issue set at
release prep. It caught this very sentence within seconds of landing — merging it closed the issue
the region still named — which is the failure it exists for, happening immediately.

**The vector trio is complete.** [#241](https://github.com/JasperFx/fisher/issues/241) made a declared
embedding member searchable, [#262](https://github.com/JasperFx/fisher/issues/262) fused that leg with
full text by reciprocal rank fusion, and [#261](https://github.com/JasperFx/fisher/issues/261)
*produces* the embedding from an event stream — so the vector a document carries is no longer the
application's to maintain on every write path.

Natural keys reached parity with Marten 10 for 2.0 GA (#679, #688): mapped keys, the versioned fetch by key,
`FetchManyForWriting` and batched fetches by key, and nullable keys. The exclusive methods now hold the file's write
lock until the commit (#689).

Since 2.0.0-rc.5, main also translates `CompareTo()` in LINQ as Marten 10 does
([#730](https://github.com/JasperFx/fisher/issues/730)) and takes `[SoftDeletedMetadata]`, Marten 10's name, beside
`[IsSoftDeletedMetadata]` ([#731](https://github.com/JasperFx/fisher/issues/731)), and `[SoftDeletedAtMetadata]`, the
name Marten 10 and Polecat 6 use, beside `[DeletedAtMetadata]` ([#734](https://github.com/JasperFx/fisher/issues/734)).
The shared-file tenancy guard now compares the file a connection string opens rather than its text
([#726](https://github.com/JasperFx/fisher/issues/726)), and holds a dynamic tenancy to the same rules, at startup for
the tenants a source already knows and at every registration after that
([#733](https://github.com/JasperFx/fisher/issues/733)), and gives runtime tenants sharing a file one database between
them, as configured tenants have ([#737](https://github.com/JasperFx/fisher/issues/737)). `AddFisherAsyncDaemonHealthCheck`
now registers the projection-lag health check JasperFx 3.22.0 shares with Marten and Polecat
(`ProjectionLagHealthCheck`, jasperfx#1359), keeping its names, tags and public types, and
`ProjectionLagHealthCheckCompliance` is enrolled ([#736](https://github.com/JasperFx/fisher/issues/736)).

<!-- open-issues -->
<!-- Everything open goes in here and nothing that is closed, because scripts/check_roadmap_status.py
     holds this region to the real set at release prep (fisher#265). What a release FINISHED belongs
     in the Status block too — just outside these markers. -->

What is left is six items: one for 2.1, one LINQ item the 2.4.0 batch leaves open, and four adoption and parity items for the next train.

[#643](https://github.com/JasperFx/fisher/issues/643): the projection backfill seam JasperFx 3.7.0 added to
`IEventStore`. The event-range marks and the stored-event rewrite are done. The backfill itself is deferred: Jeremy is
holding projection backfill, so #648 was reverted, and `BackfillCompliance` is excused until it lands, as it is on
Marten and Polecat.

[#804](https://github.com/JasperFx/fisher/issues/804): the rest of #800. The 2026-12-25 sweep translates `Equals()`
calls, captured nullable guards and `Contains` over a static collection, and their shared facts run again. A join of a
join is still translated where a shared fact expects it refused, and refusing it would take away Fisher's chained
joins, so that one is Jeremy's call. The rest are features Fisher refuses cleanly where Marten and Polecat translate
them: chained string methods, ordering after a `Select`, a composite `GroupBy` key, and a `Select` or projected-shape
predicate after a join.

[#811](https://github.com/JasperFx/fisher/issues/811): adopt shared code that has already been lifted into JasperFx,
`CompositeProjectionSource` first.

[#814](https://github.com/JasperFx/fisher/issues/814): take JasperFx 3.39, enrolling its new shared suites, the
`ForTenant` read scope, rollout compliance and `DatabaseDescriptor.Port`.

[#815](https://github.com/JasperFx/fisher/issues/815): adopt JasperFx.Events.AspNetCore for Fisher.AspNetCore's ETags,
conditional responses and cursor pages.

[#816](https://github.com/JasperFx/fisher/issues/816): projection rollouts on Fisher (`StartWhenReleased`,
`KeepPriorVersion` and build slots), for marten#6420 parity.

<!-- /open-issues -->

Done on main for 2.1: [#109](https://github.com/JasperFx/fisher/issues/109) (composite members that didn't change keep
their tables, `CompositeKeepUnchangedMembersCompliance` enrolled), [#750](https://github.com/JasperFx/fisher/issues/750)
(the event metadata flags' XML docs), [#752](https://github.com/JasperFx/fisher/issues/752) (union-typed events
documented) and [#727](https://github.com/JasperFx/fisher/issues/727) (runtime-async on again for `net11.0`, held there by
the `ready-to-run` lane, `smoke/ready-to-run-consumer`, rather than by a fix to dotnet/runtime#137734).

The release train's one follow-up, [#543](https://github.com/JasperFx/fisher/issues/543) (three
`fetch_for_writing_compliance` facts red over what `Append`'s expected version means), was already fixed when it
was filed: it was reproduced at d542e92, and #537's `EventOperationsBase` adoption made the argument the version
*after* the append. All 21 facts pass on JasperFx 3.3.0, on both frameworks.

[#530](https://github.com/JasperFx/fisher/issues/530) finished on JasperFx 3.3.0: with `StreamIds` lifted
(jasperfx#1172), `StreamLockedException` was the last Fisher subclass of a shared event exception, and it is gone.
[#546](https://github.com/JasperFx/fisher/issues/546) closed without a code change: the row readers keep
`Guid.Parse(GetString)`, because Microsoft.Data.Sqlite has no allocation-free TEXT read (CLAUDE.md, "Row readers").

[#243](https://github.com/JasperFx/fisher/issues/243) and
[#245](https://github.com/JasperFx/fisher/issues/245) are both done — `GetProjectionStatusesAsync` at
all three scopes with a `State` that can be honest, and the Guid optimistic-concurrency guard seeded
from the document rather than only from the session that read it. #245 is the one worth remembering:
it was filed as a question with evidence rather than a confirmed bug, and the evidence was right —
`UseOptimisticConcurrency()` refused every legitimate cross-session write, which is the workflow the
feature exists for, and Fisher passed fifty compliance suites throughout. The suite that would have
caught it, `GuidOptimisticConcurrencyCompliance`, did not exist for **any** store until jasperfx#819;
it is enrolled now.

[#189](https://github.com/JasperFx/fisher/issues/189) is an unreproduced `Fisher.AspNetCore.Tests`
failure — 12 of 36 on one loaded host, green on retry, with the failing test names never captured.
Three hazards have been removed since — the project's only wall-clock budget, its only
sync-over-async call, and four `Fisher.Tests` classes that disposed an async daemon without stopping
it — and **65 runs under three-, four- and twelve-way load have not reproduced it**, so it stays open
on evidence rather than on work outstanding. The daemon one is the interesting find and it points
*away* from this issue: the project that flaked was already stopping its daemons.
[#109](https://github.com/JasperFx/fisher/issues/109) is the downstream half of
[jasperfx#684](https://github.com/JasperFx/jasperfx/issues/684), and it got *more* blocked rather than
less: analysis on that epic found the stage graph does not record enrichment edges, so the
no-dependency gate the issue rests on is not decidable from configuration today, and it closes on an
unanswered question. Fisher's half cannot be specified until that settles.

One upstream issue is outstanding:
[jasperfx#712](https://github.com/JasperFx/jasperfx/issues/712) promotes seven of
`event_store_usage.cs`'s nine tests into the shared suite.

[jasperfx#732](https://github.com/JasperFx/jasperfx/issues/732) — shared coverage that a store
registers a reachable `IProjectionCoordinator` — **shipped in 2.64.0 and Fisher is green on it.**
It was filed because of fisher#138, where Fisher registered only an `IHostedService` over a class
implementing nothing else and both documented routes to the running daemon failed while all 37 suites
passed. Its pause/resume fact targets exactly the `StartAsync` bug that had.

Three upstream issues were **found** by enrolling the 2.64.0 wave and implementing upcasting against
it. [jasperfx#779](https://github.com/JasperFx/jasperfx/issues/779), a suite bug, is already in
2.65.0. The other two are fixed and merged upstream but missed that cut, so five facts are red on
Fisher until the release after it — see HANDOFF.md's "Red" section, which names them:

- [jasperfx#778](https://github.com/JasperFx/jasperfx/issues/778) is the interesting one: a real
  `JasperFx.Events` bug where an `Archived` event the aggregate applies nothing for did not archive
  its stream *on any store*.
- [jasperfx#787](https://github.com/JasperFx/jasperfx/issues/787) is `UpcastingCompliance`'s raw-JSON
  fact assuming a property casing, which made it pass on Marten and fail on Polecat and Fisher.

Two filed since 1.0.5 have already **shipped**.
[jasperfx#718](https://github.com/JasperFx/jasperfx/issues/718) is in 2.59.0 — the identity-less
boundary aggregate is now in `DcbTagQueryAndConsistencyCompliance`, so 1.0.5's #135 fix is held by a
cross-store guard rather than by Fisher's own tests. And
[polecat#521](https://github.com/JasperFx/polecat/issues/521), the sibling bug that fix turned up, is
in Polecat 5.21.0, so `[BoundaryAggregate]` now means the same thing on both stores.

**1.0.7** is a dependency bump and nothing else — JasperFx **2.59.0 → 2.61.0** and Weasel
**9.27.0 → 9.29.0**. No production change, no test change, no new public API.

The JasperFx side crosses two releases, and **the compliance delta is genuinely nothing**: the suite
is byte-identical between 2.59.0 and 2.61.0 — same 39 files, no content change in any of them, and the
same 333 facts. That was established by diffing the extracted `contentFiles` rather than the file
list, which is the check that actually settles it — 2.49.0 is the precedent for a bump whose suite
*list* was unchanged while an existing suite gained tests and demanded real production work.
Enrollment stands at 37 of 39 suites and 329 tests.

**1.0.6** is one real bug fix, a dependency bump, and three monitoring-and-hosting gaps that were all
silent in the same direction. No new public API; nothing in it changes what an existing call does.

[#139](https://github.com/JasperFx/fisher/issues/139) is the bug, and it produced a **wrong read
model** rather than an error: on a single-tenanted store, events whose tenant ids disagree were sliced
per tenant by an async single-stream projection and folded into several partial aggregates instead of
one. Only the async daemon was affected — live and inline aggregation fold the same events correctly,
which is why it stayed invisible. Marten fixed its half by overriding `BuildSlicer` in its own
`SingleStreamProjection`; Fisher's is an empty class body, so it never had it.
**The right fix was to wait**: [jasperfx#723](https://github.com/JasperFx/jasperfx/issues/723) hoisted
the decision into the shared base, so Fisher's whole side is answering `IEventTenancySource` on the
session — one member, on the one session class, covering every path including tenant scopes. Copying
Marten's override would have reproduced exactly what jasperfx#649 was filed about.

[#138](https://github.com/JasperFx/fisher/issues/138) is the running daemon being unreachable.
`AddAsyncDaemon` registered only an `IHostedService` over an internal class implementing nothing else,
so **both** documented routes failed and store-agnostic code could drive Marten's and Polecat's daemons
and not Fisher's. It now registers JasperFx's `IProjectionCoordinator` — that interface rather than a
Fisher-local sub-interface, since both siblings' local ones add no members and are historical.
`Advanced.ResetAllDataAsync` pauses a hosted daemon around the wipe, **a deliberate divergence from
Marten**, taken because the alternative was unreachable rather than merely manual: until this landed
there was no handle on the running daemon, so the caller this method overwhelmingly has could not have
paused it by hand.

[#141](https://github.com/JasperFx/fisher/issues/141) and
[#142](https://github.com/JasperFx/fisher/issues/142) are both "Fisher never read `JasperFxOptions`".
`EnableAdvancedTracking` is the one switch a CritterWatch host throws and it lit up two stores of
three; the application-assembly reuse warning is one JasperFx detects and explicitly leaves consumers
to surface, and Fisher surfaced nothing. Both are read in `Configured`, which is **one** call site
where the siblings need two, because every Fisher registration path already funnels through it.
#142 needed no startup activator in the end, which is what its own issue assumed and weighed against
declining — `Configured` already runs once per store with the container in hand.

**Three of the four were invisible to a full compliance enrollment**, which is the through-line worth
keeping: Fisher passed all 37 suites throughout. That is now filed as a pattern
([jasperfx#732](https://github.com/JasperFx/jasperfx/issues/732)) rather than as three more fixes.

**1.0.5** is one behaviour fix, its coverage, and a documentation correction. No new public API, and
nothing in it changes what an existing call does.

[#135](https://github.com/JasperFx/fisher/issues/135) is `[BoundaryAggregate]`: a DCB aggregate
reached only through a tag boundary is keyed to no stream, and Fisher required a `Guid Id` from it
anyway — telling its author to add a member the model has no use for, in a message about single
stream aggregates that was accurate for a different aggregate. `AggregateIdentity.ResolveIdType` now
treats JasperFx's marker as an explicit opt-out and answers `string`, the vestigial `TId` the source
generator already keys such a type's evolver on. The marker stays the whole exemption; an unmarked
identity-less aggregate is still refused, and the refusal now names the boundary case.

**The issue's premise about the sibling did not survive checking, and the correction is the useful
part.** #135 filed this as a Fisher-only divergence because Polecat's DCB page documents the marker
as the cross-stack answer. Polecat's *source* never mentions it: an identity-less boundary aggregate
throws there too, out of `DocumentMapping`'s constructor. Reproduced against Polecat 5.20.0 rather
than inferred, and filed as [polecat#521](https://github.com/JasperFx/polecat/issues/521). So Fisher
is the **first** store to honour it, and what closed is a gap against the attribute's documented
contract rather than against a sibling's behaviour.

**Why it went unnoticed in both stores, which is the part worth keeping.** `FetchForWritingByTags`
folds an aggregate only when the query *finds events*, so a boundary over an empty result — the
ordinary "this must not exist yet" assertion — succeeded regardless. A suite exercising only that
path is green over a model that throws on first real use, and the shared suite exercises nothing
else here, every DCB aggregate in it happening to carry an identity
([jasperfx#718](https://github.com/JasperFx/jasperfx/issues/718)). Fisher's own coverage folds with
events present, and was verified by reverting the fix: five of seven tests fail, and the two that
survive are exactly the empty boundary and the refusal.

[#133](https://github.com/JasperFx/fisher/issues/133) is the coverage that found #135 rather than a
fix — concurrent appends guarded by one DCB boundary must serialize to a single winner, ported from
[marten#5300](https://github.com/JasperFx/marten/issues/5300) and
[marten#4591](https://github.com/JasperFx/marten/issues/4591), which caught real bugs in both
siblings. **Fisher passes all three from the outset**, and the fixture exists to keep it that way:
the check runs inside `BEGIN IMMEDIATE` and SQLite admits one writer per file, so the check-then-act
is genuinely serial rather than merely looking it. Both properties the argument rests on are what a
later change could quietly remove.

**1.0.4** is the JasperFx **2.56.0** / Weasel **9.27.0** bump plus the three issues that Marten→Fisher
migration left open. No new public API; nothing in it changes what any existing call does.

The bump crosses three JasperFx releases and **the entire compliance delta is one test**, which is the
one worth having: [jasperfx#700](https://github.com/JasperFx/jasperfx/issues/700) adds
`usage_describes_the_registered_projections` to `EventStoreExplorerCompliance`, so 1.0.3's #120 fix is
now held by a cross-store guard rather than by Fisher's own tests. Fisher passed it unchanged. No seam
member was needed — `ComplianceStoreConfig` and `IComplianceStoreRegistrar` are byte-identical across
2.54.0, 2.55.0 and 2.56.0, and the core's public surface moved only in `EventModeling`, which Fisher
references nowhere. Weasel moves in lockstep as its pin comment requires.

[#122](https://github.com/JasperFx/fisher/issues/122) is the shared-published-type teardown hazard
#120 turned up: teardown clears *the whole of* every table a projection publishes into, so two
projections publishing one document type share a `fi_doc_*` table and rebuilding either wipes both.
Marten behaves identically and the semantics are unchanged — what is added is that the store now says
so, at rebuild time, naming the table and the other projections. **Writing the test corrected the
remedy.** The issue and its reporter both assumed "rebuild them together" was the answer; there is no
such operation, since every `RebuildProjectionAsync` overload names one projection, so "together" is
one after the other and the second teardown discards what the first rebuild wrote. `RewindSubscriptionAsync`
is what actually works, because it replays onto the rows that are there instead of clearing first, and
that is where the warning and the docs now point.

[#126](https://github.com/JasperFx/fisher/issues/126) is regression guards for two Marten patching
bugs ([marten#5290](https://github.com/JasperFx/marten/issues/5290),
[marten#5295](https://github.com/JasperFx/marten/issues/5295)), **neither of which exists here** —
`PatchExpression.PathOf` resolves through the same member machinery the LINQ provider uses, and a
duplicated field is a `VIRTUAL` generated column that cannot drift from `data`. Half the request was
already covered; what was genuinely missing is `[JsonPropertyName]`. The experiment is the reason the
file earns its place: replacing `PathOf` with marten#5290 exactly — the CLR name under a camelCase
transform — leaves **all 23 existing patching tests passing** and fails three of the new ones.

[#124](https://github.com/JasperFx/fisher/issues/124) removes an endorsement the rest of the
documentation argued against: **Fisher is not a test double for Marten or Polecat.** The divergence
list two sections above it is headed "the ones that compile and then behave differently", which is
precisely a stand-in's failure mode, and several of those divergences — the exclusive methods, the
revision guard, `QueryForNonStaleData`, ordinal string comparison, inner-side join predicates — are
what integration tests exist to cover. Both pages said it, not just the one the issue named. The
compliance claim in README and HANDOFF now says what it means: the shared suite pins **API
portability, not behavioural equivalence.**

**1.0.3** is two bugs found by one Marten→Fisher migration, both of which answered a question
wrongly rather than failing.

[#119](https://github.com/JasperFx/fisher/pull/119) is the sharper one: an inline projection read
`IEvent.Timestamp` as `DateTimeOffset.MinValue`, so every read model recording it baked in a
year-0001 date — and because replay reads the column while the envelope was only hydrated on read
paths, **the same projection produced different documents inline and rebuilt**. Silent until somebody
looked at a date. `AppendPlanner.ApplySessionMetadata` now stamps the timestamp from
`EventGraph.TimeProvider` and `FisherQuickAppendEventsOperation` persists that value instead of the
column default; both halves are needed, since stamping alone leaves the two views a clock apart. This
is the cost CLAUDE.md already predicted for not being able to use `StreamAction.PrepareEvents` coming
due, and it carries a trade now written down there: with inline projections registered the reading is
taken outside the write lock, so `fi_events.timestamp` is no longer strictly monotonic with `seq_id`
across streams. Same-stream ordering is untouched, Marten resolves it identically, and it cannot be
had both ways. Reported and fixed by @kebin.

[#120](https://github.com/JasperFx/fisher/issues/120) is `projections list` answering "No projections
in this store." for a store with twenty of them, and `projections rebuild` matching none:
`TryCreateUsage` never populated `usage.Subscriptions`, which is what both commands read. The fix is
one line — `Options.Projections.Describe(usage, this)`, already implemented upstream and already
satisfied by Fisher's own two projection source types — and that is the uncomfortable part rather
than the reassuring one, because nothing about the omission was dialect-specific and so nothing
prompted anybody to look. Every member of `EventStoreUsage` is a list or nullable starting empty, so
an unfilled slot reads as *the store has none* rather than as "not described"; the whole descriptor
was therefore audited alongside the reported member. `RegisteredEventTypes`, `TagTypes` /
`DcbTagTypes`, both projection error policies, `EventMetadata` and `MaxEventSequence` are now
populated too. That last one means something different here than on either sibling: the gap between
it and the high-water mark is what CritterWatch#150's second signal renders, and on Fisher there can
never be one, because one writer per file plus `BEGIN IMMEDIATE` makes committed sequences
contiguous.

Neither was catchable by the shared compliance suite, which asserted on `usage.Events` alone and has
no coverage of envelope metadata inside an inline projection.
[jasperfx#700](https://github.com/JasperFx/jasperfx/issues/700) closed the first half of that and
shipped in 2.56.0, which 1.0.4 takes.

**1.0.2** is Weasel **9.25.1**, and it exists because of what the 9.25.0 bump removed rather than
what 9.25.1 adds. Fisher carried a `DocumentTable.ConfigureQueryCommand` override for
[weasel#426](https://github.com/JasperFx/weasel/issues/426), which had shipped in 9.24.0 — so the
override was a release stale, and 9.25.0 then added a fifth statement (triggers) to the metadata query
it copies. The override and the reader that consumes it are one contract, so a consumer on 1.0.1 who
took Weasel 9.25.0 transitively got `ArgumentOutOfRangeException` from `readForeignKeysAsync` on any
document type with a foreign key. Removed on `main`, released here.

9.25.1 rather than 9.25.0 because upstream's own upgrade page now leads with a warning to skip
9.25.0: a length rule on local identifiers refused conventional schemas whose primary key constraint
names were merely long (weasel#485, weasel#486), and the quiet half aborted a projection's schema
application so the daemon then failed against storage that had never been created. **Fisher itself is
not exposed to that** — verified rather than assumed, by applying a schema with a ~140-character index
name on both 9.25.0 and 9.25.1: Fisher emits an inline `PRIMARY KEY` with no named constraint, so the
rule has nothing of Fisher's to reject. Taking 9.25.1 is still right, because a Fisher application's
*own* Weasel-managed schema is not Fisher's to vouch for.

**1.0.1** is the JasperFx **2.53.0** bump and two fixes it turned up.
[#108](https://github.com/JasperFx/fisher/issues/108) is the reason for the bump:
[jasperfx#683](https://github.com/JasperFx/jasperfx/issues/683) adds
`IProjectionStorage.IsThreadSafe`, and `EfCoreProjectionStorage` returns false, so the daemon applies
a range's slices one at a time rather than through `AggregationRunner`'s ten-wide block. A
`DbContext` is not thread-safe and the storage's own lock does not close it — a lock serializes each
individual call, but between two calls one thread's aggregation mutates entities that another
thread's `Entry()` is running `DetectChanges` over. Two things were measured rather than assumed:
Fisher genuinely is called ten-wide (9 concurrent calls observed), and Fisher is much harder to break
than Marten was, because that lock absorbs the simultaneous-call corruption Marten reported —
15,000 slice applications over a forced ten-wide run produced no exception at all. So the lock stays
and the declaration is what closes it.

[#111](https://github.com/JasperFx/fisher/issues/111) fell out of writing that fix's test: only
`Snapshot<T>` carried the `HasProviderFor` guard, so a type registered with `ProjectToEfCore` and
projected through `Projections.Add` was mapped anyway and got a stray, empty `fi_doc_` table beside
the EF table it actually writes to. `Add` is the only door for a multi-stream projection, so that was
every EF-backed one. Silent in both directions — the projection works, because storage resolution
checks the registry first, and the table sits in the schema forever.

The release also carries two documentation repairs and the thing that should stop the second one
recurring. [#107](https://github.com/JasperFx/fisher/issues/107) is that HANDOFF.md's deliberate-gaps
list still described composite projections and database-per-tenant as absent, months after both
shipped — understating Fisher in the document the README points at as the public account of what it
does not do. The sweep found worse rot in the compliance scoreboard than in the gaps list it was
filed about: it claimed "2.49.0 ships 32 suites, 275 tests" while its own header already said 2.51.0.
Those numbers are now checked by CI (`scripts/check_scoreboard.py`) against the TRX reports on every
run, per-suite table rows and pinned versions included, so the next drift fails the build instead of
reaching a reader. It caught a mangled comment on its first run.

**1.0.0** is the release that closed the Polecat comparison. Every gap this repository knew about was
closed, the deliberate gaps in [HANDOFF.md](HANDOFF.md) became the standing account of what Fisher
does not do rather than a backlog, and the docs site began shipping with the release —
`docs.yml` matches the same `v*` tag as `publish.yml`, so a tag produces three nupkgs and
fisher.jasperfx.net from one commit. Before that coupling the site had never run and was serving
pre-0.9.0 content.

**0.9.1** is the last of the pre-1.0 fixes, and it is worth reading as a warning about what an
intermittent can hide.
`WaitForNonStaleProjectionDataAsync` decided it was done from the rows in `fi_event_progression`
rather than from the shards the store *registers* — so a shard that had not run yet was invisible, and
a store with two async projections was declared non-stale the moment the first one reached the head.
Behind `QueryForNonStaleData` that tells an application its data is current while a projection has
never run. It presented once, as a `rebuild_and_catch_up_compliance` failure on a loaded two-core CI
runner, and passed 25/25 locally in isolation — the window is the gap between one shard's first commit
and the next shard's. The same rule was broken the other way round too: with events present and no
rows at all, a store with **no** async projections waited out its timeout every time. Registered
shards are now the authority in both directions, and an orphan row from a de-registered projection is
ignored rather than waited on forever.

That is a milestone and not a finish line, so it is worth being precise about what it does and does not
mean. Every gap this repository knows about is closed; it is emphatically **not** the same as being
feature-complete against Marten, and the deliberate gaps in [HANDOFF.md](HANDOFF.md) are still gaps —
they are decisions rather than omissions, which is why they are not issues. The live work that remains
lives elsewhere: `Wolverine.Fisher` is built in the wolverine repo against
[wolverine#3907](https://github.com/JasperFx/wolverine/issues/3907), and
[weasel#426](https://github.com/JasperFx/weasel/issues/426) has since shipped. **The next issue is most
likely to come from a JasperFx release rather than from this repository** — that has been the pattern
for seven bumps, and it is what the compliance enrollment is for.

**0.8.1** is the JasperFx **2.51.0** bump. [#98](https://github.com/JasperFx/fisher/issues/98) is its
one requirement and it is entirely fixture-side: `DocumentComplianceConfig` gained a `StreamIdentity`
knob (jasperfx#672), so a document suite now *states* the stream identity it needs instead of leaving
each fixture to guess. Fisher's fixture had exactly that guess to remove — it set string identity
whenever the config declared event types, an inference that happened to be right only because
`DocumentSessionEventsCompliance` was the only suite populating `EventTypes`, and would have silently
mis-configured the first Guid-keyed event suite to arrive. Verified load-bearing by disabling it: three
of that suite's five facts fail with the stream-identity error jasperfx#672 describes.

The bump also ships two **opt-in** suites, and both contract members behind them carry throwing
defaults — which is why the bump itself builds clean, and why a store adopting neither would look
finished to the compiler.

**0.8.2** is the first of the two. [#96](https://github.com/JasperFx/fisher/issues/96) /
jasperfx#673 puts `PendingStreams` on `IDocumentSessionOperations`, so a consumer holding a session as
the shared contract can read the `StreamAction`s it has queued and not yet committed — a listener or a
pre-commit hook deciding something from the events the session is about to write, without naming a
store. Fisher had the collection and neither the spelling nor the type: `Events.PendingStreams` is
`IReadOnlyCollection<StreamAction>` over a dictionary's values against the contract's
`IReadOnlyList<StreamAction>`, and there is no `PendingChanges` facade as there is on both siblings. So
it is an explicit forward that copies — and the copy is wanted, since the native collection is a *live*
view. **Tenant scopes are included**, because the scopes' streams commit in the same transaction and
`IChangeSet` already reports the two together; the question is about the unit of work rather than about
one tenant. `PendingStreamActionsCompliance` (9 tests) enrolled, and verified load-bearing by removing
the forward: every one of the nine fails on the contract's throwing default.

**0.9.0** is the other, and it is a feature rather than a forward.
[#97](https://github.com/JasperFx/fisher/issues/97) / jasperfx#674 moved `IAggregateWriteCache` into
`JasperFx.Events`, so the three stores share one second-level snapshot cache behind `FetchForWriting`
instead of a consumer targeting all three writing one per flavour. Opt-in per aggregate type through
`Events.CacheAggregatesForWriting<T>()`, off by default, and **grade 1 only**: the cached snapshot is a
*baseline*, the stream version and every event after it are still read on every call, and the
optimistic guard is untouched — so a stale entry costs a larger fold, never a wrong aggregate.

**What a hit removes is bigger here than the issue's PostgreSQL measurements suggest, and it is a
different thing.** On the siblings the cache removes a snapshot *load*; Fisher's `FetchForWriting` folds
the stream on every call by design, so a hit removes *the fold of the history*. Two decisions are
Fisher's rather than the shared design's: nothing is written back at fetch time, because an entry
written while the caller still holds the instance defeats take-on-read and lets a second session fold
its delta onto the object the first is reading; and the version stored is the one read *before* the
unit of work, because Fisher's inline projection — unlike Marten's — leaves the fetched instance alone,
so the committed version would claim events it has not applied.
`aggregate_write_cache.the_inline_projection_leaves_the_fetched_aggregate_alone` pins that premise.
`AggregateWriteCacheCompliance` (14 tests) enrolled, and verified load-bearing by disabling the take:
exactly the two hit-count facts fail.

The 2026-08-17 wave is **0.8.0**, and it is the pattern above playing out exactly: the issue came from
a JasperFx release. [#93](https://github.com/JasperFx/fisher/issues/93) asked for Marten's binary event
serialization, and asked in the same breath for the interface to be lifted into `JasperFx.Events` so a
store-agnostic consumer writes one serializer rather than three. **2.50.0 did lift it**, so fisher#43's
Fisher-native `IEventBinarySerializer` and `[BinaryEvent]` are gone and the `JasperFx.Events` pair
replaces them — the one breaking change in 0.8.0, and the reason it is a minor rather than a patch.
Along with it: per-type registration through `Events.UseBinarySerializer<TEvent>(…)` beside the
attribute, `Events.BinarySerializer` renamed to `Events.DefaultBinarySerializer`, and `data_binary` now
**unconditional** with per-row rather than per-type dispatch — which is what makes marking a type
`[BinaryEvent]` an in-place change on a live file with no migration, and what fisher#43's design could
not do. 2.50.0's other half is jasperfx#669, an `Events` accessor on the document session contracts;
Fisher's sessions declared `Events` as their own concrete type, which does **not** satisfy a contract
member (C# interface implementation is not return-type covariant), so both tiers needed an explicit
implementation. Two new compliance suites pin both halves. On JasperFx **2.51.0** / Weasel **9.24.0**.
**All 36 compliance suites, 309 tests, green** — 30 event suites and 250 tests, plus six document
suites and 59 tests. 1305 tests green on net9.0 and net10.0.

The 2026-08-16 wave is **0.7.2**, and it emptied the tracker again.
[#88](https://github.com/JasperFx/fisher/issues/88) was a real cross-store divergence found by the
CritterWatch port — `FetchLatest<T>` synthesised a default-constructed aggregate for a stream its type
does not handle, where Marten and Polecat return null — and is the polecat#463 class.
[#81](https://github.com/JasperFx/fisher/issues/81) settled a disagreement the store had with itself:
the on-demand table path now honours `AutoCreate.None`, as `HiloSequence` already did. **That one is a
behaviour change** rather than a fix, and is the only thing in 0.7.2 that can break a store which works
today. [#89](https://github.com/JasperFx/fisher/issues/89) is the JasperFx **2.49.0** bump and
`LoadAsync<T>(object)`, the document contract's eighth operation — which is also what let #88's fix
widen to cover strong-typed aggregates.

[#68](https://github.com/JasperFx/fisher/issues/68) closed with its **first half done** — Fisher
implements the JasperFx document persistence abstractions and is enrolled in the four document
compliance suites that came with them — and its second half handed to the wolverine repo, which is
where polecat#443 and marten#5216 both closed too.

The 2026-08-12 wave closed the rest. [#67](https://github.com/JasperFx/fisher/issues/67) was
diagnosed rather than papered over: the pooled-connection release is prompt but not synchronous, which
is the first of the two possibilities that issue laid out and not the second.
[#69](https://github.com/JasperFx/fisher/issues/69) was found while investigating it — a
`[ThreadStatic]` re-entrancy guard held across an `await`, filed with the honest note that neither of
its failure modes ever reproduced. [#55](https://github.com/JasperFx/fisher/issues/55) landed a chain
of joins, which cost one new type and made the rest of the join code shorter.

Before that, the 2026-08-10 wave (#60–#66): two of those audits found real defects (#60's dead
heartbeat branch, #63's composite teardown), #62's ported matrix found two more, and #61 and #66
confirmed Fisher was already correct and now pin it. On JasperFx **2.49.0** / Weasel **9.24.0**.

Most of the issues this file tracks came out of a file-by-file comparison against Polecat on
2026-08-08, which filed [#22](https://github.com/JasperFx/fisher/issues/22) through
[#50](https://github.com/JasperFx/fisher/issues/50) and is indexed in
[polecat-gaps.md](polecat-gaps.md) — that document also records what SQLite has no equivalent for and
never will. It is context; the issues are the tracking.
[#45](https://github.com/JasperFx/fisher/issues/45),
[#34](https://github.com/JasperFx/fisher/issues/34),
[#22](https://github.com/JasperFx/fisher/issues/22),
[#23](https://github.com/JasperFx/fisher/issues/23) and
[#24](https://github.com/JasperFx/fisher/issues/24) are closed; the rest are being worked one at a time.

## The destination

**First round of JasperFx compliance tests passing — reached, and held through seven package bumps
that added fourteen suites.** `JasperFx.Events.ComplianceTests` is the shared cross-store suite Marten
and Polecat both enroll in; passing it is what makes Fisher a real Critter Stack event store rather
than a lookalike. Every event suite it ships is green — twenty-eight from 2.45.0, plus
`BinaryEventSerializationCompliance` from 2.50.0:

| Suite | Tests |
|---|---|
| `DcbTagQueryAndConsistencyCompliance` | 26 |
| `StringStreamIdentityCompliance` | 19 |
| `FetchForWritingCompliance` | 13 |
| `StreamReadCompliance` | 11 |
| `StrongTypedIdentityCompliance` | 11 |
| `StreamCompactingCompliance` | 11 |
| `RebuildAndCatchUpCompliance` | 11 |
| `MultiStreamProjectionCompliance` | 10 |
| `EventDataMaskingCompliance` | 10 |
| `EventMetadataCompliance` | 9 |
| `SelfAggregatingEvolveCompliance` | 8 |
| `FlatTableProjectionCompliance` | 8 |
| `ConjoinedEventTenancyCompliance` | 8 |
| `FetchLatestCompliance` | 7 |
| `LiveAggregationCompliance` | 7 |
| `StringIdentitySingleStreamCompliance` | 6 |
| `StreamArchivingCompliance` | 6 |
| `SnapshotLifecycleCompliance` | 6 |
| `EventStoreExplorerCompliance` | 6 |
| `AssignTagWhereCompliance` | 6 |
| `DeadLetterCompliance` | 6 |
| `SubscriptionCompliance` | 6 |
| `RebuildConcurrencyCapCompliance` | 5 |
| `ActivityCorrelationCompliance` | 4 |
| `EventProjectionRegistrationCompliance` | 3 |
| `EventProjectionEnrichmentCompliance` | 3 |
| `AsyncDaemonCompliance` | 2 |
| `AutoDiscoveredAggregateCompliance` | 2 |
| `BinaryEventSerializationCompliance` | 6 |
| `AggregateWriteCacheCompliance` | 14 |

**2.47.0 opened a second front rather than adding a twenty-ninth event suite.** `JasperFx.Events.Documents`
(jasperfx#647) is the store-agnostic *document* contract behind the Wolverine aggregate-handler
unification, and it shipped with four suites Fisher is enrolled in — the first shared definition the
document half of any Critter Stack store has been held to. They replace the one-time hand-comparison
against Polecat that filed #22–#50 with something standing.

| Document suite | Tests |
|---|---|
| `DocumentQueryCompliance` | 17 |
| `DocumentLoadAndStoreCompliance` | 11 |
| `DocumentDeleteCompliance` | 10 |
| `PendingStreamActionsCompliance` | 9 |
| `DocumentSessionCompliance` | 7 |
| `DocumentSessionEventsCompliance` | 5 |

All four passed on the first run. The binding cost four interface declarations, one partial class and
one constraint widening — see "The store-agnostic document contract" in CLAUDE.md.

**Eight of the ten event suites added since 2.39.5 went green on the version bump alone** —
`StringStreamIdentityCompliance`, `SnapshotLifecycleCompliance`, `EventDataMaskingCompliance`,
`StreamCompactingCompliance`, both of 2.44.0's, and both of 2.45.0's. That is the useful signal, and
it is a direct dividend of mirroring Polecat's internals: each of those features was built from the
sibling's shape before a shared suite existed to check it, and the suite arriving green is what turns
"ported faithfully" into a fact. `MultiStreamProjectionCompliance` cost one file;
`FlatTableProjectionCompliance` and `StrongTypedIdentityCompliance` cost real features.

Test counts keep understating the suites that matter. `AsyncDaemonCompliance` is two tests that demand
the whole daemon; `FlatTableProjectionCompliance` is eight that demand an upsert generator, a
migration hook and rebuild teardown.

Being green on all one hundred thirty-two is not the same as being feature-complete against Marten. The suites
cover what is portable across stores; the deliberate gaps listed in HANDOFF.md are still gaps.

## Filed follow-ups

| Issue | What |
|---|---|
| ~~[fisher#1](https://github.com/JasperFx/fisher/issues/1)~~ | **Closed.** LINQ ordering and range comparison on date document members — `strftime` normalises inline, no duplicated column needed, exactly as predicted. |
| ~~[fisher#2](https://github.com/JasperFx/fisher/issues/2)~~ | **Closed.** Duplicated fields, as indexed SQLite `VIRTUAL` generated columns — nothing writes them, so they cannot drift from `data` and need no backfill. The generated-column shape this file predicted was the right one. |
| ~~[weasel#426](https://github.com/JasperFx/weasel/issues/426)~~ | **Shipped in Weasel.Sqlite 9.24.0.** `pragma_table_info` omitted generated columns, so a table carrying one never converged. Fisher's `DocumentTable` override was removed on the 9.25.0 bump — a release late, which cost a result-set misalignment when 9.25.0 added a statement the stale copy did not have. Found while building #2. |
| ~~[fisher#3](https://github.com/JasperFx/fisher/issues/3)~~ | **Closed.** Event-emitting async projections — raised events are planned and appended inside the batch's transaction. |
| ~~[fisher#4](https://github.com/JasperFx/fisher/issues/4)~~ | **Closed.** Projection side effects — `IMessageOutbox` / `IMessageBatch`, both commit paths bracketed. |
| ~~[fisher#8](https://github.com/JasperFx/fisher/issues/8)~~ | **Closed wontfix.** A built-in outbox is not Fisher's job — delivery is a bus integration's, as on both siblings. `NulloMessageOutbox` is the intended end state and is documented as one. |
| ~~[fisher#5](https://github.com/JasperFx/fisher/issues/5)~~ | **Closed.** Dead letter queue — `fi_dead_letters`, so `SkipApplyErrors` quarantines rather than stopping the shard. |
| ~~[fisher#6](https://github.com/JasperFx/fisher/issues/6)~~ | **Closed.** `DeleteAllEventDataAsync` violated the tag tables' foreign key. Found while building #5. |
| ~~[fisher#7](https://github.com/JasperFx/fisher/issues/7)~~ | **Closed.** `WaitForNonStaleProjectionDataAsync` threw `OperationCanceledException` instead of `TimeoutException` when the clock landed mid-query. |
| ~~[fisher#9](https://github.com/JasperFx/fisher/issues/9)~~ | **Closed.** Event data masking — `Advanced.ApplyEventDataMaskingAsync`, over the rule registry ported from Polecat's `EventGraph` (the registry was never lifted into JasperFx, only the request shape). |
| ~~[fisher#12](https://github.com/JasperFx/fisher/issues/12)~~ | **Closed.** A retried projection batch silently dropped its document writes and committed the progression row anyway. Found while investigating #13. |
| ~~[fisher#13](https://github.com/JasperFx/fisher/issues/13)~~ | **Closed.** The session's operation queue was an unguarded `List<T>`, and the daemon queues onto one session from several threads. One slice's write was silently lost. |
| ~~[fisher#14](https://github.com/JasperFx/fisher/issues/14)~~ | **Closed.** Strong-typed identities — no new seam needed; `IIdentification` already reserved the three members, and `DocumentIdentity.FindIdMember`'s predicate overload was the entry point. |
| ~~[fisher#11](https://github.com/JasperFx/fisher/issues/11)~~ | **Closed.** Document metadata member mapping — four of the five columns projected back onto members, by interface, attribute or DSL. `dotnet_type` is the fifth and has no member slot in Weasel's binder. |
| ~~[fisher#10](https://github.com/JasperFx/fisher/issues/10)~~ | **Closed.** Stream compacting, at both levels — the untyped `IEventStore` entry point resolves the aggregate from `fi_streams` rather than throwing as Polecat's does. |
| ~~[fisher#15](https://github.com/JasperFx/fisher/issues/15)~~ | **Closed.** `OpenReadOnlyEventStore` — the stated blocker was stale; `EventQuery` is flat exact-match filters plus paging, so it cost a where clause, `limit`/`offset` and a `count(*)`. Nothing on `IEventStore` throws any more. |
| ~~[fisher#16](https://github.com/JasperFx/fisher/issues/16)~~ | **Closed.** User-declared indexes, as SQLite expression indexes over the member's `TypedLocator` — no column materialised, so cheaper here than on either sibling. |
| ~~[fisher#17](https://github.com/JasperFx/fisher/issues/17)~~ | **Closed.** Document hierarchies on a `doc_type` alias column. This issue's premise was wrong: `dotnet_type` cannot be the discriminator, so it needed a schema change after all. |
| ~~[fisher#18](https://github.com/JasperFx/fisher/issues/18)~~ | **Closed.** Numeric revisions, following Marten's strictly-greater rule. The difficulty was the positional slot contract, not the SQL. |
| ~~[fisher#19](https://github.com/JasperFx/fisher/issues/19)~~ | **Closed.** `CompositeProjection` — ordered stages under one shard, close to free as the issue guessed. What a composite shares across stages is the aggregate cache, not a database read. |
| ~~[fisher#60](https://github.com/JasperFx/fisher/issues/60)~~ | **Closed.** The high-water health check preferred a heartbeat nothing writes for that row, so it silently degraded to the gap heuristic. The agent now re-stamps `last_updated` on an idle cycle — throttled, because on SQLite a periodic write is the file's one write lock. |
| ~~[fisher#61](https://github.com/JasperFx/fisher/issues/61)~~ | **Closed.** Verify-first: the three raised-event members are real, not polecat#420's stubs. One of JasperFx's two branches was unpinned, and now is. |
| ~~[fisher#62](https://github.com/JasperFx/fisher/issues/62)~~ | **Closed.** Marten's streaming/ETag hardening matrix. Two reproduced — a revisioned document could emit no ETag at all, and a cursor whose key would not bind was a 500. Three did not, for structural reasons, and are pinned. |
| ~~[fisher#63](https://github.com/JasperFx/fisher/issues/63)~~ | **Closed.** A composite member held by the wrapper published nothing, so a rebuild replayed onto its surviving rows. The composite's own teardown rules were dropped too. |
| ~~[fisher#64](https://github.com/JasperFx/fisher/issues/64)~~ | **Closed.** JasperFx 2.46.0 + Weasel 9.24.0. No new compliance suites, and the 28/230 counts were re-verified rather than carried over. |
| ~~[fisher#65](https://github.com/JasperFx/fisher/issues/65)~~ | **Closed.** The README's "what is not there" paragraph was stale in four ways, not one. |
| ~~[fisher#66](https://github.com/JasperFx/fisher/issues/66)~~ | **Closed.** Preventive audit: Fisher runs one command per operation, so marten#5210's batch misalignment cannot occur. Pinned, along with the marker's own claim. |
| [#22–#50](https://github.com/JasperFx/fisher/issues/22) | **In progress**, #45 closed. The Polecat comparison backlog — LINQ, sessions, document storage, the event store's remaining surface, and two satellite packages. Indexed with rationale in [polecat-gaps.md](polecat-gaps.md); listed individually below rather than repeated here. |
| ~~[fisher#20](https://github.com/JasperFx/fisher/issues/20)~~ | **Closed.** `AddFisher(...)`, scoped sessions, hosted services. Surfaced a real bug: everything a container disposes was `IAsyncDisposable` only, which made a scoped session unusable. |
| ~~[fisher#21](https://github.com/JasperFx/fisher/issues/21)~~ | **Closed.** Subscriptions — `ISubscriptionRunner<ISubscription>`, the session taken from the batch so writes commit with the progression row. |

Every deliberate gap gets an issue. A note in this file or in CLAUDE.md is context, not tracking —
if something is deferred, it is in the list above.

## Done

| Milestone | Notes |
|---|---|
| Solution + build infrastructure | net9.0/net10.0, CPM, xUnit v3 on MTP, CI |
| `fi_` schema | `fi_streams`, `fi_events`, `fi_event_progression` via Weasel.Sqlite |
| SQLite dialects over Weasel.Storage | `SqliteStorageDialect<TId>`, `SqliteEventStoreDialect` |
| Sessions + append | `DocumentStore`, `FisherSession` UoW, `EventOperations`, `AppendPlanner` |
| Event store reads | `FetchStreamAsync`, `FetchStreamStateAsync`, `LoadAsync`, archive/un-archive/tombstone |
| Live aggregation | `AggregateStreamAsync` over auto-discovered self-aggregating types |
| Event store write surface | `IEventStoreOperations` in full — `FetchForWriting`, `WriteToAggregate`, `AppendOptimistic`, `FetchLatest`/`ProjectLatest` |
| Compliance enrollment | `FisherComplianceFixture` + 5 suites, 33 shared tests |
| Session metadata | correlation/causation seeded from `Activity.Current`, applied to appended events |
| `StoreOptions.Projections` | thin `ProjectionGraph` — aggregator cache + evolver discovery |
| Document storage | `Store`/`Insert`/`Update`/`Delete`/`LoadAsync`/`LoadManyAsync`, all four id types |
| Inline projections | `Snapshot<T>`, `Add(projection, lifecycle)`, applied in the events' own transaction |
| Hi-Lo sequences | `fi_hilo`, `HiloSequence`, `SequenceFactory` — int/long document identities |
| `EventProjection.storeEntity` | a `Create`/`Project` result is stored in the events' own transaction |
| `Advanced` | `Clean` (`IDocumentCleaner`), `ResetAllDataAsync`, `ResetHiloSequenceFloorAsync<T>` |
| `IEventStore` on `DocumentStore` | explorer reads + `TryCreateUsage`; `EventStoreExplorerCompliance` green |
| Rebuild concurrency cap | `StoreOptions.MaxPoolSize`; `RebuildConcurrencyCapCompliance` green |
| LINQ | `session.Query<T>()` — where, ordering, paging, async terminals |
| DCB tags | tag tables, tagged appends, queries, `AssignTagWhere`, boundaries + consistency, batched queries |
| Async daemon | `IEventDatabase`, high-water detector, event loader, projection batch, `IEventStore<,>`, `BuildProjectionDaemonAsync`, `SnapshotLifecycle.Async` |
| Dead letters | `fi_dead_letters`; `SkipApplyErrors` quarantines a poison event instead of stopping its shard |
| Projection side effects | `IMessageOutbox` / `IMessageBatch`; both commit paths bracket their transaction |
| Event-emitting projections | raised events planned and appended inside the projection batch's transaction |
| Multi-stream projections | `MultiStreamProjection<TDoc, TId>` — `Identity`/`Identities`/`FanOut`, inline and async |
| Flat-table projections | `Projections/Flattened/` — upsert generator, migration-created table, rebuild teardown |
| LINQ date ordering (fisher#1) | `TimestampMember` normalises through `strftime`; string-stored enums now refuse instead |
| Soft delete | `is_deleted` / `deleted_at`, `HardDelete`, the three `*Where` operations, and the four query operators |
| Duplicated fields (fisher#2) | `Duplicate(x => x.Name)` as an indexed `VIRTUAL` generated column; `Schema.For<T>()` now returns a typed expression |
| Metadata member mapping (fisher#11) | four columns projected back onto members, by interface, attribute or `Metadata(...)`; `IVersioned` now turns optimistic concurrency on |
| Event rewriting | `Events/Protected/` — overwrite, replace and delete-by-sequence; emptied `EventOperations.Unsupported.cs`, which is now deleted |
| Event data masking (fisher#9) | `Advanced.ApplyEventDataMaskingAsync`, masking rules on the event graph, and `QueryEventsAsync` for the predicate selector |
| The rebuild flake (fisher#13) | the session's operation queue is guarded; an unsynchronised `List<T>.Add` was silently losing a projection slice's write |
| Strong-typed identities (fisher#14) | wrapper ids on aggregates and documents; `LoadAsync<T, TId>`; the last unenrolled compliance suite |
| Stream compacting (fisher#10) | `CompactStreamAsync<T>` + the untyped `IEventStore` overload; reads back free, because JasperFx's aggregator fast-forwards a `Compacted<T>` |
| JasperFx 2.43.0 | `EventDataMaskingCompliance` and `StreamCompactingCompliance` enrolled, both green on the bump; three seam members, no production change; `EventOperations.Unsupported.cs` emptied and deleted |
| JasperFx 2.44.0 | `RebuildAndCatchUpCompliance` and `DeadLetterCompliance` enrolled, both green on the bump; **no seam members and no production change** |
| JasperFx 2.45.0 | `ConjoinedEventTenancyCompliance` and `SubscriptionCompliance` enrolled, both green on the bump; two seam members and one partial, **no production change**. Empties the upstream ES compliance backlog |
| `IDocumentStore` (fisher#45) | the store's own API as an interface; tooling surfaces stay explicit, and the surface is reflection-pinned in both directions |
| Raw SQL (fisher#34) | `QueueSqlCommand` in the unit of work, `session.AdvancedSql` for typed reads, and the three parameter conversions SQLite needs |
| LINQ aggregates (fisher#22) | `Sum`/`Min`/`Max`/`Average`, `Last`, and the predicate overloads; no parser change, and three explicit result conversions `Convert.ChangeType` cannot do |
| LINQ projections (fisher#23) | `Select` as a compiled rewrite, `Distinct` over a projection, `DistinctBy` over documents through `row_number()`; the provider now splits source type from result type |
| Tenant scoping fix (fisher#51) | a conjoined `Query<T>()` with no `Where` returned every tenant's rows; the filter is now one statement-level pass, like the hierarchy and soft-delete ones |
| LINQ marker operators (fisher#26) | `AnyTenant`/`TenantIsOneOf`, `IsOneOf`/`In`, `IsEmpty`, `object.Equals`, `ModifiedSince`/`Before`, `QueryForNonStaleData` |
| Event body queries (fisher#41) | `QueryEventDataAsync<T>`; no new SQL machinery, because an event body is a JSON document in a column called `data` |
| Composite projections (fisher#19) | ordered stages under one shard, rebuilt in one pass; close to free as predicted, and the cross-stage semantics are the aggregate cache rather than a database read |
| Bulk insert (fisher#36, fisher#53) | one transaction per batch through the ordinary statements; no bulk-copy protocol needed, and none exists. `IgnoreDuplicates` filters rather than adding a fifth statement — and its probe is the one place where going around the soft-delete and hierarchy filters is the correct answer, because a soft-deleted row still holds the primary key |
| Patching (fisher#35, fisher#52) | `Patch<T>` by id or predicate; every operation one json1 function, chains nesting into one statement, and a duplicated column following it with nothing to refresh. `Insert` at an index rebuilds the array from an explicit ordinal rather than trusting `json_each`'s row order — and building it found two silent bugs in the `Remove` that shipped first: a JSON boolean flattened to a number, and every `null` in the array dropped by any removal |
| `Advanced` parity (fisher#42) | event store statistics, `CleanAsync<T>`, DDL script generation, and the projection scenario harness |
| JSON reads (fisher#28) | `LoadJsonAsync`, `ToJsonArrayAsync`, the version variant and streaming; byte-exact, which neither sibling can promise |
| Batching and plans (fisher#37) | the DCB batch widened to documents and moved to `Fisher.Batching`, plus `IQueryPlan`, `CheckExistsAsync` and `ToSql` |
| LINQ paging (fisher#27) | `ToPagedListAsync` with a real total, and keyset paging with a Polecat-compatible cursor |
| LINQ grouping (fisher#24) | `GroupBy`, a `Select` over the group, `HAVING` from a `Where` after it, and ordering by an aggregate; the expected lax-GROUP-BY hazard is unreachable through the API |
| LINQ joins (fisher#25) | `Join` and `GroupJoin(...).SelectMany(...)` on the ordinary `Statement`, so counting, paging and `ToSql` serve a join for free; aliases threaded through `MemberFactory` rather than rewritten into rendered SQL. Chained across any number of tables by [#55](https://github.com/JasperFx/fisher/issues/55), which cost one type (`JoinShape`) and made the rest shorter |
| Join aggregates (fisher#54) | the scalar aggregates and `Last` over a join, from the chain's source type rather than its element type — which also fixed a real defect, an aggregate after a `Select` throwing about identity members instead of refusing by name |
| Natural keys (fisher#40, reshaped by fisher#206) | `fi_natural_key_<alias>`, resolved through a join to `fi_streams` — which is why there is no `is_archived` column to keep in sync. Maintained by an inline projection on the append path, where the refusal of a live duplicate is enforced in the statement, and replayed from every daemon page, which is what backfills a key declared over history that already exists. Closes the last partial member on `IEventStoreOperations` |
| Document metadata (fisher#29) | five opt-in columns — `created_at`, `correlation_id`, `causation_id`, `last_modified_by`, `headers` — plus `tenant_id` read back onto a member, and `MetadataForAsync`. Every binder was already in Weasel.Storage, so it was wiring; and `created_at` needed no exception to the `excluded.*` rule after all, because a read-only binder never enters the write list |
| Sessions and enlistment (fisher#30) | `QuerySession()` and `OpenSession(SessionOptions)` on the store, and a session running inside a connection or transaction the caller owns — the other half of the atomicity problem `QueueSqlCommand` answers from one side |
| Projection statuses (fisher#243) | `IEventStore.GetProjectionStatusesAsync` at all three scopes. The gap #240 left deliberately was shard *state*, which `fi_event_progression` does not know — so it comes from the daemon this process hosts and is `Unknown` when there is none to ask, which is a different operational situation from `Stopped` and is now the shared ruling (jasperfx#818) that both siblings change to match |
| Cross-session optimistic concurrency (fisher#245) | the Guid version guard was fed from the session's own tracker, so a document loaded in one session and stored through another failed its guard **every time** — correct about staleness and useless for the request-per-session workflow. Seeded from the document instead, as Marten does. marten#5372 is the same field one route over, found independently |
| The projection inventory (fisher#249) | answered from `Projections.All` rather than `AllShards()`, so a subscription is no longer on the page an operator opens to ask about read models. Its progress moved to `RegisteredShardNames()` against `FetchProjectionLagAsync` (jasperfx#815), which is the pairing built for that question. The one place Fisher was the odd one out of three |
| Document concurrency suites (fisher#250) | `GuidOptimisticConcurrencyCompliance` and `NumericRevisionCompliance` enrolled, both green on the bump. The first is the suite fisher#245 would have caught, and it did not exist for **any** store — the whole shared coverage of document concurrency was the numeric one |
| Store-derived Event Model (fisher#251) | `AddFisher` and `AddFisherStore<T>` each register a `ProjectionEventModelSource` (jasperfx#825), so every registered projection is a View slice on a canvas with nothing written down by hand. Named after the **document**, which is what merges it with a spec-declared slice rather than sitting beside it |
| Multi-database explorer + sharded tenancy (fisher#252) | both arms of `MultiDatabaseExplorerCompliance` enrolled — and the enrollment found a bug neither arm reaches. Several tenants co-located in one file made `AllDatabases()` report it once per tenant and stamped every row with whichever instance read it; one `FisherDatabase` per **file** fixed all of it, and the explorer needed no change because its `TenantId is null` branch was correct all along and simply unreachable |
| Vector projections (fisher#261) | `VectorProjection<TDoc, TId>` — embeddings produced from a stream, SHA-256 content hashing so an unchanged body costs no provider call, batched generation. Four divergences from Marten's template, all of them defects in it rather than dialect differences: queue onto the session instead of a connection of its own (its embeddings commit when the events roll back), an open id type instead of Guid-only, a delete that addresses the mapped id (its delete path ignores the configured selector entirely), and a selector exception that propagates instead of reading as "no content" |
| Hybrid search (fisher#262) | `HybridSearchAsync` fusing the full-text and vector legs by reciprocal rank — RRF rather than a weighted score sum, because bm25 and cosine distance are not on a comparable scale and normalising them means picking constants that are wrong for someone. Two statements fused in memory, so the implicit filters and both legs' existing refusals carry over unrestated; a type with only one leg is refused rather than degraded |
| The shared-file refusal (fisher#257) | a file shared by more than one tenant requires conjoined event tenancy **and** `MultiTenanted()` on every document type. Without them the tenants are not sharing a file — they are one tenant with two names, and it is silent in the fisher#51 direction. Two checkpoints, because a lazily-mapped document type is invisible at configuration time |
| JasperFx 2.69.0 / 2.69.1 | three new suites enrolled across fisher#249/#250/#252, taking compliance to **55 of 56 shipped suites**. 2.69.1 carries the fix for jasperfx#829, which this repository filed while wiring the Event Model source in — and the test that pinned the old behaviour was the only one to fail on the bump, which is the argument for pinning rather than asserting around |
| Decimal LINQ comparisons (fisher#304) | a comparison against a `decimal` member returned silently wrong rows — `>` and `==` matched nothing, `<` matched everything — because Microsoft.Data.Sqlite binds a raw decimal as TEXT and SQLite orders every number below every string. Normalised at the **binding site**, not in the member seam: four producers build a comparison and only one has a member to ask, so a per-caller conversion is one the next caller forgets |
| Tenant ids validated as file names (fisher#318) | the directory convention concatenated a tenant id into a path unchecked, so `LightweightSession(tenantId)` could create a database **outside** the configured directory. Refused rather than sanitised, because stripping the unsafe characters maps two tenant ids onto one file — the exact failure database-per-tenant exists to prevent. `*DEFAULT*` is exempted by identity; that it is an illegal Windows filename is fisher#325 |
| Document tooling registered in DI (fisher#303) | `DocumentStore` implemented `IDocumentStoreDiagnostics` and `IDocumentStoreUsageSource` and `AddFisher` registered neither, so a console read the document half of a Fisher store as **empty** rather than unavailable. Third instance of that shape after fisher#44 and fisher#120, and invisible to every shared suite |
| Stray native transactions (fisher#311) | one unreproduced intermittent with two candidate mechanisms, now confirmed **deterministically**: a connection returned to the pool carrying a `BEGIN IMMEDIATE` the wrapper had lost track of. `SQLITE_ERROR` is not transient, so it escaped `SaveChangesAsync` raw past every retry a caller writes. Cleared at the source on disposal, with a one-shot recovery at `BEGIN` as defence in depth |
| EF Core context disposal (fisher#305 / fisher#319) | filed to *confirm* Fisher disposes an EF-backed projection's `DbContext`. It does — on the async path — and the confirmation found the **inline** path leaking one per commit. ⚠️ The obvious fix silently breaks the daemon: JasperFx disposes the batch's session as soon as the projection is applied, while the batch lives on to commit, so a session-disposal drain destroys the context between the apply and the write |
| JasperFx 2.74.0 (fisher#307 / fisher#321) | `ArchivedStreamException` and `DisabledTenantException` now derive from types JasperFx lifted — and **both lifts took Fisher's shape as canonical**, over Marten's generic `InvalidStreamOperationException` and both siblings' habit of reporting a disabled tenant as "unknown tenant id". Each keeps its own wording through the message-overriding constructor, so an upstream rewording cannot move it |
| Unit-testing docs (fisher#302) | `StubEventStream<T>` (jasperfx#858) needs no Fisher code at all. The page is framed for Fisher rather than copied from the siblings: "avoid paying for a database in a unit test" argues against Fisher's own best feature, so what earns the stub here is that it tests a decision rather than a store, and is the alternative to mocking `IEventStream<T>` |

The id-type question step 1 raised was settled with a minimal resolver, not by waiting on
`DocumentMapping`: `Storage/AggregateIdentity.cs` resolves the aggregate's identity member through
the shared `JasperFx.DocumentIdentity` helper — the same one Polecat's `DocumentMapping` delegates
to. When `DocumentMapping` lands it should resolve identity *through* `AggregateIdentity` rather than
beside it. `EventGraph` implements `IAggregationSourceFactory<IQuerySession>`; `StoreOptions.Projections`
was deliberately *not* stood up for it at the time, and once it did land `EventGraph.AggregatorFor<T>`
was repointed at `ProjectionGraph.AggregatorFor<T>` rather than keeping a second cache. See CLAUDE.md
for the source-generator constraint that shapes all of it.

`EventOperations` now declares the whole of `IEventStoreOperations`, which is what
`EventStoreComplianceFixture.EventsFor(session)` must return — the single interface everything
portable in the compliance suites runs through. What was not implemented was collected in
`EventOperations.Unsupported.cs` (DCB tags, then event rewriting) rather than scattered, so the file
shrinking measured progress; it reached zero and was deleted. Two open decisions came out of it:

- **Exclusive appends were the optimistic ones.** SQLite has no row lock. Settled in 2.0 by fisher#689: they
  hold the file's write lock from the fetch to the commit, and a competing writer waits.
- **`AllAggregateTypes()` had no assembly scan.** Settled by standing up a thin
  `StoreOptions.Projections`, which was cheap only because the write-surface work had already made
  `IDocumentSession` an `IStorageOperations` — the constraint `ProjectionGraph` imposes. Fisher gets
  `DiscoverGeneratedEvolvers` from the framework rather than reimplementing it, which is what the
  earlier deferral was waiting for.

The `FisherCommandBuilder` shim is gone: weasel#424 shipped in Weasel.Sqlite 9.23.2. JasperFx is on
**2.45.0** and Weasel on 9.23.2, both current. 2.40.0 and 2.41.0 are where four of the newest
compliance suites came from. 2.41.0 also lifted `CompactStreamAsync<T>` onto `IEventStoreOperations`
and `IEventDataMasking` into `JasperFx.Events/Protected/`; the upstream note warns consumers that
adopting the first is not optional, but that applies to Marten and Polecat, which declared the member
themselves and would go ambiguous. **Fisher never did**, so the bump needed no change and the
default-implemented throw was the right behaviour until fisher#10 made it real.

The 2.42.2 bump cost exactly one line of Fisher: `IComplianceStoreRegistrar` gained
`RegisterValueType<TValue>()` for the new `StrongTypedIdentityCompliance` suite. It briefly threw,
because Fisher discovered nothing to register; fisher#14 made it the **no-op** the interface intends,
which is the right implementation for a store that resolves value types from their shape — Polecat
derives the same information from `ValueTypeInfo` when it builds its document mapping, and Fisher now
does too.

The 2.43.0 bump cost **three seam members and no production change at all**. It brought
`EventDataMaskingCompliance` and `StreamCompactingCompliance`, and both went green immediately:
compacting needed nothing, since 2.41.0's lift already put the member on the shared operations
surface, and masking needed only `ApplyEventDataMaskingAsync` on the fixture plus the two
`AddMaskingRule` overloads on the registrar — `IEventDataMasking` is shared, but the `Advanced`
surface that hands one out is not, on any of the three stores. The core `JasperFx` and
`JasperFx.Events` assemblies did not change; 2.43.0 is a compliance-tests release. The pass also
emptied and removed `EventOperations.Unsupported.cs`, which had been down to a single unreferenced
constant.

The 2.44.0 bump cost **nothing at all** — the first bump to add suites and require no Fisher change
whatever, not even a seam member. `RebuildAndCatchUpCompliance` (11) and `DeadLetterCompliance` (6)
were both filed upstream as needing a seam addition and both turned out not to: the rebuild surface
is already declared on `IProjectionDaemon`, and the dead letter path runs through
`IEventStore<,>.ContinuousErrors` and `IEventDatabase.QueryDeadLetterEventsAsync`, which Fisher
implements because the daemon needs them anyway. Like 2.43.0 this is a compliance-tests-only release;
the core assemblies are unchanged from 2.43.0, which is one commit behind it. The rebuild suite's
teardown test is the one with teeth — see CLAUDE.md's "Compliance suites" for why, and for the
unreproduced upstream intermittent that has not been seen here.

The 2.45.0 bump brought `ConjoinedEventTenancyCompliance` (8) and `SubscriptionCompliance` (6), and
**both went green on the bump with no production change** — 14 tests, at the cost of two seam members
and one small partial. It is the more interesting of the two recent waves for a reason the counts hide:
`ConjoinedEventTenancyCompliance` is the **first suite to check a Fisher feature that had never had a
cross-store test at all.** Conjoined event tenancy was built as part of the original schema work,
`StreamsTable` and `EventsTable` have keyed on `(tenant_id, id)` since then, and until now the only
thing holding it was Fisher's own `event_store_schema_creation`. The suite checks the property that
actually matters and that a schema test cannot see — *isolation*, in both directions, over a stream id
deliberately reused across two tenants. See HANDOFF.md for why that is worth more than it sounds.

**With 2.45.0 the upstream event sourcing compliance backlog is empty.** Twenty-eight suites is where
the library sits until someone files a new one, so "keep up with the suites" stops being a recurring
task and reverts to watching for releases.

## Next, in order

Nothing left is unblocking a compliance suite, so ordering is by what a real application would miss
first rather than by test count.

### 1. Messaging — settled, nothing to build

**Nothing in the daemon throws any more.** Event-emitting projections
([fisher#3](https://github.com/JasperFx/fisher/issues/3)), side effects
([fisher#4](https://github.com/JasperFx/fisher/issues/4)) and dead letters
([fisher#5](https://github.com/JasperFx/fisher/issues/5)) are all built.

[fisher#8](https://github.com/JasperFx/fisher/issues/8) asked whether Fisher should ship a delivery
mechanism behind the side-effect seam, given that "add a broker" is a much bigger ask for an embedded
single-file store than for a Marten or Polecat application that already runs a database server.
**Closed wontfix.** Delivery is a bus integration's job here as it is on both siblings, and a
Fisher-only outbox subsystem — drainer, retry policy, poison handling, concurrent-drainer
coordination — would be a surface projection code could not port to the siblings. `NulloMessageOutbox`
is the intended end state; "a published side effect goes nowhere until an `IMessageOutbox` is
supplied" is a contract, documented in CLAUDE.md, rather than a gap.

### 2. Finish document storage

Write, load-by-id and LINQ are done for all four identity types, LINQ orders and range-compares
timestamps correctly ([fisher#1](https://github.com/JasperFx/fisher/issues/1), closed), **soft delete
is done**, and **duplicated fields are done** ([fisher#2](https://github.com/JasperFx/fisher/issues/2),
closed) — all of it additive against the existing column shape exactly as predicted, and the
duplicated columns being generated meant the write path did not change at all. **Metadata member
mapping is done** ([fisher#11](https://github.com/JasperFx/fisher/issues/11), closed), and it too
touched no write path — mapping only decides whether a column that was always written comes back out.
What is left, roughly in value order: user-declared indexes over unduplicated members
([#16](https://github.com/JasperFx/fisher/issues/16)), hierarchies
([#17](https://github.com/JasperFx/fisher/issues/17)), numeric revisions
([#18](https://github.com/JasperFx/fisher/issues/18)).

These are the first features no compliance suite asks for, which is the useful signal about what comes
next: the shared suites are event-store suites, so everything remaining in document storage is pinned
by Fisher's own tests and judged against Marten's behaviour rather than against a scoreboard.

#2 is the one that changed character. It was "so a query can use an index" in general; it is now also
the answer to the specific cost fisher#1 introduced, because `strftime` over `json_extract` is computed
per row. A **generated column** may be the better shape than a written one — SQLite indexes `VIRTUAL`
generated columns, so the duplication costs index space but not row space and cannot drift from `data`.

### 3. Projections, the rest

All three lifecycles work across all four projection shapes: self-aggregating snapshots,
`EventProjection`s that store arbitrary documents, `MultiStreamProjection<TDoc, TId>` with
`Identity`/`Identities`/`FanOut` grouping, and `FlatTableProjection` writing into a plain relational
table. Composite projections landed in [#19](https://github.com/JasperFx/fisher/issues/19) and were close to
free, as predicted. Delivery behind the
side-effect seam is deliberately absent — see step 1.

### 4. DI registration and subscriptions

`AddFisher` has no equivalent yet ([#20](https://github.com/JasperFx/fisher/issues/20)), so every
consumer builds a `DocumentStore` by hand and hosts the daemon itself. `ISubscriptionRunner` is the
other half ([#21](https://github.com/JasperFx/fisher/issues/21)) — Polecat implements it beside its
`IEventStore<,>`, and Fisher's projection batch is already the piece a subscription would commit
through. The two are independently deliverable; #20 is worth strictly more on its own.

### 5. `OpenReadOnlyEventStore`, the last throwing member

Small, and smaller than its own doc comment claims
([#15](https://github.com/JasperFx/fisher/issues/15)). That comment says the blocker is a paged event
query layer Fisher does not have; fisher#9 built it. `EventQuery` is a flat bag of exact-match filters
plus paging rather than an expression, and `EventOperations.QueryEventsAsync` already does the
cross-stream read. Listed last because no suite and no application is waiting on it — CritterWatch's
Event Explorer is.

### 6. The Polecat comparison backlog (#22–#50)

Steps 1–5 are done. This is what replaces them, and the ordering is by what an application hits first
rather than by size. Full rationale per issue; [polecat-gaps.md](polecat-gaps.md) is the index.

**First — the surfaces whose absence is a hard stop rather than an inconvenience.**

| | Why first |
|---|---|
| ~~[#30](https://github.com/JasperFx/fisher/issues/30) sessions and `SessionOptions`~~ | **Done.** Enlistment was the half that mattered and it landed: a session runs on a caller's connection, or inside a caller's transaction, committing nothing. Two of the five listed options were deliberately not built — `Tracking` belongs to #31 and `Listeners` to #32, and either would be a knob that does nothing. |
| ~~[#34](https://github.com/JasperFx/fisher/issues/34) `QueueSqlCommand`~~ | **Done**, with `IAdvancedSql` alongside it. The port was the small half; the work was `SqliteParameterValue`, which has no sibling to port from — raw SQL is the one path with no conversion between the caller's value and what Fisher stored, and Guid, timestamp and decimal each bind to something that matches nothing. |
| ~~[#45](https://github.com/JasperFx/fisher/issues/45) `IDocumentStore`~~ | **Done.** Eight public members, extracted and pinned by reflection in both directions. [#46](https://github.com/JasperFx/fisher/issues/46) and [#49](https://github.com/JasperFx/fisher/issues/49) are unblocked. |

**Then LINQ**, in dependency order — ~~[#22](https://github.com/JasperFx/fisher/issues/22) aggregates~~
(**done**; it needed no parser change at all, because the terminal extensions take the selector as an
argument and it never reaches the expression tree), then
~~[#23](https://github.com/JasperFx/fisher/issues/23) `Select` projections~~ (**done**), then
~~[#24](https://github.com/JasperFx/fisher/issues/24) `GroupBy`~~ (**done**; the lax-GROUP-BY hazard
this file predicted turned out to be unreachable, because a grouped `Select`'s parameter is the
grouping rather than the document).
[#26](https://github.com/JasperFx/fisher/issues/26)'s marker operators are independent and mostly
small. ~~[#25](https://github.com/JasperFx/fisher/issues/25) joins~~ (**done**) and
~~[#27](https://github.com/JasperFx/fisher/issues/27) cursor paging~~ (**done**) were the two places
SQLite is the *easiest* of the three dialects, and both paid out: the join needed no `OPENJSON`, no
lateral gymnastics and no bespoke statement type, and an expression index from #16 serves either side
of it.

**Then the document features with the best ratio.**
[#35](https://github.com/JasperFx/fisher/issues/35) patching is the strongest single case in the whole
backlog — every operation is one json1 function in one statement, with no server function to install,
and duplicated fields follow a patch for free because fisher#2 made them generated columns.
[#29](https://github.com/JasperFx/fisher/issues/29) metadata is the document-side counterpart of
something the event store already does (correlation and causation reach events with no application
code; documents in the same transaction get none of it).
[#36](https://github.com/JasperFx/fisher/issues/36) bulk insert needs no bulk-copy protocol.

**Then the event store's remainder** — [#40](https://github.com/JasperFx/fisher/issues/40) natural
keys, which closes the last stated partial on `IEventStoreOperations`, and
[#41](https://github.com/JasperFx/fisher/issues/41), whose stated blocker ("nothing to resolve a path
against") holds for `IEvent` and not for a query that names the event type.

**[#47](https://github.com/JasperFx/fisher/issues/47), database-per-tenant, is the biggest and is
deliberately not last.** A tenant is a file, so provisioning is `File.Create` and deletion is deleting
a file — and tenants get separate write locks, which is the only way a multi-tenant Fisher application
scales writes. It is staged in three parts inside the issue; stage 1 is most of the work and is
mechanical.

**Last, and honestly optional:** [#43](https://github.com/JasperFx/fisher/issues/43) binary events,
[#48](https://github.com/JasperFx/fisher/issues/48) OpenTelemetry (though the retry-event half of it
answers a question nothing else can — a slow request that spent its time waiting for the write lock
looks like a slow request), and the two satellite packages
([#49](https://github.com/JasperFx/fisher/issues/49),
[#50](https://github.com/JasperFx/fisher/issues/50)).

## Enrollment status

Enrolling is one empty subclass per suite in `Compliance/fisher_event_store_compliance.cs`. Every
suite compiles whether or not it is enrolled, which is why every global alias in
`ComplianceAliases.cs` must resolve even for suites Fisher cannot pass. Nothing is `<Compile Remove>`d
any more.

| Suite | Tests | Status |
|---|---|---|
| `DcbTagQueryAndConsistencyCompliance` | 26 | **green** |
| `StringStreamIdentityCompliance` | 19 | **green** |
| `FetchForWritingCompliance` | 13 | **green** |
| `StreamReadCompliance` | 11 | **green** |
| `MultiStreamProjectionCompliance` | 10 | **green** |
| `EventMetadataCompliance` | 9 | **green** |
| `SelfAggregatingEvolveCompliance` | 8 | **green** |
| `FlatTableProjectionCompliance` | 8 | **green** |
| `FetchLatestCompliance` | 7 | **green** |
| `LiveAggregationCompliance` | 7 | **green** |
| `StringIdentitySingleStreamCompliance` | 6 | **green** |
| `StreamArchivingCompliance` | 6 | **green** |
| `SnapshotLifecycleCompliance` | 6 | **green** |
| `EventStoreExplorerCompliance` | 6 | **green** |
| `AssignTagWhereCompliance` | 6 | **green** |
| `RebuildConcurrencyCapCompliance` | 5 | **green** |
| `ActivityCorrelationCompliance` | 4 | **green** |
| `EventProjectionRegistrationCompliance` | 3 | **green** |
| `EventProjectionEnrichmentCompliance` | 3 | **green** |
| `AsyncDaemonCompliance` | 2 | **green** |
| `AutoDiscoveredAggregateCompliance` | 2 | **green** |
| `StrongTypedIdentityCompliance` | 11 | **green** |

Every suite the package ships is enrolled, and `StrongTypedIdentityCompliance` — briefly the only one
Fisher could not pass — went green in fisher#14. It has no capability flag to decline with, the way
`SupportsFlatTableProjections` lets a store enroll ahead of the feature, so a store either passes it or
leaves it out.

New suites arriving in a JasperFx bump are the only way this table grows now.

## Open items not on the critical path

- **Concurrency regression test.** The append path's safety rests on `BEGIN IMMEDIATE` being what
  `IsolationLevel.Serializable` produces — verified empirically against Microsoft.Data.Sqlite 10.0.9,
  but it is library behaviour Fisher does not own. `append_optimistic_loses_to_a_concurrent_commit`
  now covers the version-guard half (two sessions, one fails cleanly); what is still uncovered is a
  test that would fail if `Serializable` stopped producing `BEGIN IMMEDIATE` — that needs two
  genuinely interleaved writers, not two sequential `SaveChangesAsync` calls.
- **`Advanced` is no longer a thin subset.** fisher#42 added statistics, per-type cleaning, script
  generation and the projection scenario. What is still absent is `InitialData`
  ([#39](https://github.com/JasperFx/fisher/issues/39)).
- **Tenancy beyond the conjoined style.** Conjoined works and is suite-pinned; database-per-tenant is
  [#47](https://github.com/JasperFx/fisher/issues/47), and it is the item where SQLite's single-writer
  constraint turns into the argument *for* the feature rather than against it.
- **`dotnet_type` cannot be mapped onto a member**, because Weasel's `DocumentDotNetTypeBinder` takes
  no member where every other document metadata binder does. Upstream gap, found while building
  fisher#11; worth a Weasel issue if anything ever needs to read it.
- **The daemon's WAL guard is a warning, not a refusal.** `BuildProjectionDaemonAsync` logs when
  `PragmaSettings.JournalMode` is not WAL, because without it the daemon and every writer serialize
  against each other. Refusing to start would be the stronger position; warning is what is there.

## Things not to rediscover the hard way

All in CLAUDE.md, repeated here because each one cost real time:

- A non-literal column `DEFAULT` must be parenthesized.
- `AUTOINCREMENT` on `seq_id` is load-bearing, not decorative.
- Constraint-violation mapping needs the *extended* SQLite result code.
- Guids and timestamps convert explicitly in **both** directions — never rely on provider coercion.
- `dotnet test` cannot emit TRX under MTP; CI runs the test executable directly.
- `SqliteConnection.ClearAllPools()` is process-wide and xUnit runs collections in parallel — it
  disposes connections other tests are using. Clear one connection string's pool, never all of them.
- Conventional `Apply`/`Create` dispatch is emitted by JasperFx's source generator, keyed on
  `(aggregate, id type)`, with **no runtime fallback**. An aggregate with no `Id` gets no dispatcher.
