# Handoff

State of Fisher after the **Polecat comparison** — a file-by-file sweep of both source trees that filed
[#22–#50](https://github.com/JasperFx/fisher/issues/22) and has been working through them since.
Written for whoever picks this up next.

**Nothing is half-built.** Every milestone on disk builds, is tested, and was committed complete.
[ROADMAP.md](ROADMAP.md) says what comes next and why in that order;
[polecat-gaps.md](polecat-gaps.md) indexes the comparison backlog and records what SQLite has no
equivalent for and never will.

[CLAUDE.md](CLAUDE.md) has the architecture and the SQLite traps. This document is the compliance
scoreboard and the things that are true right now but not obvious from either.

**6585 tests green on net10.0 and 6626 on net11.0** — 6439 (net10.0) / 6480 (net11.0) in `Fisher.Tests`, 90 in
`Fisher.AspNetCore.Tests` and 56 in `Fisher.EntityFrameworkCore.Tests`. 3079 (3101 on net11.0) of
them are shared cross-store compliance tests — 1960 (1965 on net11.0) event sourcing and 1119 (1136 on net11.0) document.
The 39 tests only net11.0 runs are the union facts of the shared suites (jasperfx#1529), what is left of
`Fisher.Tests.Unions` (with `union_case_shape_rules`, Q12) and the union-typed events docs sample (`union_event_samples`): C# 15 union types compile there
alone.
On JasperFx **3.44.0-alpha.2** / Weasel **10.6.2**, and the .NET 11 GA (11.0.0) Microsoft packages on net11.0.

## 2026-12-29: JasperFx 3.44.0-alpha.2, pins and `ProjectionDefinitions()`

JasperFx 3.44.0-alpha.2 (from 3.43.1, so 3.43.2 comes with it), Weasel stays 10.6.2, no compile break. The one
change to Fisher is `IEventStore.ProjectionDefinitions()` (jasperfx#1575), which answers from the projection graph, so
`projections fingerprint` covers inline projections too (`projection_definitions_without_a_database`, 2 tests). Tracking
definitions in the database and `--accept` are not ported. Rebuilding a projection by identity (jasperfx#1321, JasperFx/jasperfx#1569) is not ported to Fisher for
now, from streams or from tags (jasperfx#1570): `SupportsRebuildByIdentity` and `SupportsRebuildByIdentityFromTags` stay
false, and the new `RebuildByIdentityCompliance` and `RebuildByIdentityFromTagCompliance` suites are excused in
`compliance_suite_inventory`. 3.43.2's two marten#6515 write-cache facts pass as they are
(`AggregateWriteCacheCompliance` 144 → 146).

## 2026-12-28 night: JasperFx 3.43.1, a pending Store() stays queued through ProjectLatest (marten#6513)

JasperFx 3.43.1 (from 3.43.0), Weasel stays 10.6.2, no compile break.

**marten#6513: Fisher keeps a pending `Store()` of the tracked Inline document**, as Marten does. `ProjectLatest` used
to let go of the document it folded onto with `session.Eject`, which also unqueued a pending `Store()` of it by
reference. Marten's `EjectFoldedInstance` calls only `storage.Eject`, which takes the instance out of the identity map
and leaves the unit of work and (in a dirty-tracked session) the change tracker alone. Fisher now does the same through
`FisherSession.LetGoOfTrackedDocument`. The database outcome does not change: the change trackers are swept first and
the inline projection's write lands after the `Store()`, so its changes are not committed. The new shared fact
`a_pending_store_of_the_inline_document_does_not_survive_project_latest_and_the_commit` (3 rows on each of the six
FetchLatest enrolments, inline cells only, so 6 pass and 12 skip) pins that, and
`project_latest_folds_in_place.a_pending_store_of_the_tracked_inline_document_stays_queued` (identity and dirty-tracked,
red before the change) pins the queued `Store()`. jasperfx#1564 changed a health-check fact only; nothing to do.
Compliance grows by 18 (`FetchLatestCompliance` and its five siblings +3 each), `Fisher.Tests` by 20. **Gated on net11.0
only**: the net10.0 halves are the net11.0 deltas.

## 2026-12-28 evening: JasperFx 3.43, ProjectLatest folds in place (marten#6507), jasperfx#1562

JasperFx 3.43.0 (from 3.42.0), Weasel stays 10.6.2, no compile break.

**marten#6507: Fisher follows Marten's fold-in-place behaviour** (Jeremy: "Make everything conform to Marten's existing
behavior. This is a performance optimization."). `FetchForWriting` (and `FetchMany` for writing) now keeps the write
handle for the session's next read, whatever `UseIdentityMapForAggregates` says, cleared with the pending streams.
`FetchLatest`: Inline answers the handle's aggregate as fetched; Live and Async fold the handle's events onto its
aggregate and let go, so the first read before the commit shows the pending events once. `ProjectLatest` lost its
always-replay: it folds onto the tracked Inline snapshot, else the handle's aggregate, else what `FetchLatest` reads,
then lets go of that instance (handle released, tracked document ejected, and its aggregate-write-cache write-back
dropped, which is Fisher's equivalent of Marten's eject: without it the cache stored the folded instance under the
pre-append version and the next `FetchForWriting` applied the events twice; `fetch_plan_folds` pins it). On the
unchanged code 3.43's facts were 30 reds across the six FetchLatest enrolments; all pass now.
`reading_after_fetch_for_writing_in_the_same_session` (168 tests) is retired: it duplicated the shared facts over a
`UseIdentityMapForAggregates` axis that no longer means anything, and asserted the old fresh-instance rule. That and
the new `project_latest_folds_in_place` docs sample (2) are why `Fisher.Tests` drops by 148 net of the +18 compliance.

**jasperfx#1562**: `SupportsAnonymousTypeGroupByProjections` and `SupportsChainedWheresOnAJoinedSource` are on.
`SupportsUnguardedReadsOfAnUnmatchedJoinSide` stays off: Fisher runs a join's result selector in memory, so its three
facts threw `NullReferenceException` when tried. List partitions, the master-table tenancy axis and live natural keys
stay off with the reason in the Jfx343 fixture files. Compliance grows by 18: `DcbConjoinedTenancyCompliance` 12 → 13,
`DcbTagQueryAndConsistencyCompliance` 42 → 44 (the culture facts), `NaturalKeyCompliance` 27 → 29,
`StreamCompactingCompliance` 24 → 25, `DocumentConjoinedTenancyCompliance` 21 → 24, `DocumentHierarchyCompliance`
20 → 22, `LinqGroupByCompliance` 27 → 30, `LinqJoinCompliance` 29 → 33 on net11.0. The new facts behind flags Fisher
leaves off are skips. **Gated on net11.0 only**, as the turn before: the net10.0 halves are the net11.0 deltas (none of
the new facts is `#if NET11`).

## 2026-12-28: JasperFx 3.42, the batched document load, the shared stream response records

JasperFx 3.42.0 (from 3.41.0), Weasel stays 10.6.2, no compile break. Of 3.42's marten#6412 items, Fisher builds only
item 6: the compliance batch's `Load<T>(object id)` forwards to `IBatchedQuery.Load` (Guid, string, int, long,
DateOnly) and `SupportsBatchedDocumentLoads` is on, so `a_query_session_batch_loads_a_document_beside_its_tag_reads`
passes. `dcb_tag_queries_in_a_batch.query_and_aggregate_by_tags_in_a_query_session_batch` loses its document load to
it and keeps the `batch.Events` reads and the exact stream ids. Items 4 (TagValue conflict scope) and 5 (archived
partitioning) have nothing to map onto in Fisher; both flags stay false with the reason in
`FisherComplianceFixture.Jfx342.cs`, and their new facts are skips. jasperfx#1556 needed nothing (no skip existed).
Compliance grows by 7: `DcbAppendConditionCompliance` 35 → 38, `DcbTagLifecycleCompliance` 40 → 42,
`DcbTagQueryAndConsistencyCompliance` 41 → 42, `StreamArchivingCompliance` 35 → 36.

`StreamEventState` and `StreamEvents` write `JasperFx.Events.AspNetCore`'s `StreamStateResponse` / `EventResponse`
(jasperfx#1535) and name them in their OpenAPI metadata; Fisher's own records are `[Obsolete]`, for removal in Fisher 3.
Six new `Fisher.AspNetCore.Tests` facts (84 → 90) pin the body byte for byte against the obsolete records under both
casings, and the metadata. **This turn was gated on net11.0 only** (Jeremy, 12/28): the net10.0 halves of the counts
above are the net11.0 run's deltas applied to the last net10.0 run, not a net10.0 run of their own.

## Turn 2 of 2026-12-27: JasperFx 3.41, Weasel 10.6.2, fisher#804

JasperFx 3.41.0 and Weasel 10.6.2, no compile break. The Q14 split of the tenant-view identity-map fact accepts
Fisher's refusal to store a second instance under a mapped id, so the `each_tenant_view_keeps_its_own_identity_map`
skip is gone. The marten#6412 facts (strong-typed `<T, TId>` `FetchForWriting`/`FetchForExclusiveWriting`, hierarchy
on an identity-map session) pass with no change; the expected-version one gets exactly
`EventStreamUnexpectedMaxEventIdException`, so no jasperfx#1556 skip was needed. Three local strong-typed fetch tests
they cover are retired. `SupportsChainedJoins` is on: Fisher keeps its chained joins (#55), the refusal fact skips by
the flag and `a_join_of_a_join_answers_every_joined_row` passes.

**fisher#804 is closed.** Every remaining LINQ shape translates as on Marten and Polecat, and no compliance fact is
skipped for it any more: chained string methods (`x.Name.Trim().ToLower()`), an ordering key computed from a
single-value projection (`Select(x => x.Number).OrderBy(n => n % 3)`, `n.Length`), an ordering after a grouped
`Select` by a member it bound to the key or an aggregate, composite `GroupBy` keys (anonymous type, initializer or
`ValueTuple`), a `Select` after a join, a join result that is one document (`(x, o) => o`) filtered or ordered by its
members, and .NET 11's tuple `Join`. That last one had regressed silently: the GA overload carries an optional null
comparer, so fisher#800's refusal never fired and the old `InvalidCastException` was back behind the skip. The only
known-gap skip left in the whole enrolment is `PatchingCompliance.remove_complex_elements_by_predicate` (upstream).

**fisher#811 is closed** with its last two items. Flat tables build their SQL through `Weasel.Storage.Flattened`
(`SqliteFlatTableDialect`, `SqliteFlatTableValues`; Fisher's column maps and parameter setters are deleted), with the
exact SQL and bound values pinned by `flat_table_statements`, run green on the old code first. Every `fi_events`
hydration goes through `FisherEventRowReader` on Weasel's `EventRowReaderBase`, keeping Fisher's TEXT conversions,
alias-first type resolution, binary-row upcasts, the unwrapped binary-serializer and `UpcastingException` refusals, and
stream reads that never read `stream_id`; `event_row_hydration` pins what a failure carries. Both measured as no
regression (CLAUDE.md, "Row readers" and the flat-table section). **fisher#643** has nothing left that can be done now:
the rewrite half shipped earlier and the backfill half is on hold, so `BackfillCompliance` stays excused, as on Marten
and Polecat.

## The batch of 2026-12-27: JasperFx 3.40, Weasel 10.6.1, fisher#822, Q12, Q6, part of #811

JasperFx 3.40.0 (from 3.39.0) and Weasel 10.6.1 (from 10.5.2), no compile break. The jasperfx#1549 fact
(`SubscriptionCompliance.a_timeout_inside_the_subscription_pauses_the_shard_as_a_transient_failure`, fisher#822) passes
with no Fisher change: Fisher runs subscriptions through JasperFx's shared execution, and has no tenant-partitioned
enrolment for jasperfx#1553 to bite. The new `ProjectionRolloutCompliance` suite is excused in
`compliance_suite_inventory` until fisher#816, as Marten and Polecat excuse it; `CanStoreRollouts` stays false.
**Q12** (Jeremy: "Fisher adopts Weasel rules"): union case tests come from Weasel's shared `UnionShape` (weasel#978) and
Fisher's `UnionCaseTests` is gone. That changes which union queries are refused in both directions; the table is in the
migration guide and `union_case_shape_rules` pins each row. **Q6**: a `Select` of an index past the end reads the
element type's default, as on Marten and Polecat, so `SelectsAnIndexPastTheEndAsDefault` is on now. **#811**: the
session's version tracker is Weasel's `StorageVersionTracker` and the foreign-key write order runs on Weasel's
`ForeignKeyWriteOrder`; items 3 and 4 (flat tables, the events row reader) are still open. The marten#6497, #6485 and
#6490 parity tests are in `Fisher.Tests/Events/marten_parity_64*`; none of the three bugs is present in Fisher.

## JasperFx 3.39: fisher#814 and fisher#815

JasperFx 3.39 (from 3.38.2) adds no compliance suite, only facts behind new capability flags (jasperfx#1538, #1545).
`FisherComplianceFixture.Jfx339.cs` and `FisherDocumentComplianceFixture.Jfx339.cs` turn on what Fisher supports, which
is nearly all of it, and say why beside each flag left off: `SupportsIdentityMapForAggregates` (never read),
`ExcludesArchivedEventsFromLiveFetchesForWriting` (Fisher keeps archived events in the fold),
`SupportsExpectedVersionAssertions` (Fisher has none), `SelectsAnIndexPastTheEndAsDefault` (Fisher's `Select` throws
`IndexOutOfRangeException` past the end) and `SupportsHoldingASaveAtCommit` (SQLite serializes writers). One fact is
skipped by name: `each_tenant_view_keeps_its_own_identity_map`, because storing a second instance under a mapped id
throws in Fisher. The union fact found one Fisher bug: `(x.U.Value as Case).Member` matched nothing, and now reads the
case as the cast does. Fisher's copies of the natural-key and prior-version-mark validations, the side-effect scan,
`BuildEvent`'s envelope branch and the tag value-type checks are deleted in favour of JasperFx's (jasperfx#1526, #1533).
The parked-identities and high-water health checks forward to JasperFx's (jasperfx#1532), keeping their public types;
the high-water check now judges `HotCold` as well as `Solo`. `IDocumentWriteOperations.ForTenant` forwards to the
session's own (jasperfx#1502). Local tests a shared fact now covers are deleted; those asserting more (raw rows, SQL
text, Fisher-only shapes, doc samples) stay. fisher#815: `Fisher.AspNetCore` takes `JasperFx.Events.AspNetCore` for its
ETags, conditional responses and cursor envelope, with every public type where it was. Projection rollouts (#816) are
not in the package yet, so `ProjectionRolloutCompliance` is not enrolled.

## The issue sweep of 2026-12-25: fisher#806, #809, part of #804, Marten 10.7 parity, JasperFx 3.38.2 and Weasel 10.5.2

`DeleteExpectedVersion` / `DeleteExpectedRevision` (fisher#806, marten#6285) are built on Weasel 10.5's version-checked
delete (weasel#962) through `FisherStorageRules.BuildVersionCheckedDeleteStatement`. fisher#809's same-session pins found
that `Delete<T>(id)` on a strong-typed id threw `InvalidCastException`; a by-id delete is now coerced as
`LoadAsync<T>(object)` coerces. Three of #804's shapes are translated (`Equals()` calls, and a condition that names no
document member, which covers captured nullable guards and `Contains` over a static collection), so their
`linq_where_compliance` and `linq_date_compliance` gap entries are gone. Ported from Marten 10.7: marten#6384, #6436,
#6457, #6405 and #6419; about thirty more are pinned as not affected. JasperFx 3.38.2 brings jasperfx#1517 and #1519 and
two more `EventAppendCompliance` facts; Weasel 10.5.2 brings weasel#966-#968. No compile break from either.

## JasperFx 3.38.1

JasperFx 3.38.1 (from 3.36.2, spanning 3.37.0 and 3.38.0), for the joint release with Marten 10.7.0 and Polecat 6.5.0.
No compile break. 3.37.0 adds eight `PatchingCompliance` facts behind two opt-in flags, and Fisher opts in to both:
a patch `Remove` from an absent member leaves it absent (jasperfx#1498, fixed here by #802), and the predicate form of
`Remove` honours `RemoveFirst`/`RemoveAll` (marten#6406, which Fisher already followed). 3.38.0 makes the parked
identity facts wait for the daemon's shards as well as the store's progression (jasperfx#1499), and 3.38.1 is
jasperfx#1506: a composite rebuild under per-tenant partitioning recorded each tenant's progress at the highest
seq_id of all tenants.

## The 2.4 batch: fisher#792-#801, JasperFx 3.36.2 and Weasel 10.4.1

Fixed from the shared suites' known gaps, each un-skipping its facts: a save's tombstones run after its appends and a
replaced (compacted) event keeps its tag rows (#792); a refused natural key claim names both streams (#793); a
progression write's parked count is written, zero included (#794); a stored event reads back by its type name first,
and one no name resolves fails the read (#795); a session naming no tenant under database-per-tenant is
`DefaultTenantUsageDisabledException` (#796); a save orders its document writes by foreign key, and the identity can be
the foreign key (#797); one timestamp per save, `CreatedSince`/`CreatedBefore`, strict `ModifiedSince` (#798);
`Increment` on a dictionary entry (#799); a projected collection `Count`, a negative index in a `Select`, and an
ordering comparer (#800, part); an EF-backed aggregation's side effects through `session.EfCoreContext<TDoc, TContext>()`
(#801); a patch `Remove` from an absent member leaves it absent (#802); LINQ follows SQL's null semantics, as Marten and
Polecat (#803, a behaviour change: `x.N != 3` and negations leave null rows out). The predicate `Remove` already followed
marten#6406's ruling (honour `RemoveFirst`/`RemoveAll` like the value form). JasperFx 3.36.2 and Weasel 10.4.1 are a
patch bump with no compile break.

## The JasperFx 3.35/3.36 shared suites, JasperFx 3.36.1 and Weasel 10.4.0 (2.3)

fisher#790, the same adoption as Marten 10.6.0 (marten#6366/#6367) and Polecat 6.4.0 (polecat#1250). It enrols the
forty-three suites JasperFx 3.35.0 and 3.36.0 moved up from the tests the three stores kept by hand, folds in fisher#789
(the fetch matrix), and deletes the Fisher tests a shared fact now fully covers. Mechanics are in CLAUDE.md ("Compliance
suites"); the seams are `FisherComplianceFixture.Jfx335.cs` and `FisherDocumentComplianceFixture.Jfx335.cs`.

**Capability flags left false**, each with its reason beside it: `SupportsRichAppendMode`, `SupportsHStoreTagStorage`
and `SupportsEventTimestampOverrides` (QuickAppend only, tag tables only, database timestamps); `SupportsTenantPartitionedEvents`,
`SupportsEventTypeAliases`, `SupportsEventSkipping` (features Fisher does not have); `SupportsHotColdCoordinatorHosts`
(refused by design, a store is a file); `SupportsCoordinatorPausedShardRestart` (Fisher's coordinator runs no health
check); `SupportsExternalTableForeignKeys`; and the LINQ claims `SupportsWhereAfterSelect`, `SupportsWhereAfterAnonymousSelect`,
`SupportsDistinctByAfterSelect`, `SupportsComputedAggregateSelectors` and `LinqFollowsCSharpNullSemantics`.

**Fisher bugs the suites found, fixed in 2.3:**

- A `Where` (or a `Count`/`Any`/`First`/`Single` predicate) after a `Select` was parsed against the document, so
  `Select(x => new { V = x.Number }).Where(y => y.V > 28)` filtered on a document member called `V` and answered as if
  the filter were wrong or absent (jasperfx#1490). It is refused by name now.
- `DeleteWhere<TSubClass>` (and `HardDeleteWhere`, `UndoDeleteWhere`, `Patch<TSubClass>(predicate)`) reached every
  matching row of the hierarchy, not only the sub-class's.
- `Rename(oldName, x => x.Inner.Member)` renamed the document's top-level `oldName` instead of the target's sibling.
- `CompactStreamAsync(Guid.Empty)` / `(null or "")` was refused naming the request rather than `streamId` / `streamKey`,
  and a null stream key failed to bind ("Value must be set") in `FetchStreamAsync`, `AggregateStreamAsync` and `FetchLatest`.
- A second `AddAsyncDaemon()` for the same store registered a second coordinator and hosted service, so two daemons ran
  over one file.

**Facts skipped by name as known Fisher gaps** (`FisherComplianceKnownGaps`), each to be removed when fixed. The 2.4
batch (fisher#792-#801) fixed the rest of the 2.3 list; what is left:

- `PatchingCompliance.remove_complex_elements_by_predicate`: the fact predates marten#6406's ruling and expects every
  match under the default `RemoveFirst`; Fisher follows the ruling, and the fact is being changed upstream.
- LINQ (fisher#804): closed on 2026-12-27 (turn 2), every skip gone; see the top of this file. A join of a join stays
  translated, behind JasperFx 3.41's `SupportsChainedJoins`.

**Duplicates deleted:** 170 Fisher test methods across 33 files (most of them LINQ, streaming results and the vector
projection), matched through the suites' "Fisher file.cs::method" provenance comments and only where every covering
fact passes on Fisher. Theories and documentation samples stayed.

**Weasel 10.4.0** ships the binary-document types Fisher kept copies of for `IBinaryDocument` (weasel#956):
`Weasel.Storage.DocumentBinaryDataBinder<TDoc>`, a `ChangeTracker<T>` that compares the payload itself, and
`Weasel.Core.BinaryDocumentTypeInfoResolver`, which Weasel's `SystemTextJsonSerializer` applies in its constructors and
`Configure()`. Fisher's three copies are deleted; `StoreOptions.ExcludeBinaryDataFromJson()` keeps one `ExcludeFrom`, now
Weasel's, for a resolver replaced straight on `serializer.Options`.

**`LinqJoinCompliance` has two facts only .NET 11 compiles** (the tuple overloads of `Join`), so the compliance counts
below differ by framework and are written "N (M on net11.0)"; `scripts/check_scoreboard.py` reads both forms.

## Binary documents and JasperFx 3.33.0 (2.2)

The port of marten#6351 (marten#6355), after polecat#1244.

- **JasperFx 3.33.0** (from 3.32.1) brings the `JasperFx.IBinaryDocument` marker (jasperfx#1460).
  `JasperFx.Events.ComplianceTests` 3.33.0 ships 90 suites, one of them new and enrolled: `BinaryDocumentCompliance` (8),
  with `SupportsBinaryDocuments` on.
- **Binary documents.** A document implementing `IBinaryDocument` keeps its payload in a nullable `binary_data BLOB`
  column, never in the JSON, and gets it back on every whole-document load. `DocumentBinaryDataBinder` is last in both
  binder lists, `SqliteStorageDialect` maps `StorageColumnType.Binary` to `SqliteType.Blob`, the serializer's resolver is
  wrapped by `BinaryDocumentTypeInfoResolver` (in `Serializer`'s constructors and again when the store is built), and a
  dirty-tracked session's tracker list wraps each binary document's tracker in one that also compares the bytes. See
  `docs/documents/binary-documents.md`.

## JasperFx 3.32.1 and Weasel 10.3.0 (2.2)

The Marten 10.5 / Polecat 6.3 parity batch: DateOnly tags and ids, and the Marten fixes since 12/15 that apply to Fisher.

- **JasperFx 3.32.1** (from 3.26.0, through 3.27-3.32.0) brings `TagValueCodec` (jasperfx#1453), the one invariant text
  form of a tag value, and `EventRegistry.KnownEventTypes()` (jasperfx#1451). `JasperFx.Events.ComplianceTests` 3.32.1
  ships 89 suites, two of them new and both enrolled: `DcbDateOnlyTagCompliance` (6) and `DateOnlyIdDocumentCompliance`
  (7). `DcbTagAttributeCompliance` went from 11 to 12 with `SupportsDcbTagMemberDiscovery` on.
- **Weasel 10.3.0** (through 10.2.0) brings `StorageColumnType.Date` and `DateOnlyIdentification` (weasel#951).
  `SqliteStorageDialect` maps `Date` to TEXT; it threw before.
- **DateOnly tags (fisher#779).** A TEXT tag column holding `TagValueCodec.Format`'s `yyyy-MM-dd`.
  `EventTagWriter.ToDatabaseValue` is the one write-side conversion, so the tag rows, the DCB version keys, `HasTag`,
  `EventQuery.TagValues` and `AssignTagWhere` all agree; tags read back go through `TagValueCodec.Parse` and
  `TagValueCodec.TryResolveWrapper`, and tag value listing pages on the same text.
- **DateOnly ids (fisher#779), raw and wrapped.** A TEXT id column holding `DocumentIdentity.FormatId`'s `yyyy-MM-dd`.
  `DateOnlyIdentification` is closed statically in `DocumentProviderRegistry` (Native AOT, as for the other four), and a
  wrapped day gets `StrongTypedIdentification<TDoc, TId, DateOnly>`, which refuses `default` too. The dialect, the JSON
  id array, `IdMember`, the diagnostics id parse, `FisherStorageRules`, the single-stream projection factory and the
  registered-wrapper JSON converter all learned DateOnly.
- **fisher#776:** `EventGraph.RegisterTagType` refuses an inner type outside `TagValueCodec.SupportedValueTypes` where it
  is registered (`EventGraph.TagTypes.cs`, as Marten and Polecat), the store refuses one registered around it when it is
  built, and discovery passes over an identity wrapping one with a warning.
- **jasperfx#1451:** `EventGraph.KnownEventTypes()` returns `_eventTypes`' keys, so a `[DcbTag]` member's type on an
  `AddEventType` event gets a tag table with no `RegisterTagType`. `dcb_parity`'s refusal test moved to a projection
  with no `[DcbTag]` events, because the old one is now discovered.
- **marten#6329:** `UnionCaseTests.RequiredToTellApart`, so rows stored before a case gained a property stay visible to
  LINQ. **marten#6346:** EF Core projection aggregates load in one query per thousand ids after the change tracker.
  **marten#6335:** an unregistered value-type wrapper is compared at its inner value (bare, or one key down when STJ
  writes `{"value":…}`); it used to be refused by Microsoft.Data.Sqlite. **`StreamAggregate`** reads with
  `FetchLatest`, so an Inline snapshot is served rather than refolded. Pin tests: the union patch refusal, join ordering
  by a side's Id (Bug_6318; Fisher never had it), raw and wrapped DateOnly projection identities (jasperfx#1458).

## JasperFx 3.26.0

- **JasperFx 3.26.0** (from 3.25.0) needs no code in Fisher. jasperfx#1403 makes the version-member rule shared
  (`AggregateVersioning.VersionMemberFor(Type)`); Fisher has no copy of it to replace, because document versioning maps
  `IVersioned` / `IRevisioned` through the interface map in `DocumentMetadata.ApplyConventions`. jasperfx#1409 / #1425
  change `ProjectionCoordinatorBase`'s log levels, and Fisher's coordinator does not derive from it. jasperfx#1423 (the
  aggregate evolver generator now reads every aggregate parameter) leaves Fisher's build warnings unchanged.
  `JasperFx.Events.ComplianceTests` 3.26.0 ships the same 87 suites as 3.25.0, and the counts below are unchanged.

## JasperFx 3.25.0 and Weasel 10.1.0 (2.1)

- **JasperFx 3.25.0** (through 3.24.x) is the DCB parity release with Marten 10.2 / Polecat 6.2 (jasperfx#1419 / #1420).
  `JasperFx.Events.ComplianceTests` 3.25.0 ships 87 suites, two of them new and both enrolled:
  `DcbStreamIdentityTagCompliance` (13, green) and `SingleTagProjectionCompliance` (14: 13 green, the identity-less
  fact skipped because every Fisher document needs an identity member). See "DCB tags" in CLAUDE.md for
  `SingleTagProjection`, `[AggregateByTag]`, `RebuildSingleTagAsync` and the composite tag-loading fix. jasperfx#1421
  moved System.Linq.Dynamic.Core into `JasperFx.DynamicLinq`; Fisher needs no reference (Fisher.Tests gets the engine
  through the compliance package).
- **Weasel 10.1.0** carries weasel#941/#942: `DatabaseBase.AddTenantId` / `RemoveTenantId` / `TenantIdsSnapshot`, which
  Fisher now writes tenant ids through (fisher#763, replacing #761's interim `Describe()` override), and
  `MasterTableTenancyBase.MigrationLogger`, set from `StoreOptions.MigrationLogger`.

## Composite members that didn't change keep their tables (fisher#109, 2.1)

`KeepUnchangedMembers` on a single-stage composite (jasperfx#684, as polecat#1147). Members keep their own versions
rather than taking the composite's (fisher#638's `OverwriteVersion` is skipped for that case), and the rebuild teardown
asks `CompositeProjection.MembersToTearDownAsync` which members to clear, leaving a kept member's tables and progression
rows alone. `CompositeKeepUnchangedMembersCompliance` is enrolled and its excuse is gone; `composite_keep_unchanged_members`
makes a real bump across two stores over one file, which the suite (it deletes the composite's row) never exercises. A
multi-stage composite still tears down and replays every member.

## JasperFx 3.23.0 and Weasel 10.0.1 (2.0.0)

The GA pins, and one bug fixed before GA.

- **JasperFx 3.23.0** is the Event Model labels and AOT manifest release (jasperfx#1362–#1376). Nothing in it reaches
  Fisher's storage: no compile break, and `JasperFx.Events.ComplianceTests` 3.23.0 ships the same 85 suites as 3.22.0,
  file for file, so the enrolled set and its counts are unchanged.
- **Weasel 10.0.1** brings weasel#928 for Weasel.Sqlite: adding a column whose default is not a constant now rebuilds
  the table (create, copy, swap, recreate the indexes). SQLite refuses `ALTER TABLE … ADD COLUMN` with a non-constant
  default on a table that has rows. For Fisher that column is `created_at`, whose default is
  `SqliteTimestamp.NowExpression`, so turning `CreatedAt` metadata on for a document type whose table already holds
  rows used to fail the migration at startup. It now migrates. No Fisher test pins this; the Weasel fix is tested in
  Weasel.
- **`Insert()` of an id already stored throws `DocumentAlreadyExistsException`** (fisher#751), as on Marten and Polecat,
  rather than SQLite's `UNIQUE constraint failed`. So `OnException<DocumentAlreadyExistsException>()` in a Wolverine
  error policy now matches on Fisher.
  - `SqliteDocumentExceptionTransform` goes on every document type's `DocumentStorageDescriptor` through Weasel's
    `IOperationExceptionTransform` seam, so each path that runs the closed-shape operations through
    `OperationBatchExecutor.TryTransform` gets it: the session's batch, the projection batch, and
    `BulkInsertAsync(InsertsOnly)`, which queues `Insert()`s. All three insert operations (no concurrency, optimistic,
    numeric revisions) share it.
  - **Only the primary key.** The match is the extended code `SQLITE_CONSTRAINT_PRIMARYKEY` (1555) plus the table's
    `id` column in SQLite's message, so a user's unique index (`SQLITE_CONSTRAINT_UNIQUE`, 2067) still surfaces as the
    `SqliteException` it always did. That is narrower than Marten, which maps every unique violation on the document
    table. Only an insert can raise it: the upsert and overwrite settle a key conflict with `on conflict`, and the
    update never writes the id.
  - The `SqliteException` is the inner exception. Under conjoined tenancy the key is `(tenant_id, id)`, so the same id
    in another tenant is not a duplicate.
  - Tests: `inserting_an_existing_document` (Guid, string and integer ids; optimistic and numeric revisions; among
    other operations, with the rollback; twice in one session; bulk insert; conjoined; and two unique-index cases that
    must stay `SqliteException`). `storing_documents.inserting_a_duplicate_identity_fails` and
    `bulk_inserting.inserts_only_fails_on_a_duplicate` now assert the exception type.

## JasperFx 3.22.0: the shared projection-lag health check (fisher#736)

`AddFisherAsyncDaemonHealthCheck()` / `AddFisherAsyncDaemonHealthCheck<T>()` now register JasperFx's
`ProjectionLagHealthCheck` (jasperfx#1359 / #1360), the check Marten, Polecat and Fisher used to carry three copies of
(see fisher#728 below). Fisher's copy of the logic is gone.

- **The registration is `ProjectionLagHealthCheck.CreateRegistration<T>`**, so each registration has its own tracker,
  as a second single-file store needs. Names and tags are unchanged: `AsyncDaemonHealthCheck`,
  `AsyncDaemonHealthCheckNameFor<T>()` (`ProjectionLagHealthCheck.NameFor`, the same string), `Fisher`, `AsyncDaemon`
  and the store type name on the generic overload.
- **The databases go through the token-taking function**, so the `DynamicTenancy.RefreshAsync` call and
  `Tenancy.AllDatabases()` are kept, and the check still works on an ancillary store's proxy.
- **The public nested types stay, as thin adapters**, so the API does not move between rc and GA:
  `AsyncDaemonHealthCheckSettings` derives from `ProjectionLagHealthCheckSettings`, `ProjectionStateTracker` from
  `ProjectionLagTracker` (`LastProjectionsChecks` is `LaggingShards`), and `AsyncDaemonHealthCheck` from
  `ProjectionLagHealthCheck`. All three are still sealed. The non-generic overload still registers the settings,
  `TimeProvider.System` and `ProjectionStateTracker`, but the check times its shards with its registration's tracker.
- **`ProjectionLagHealthCheckCompliance` is enrolled**, 6 of 6 green. `FisherComplianceFixture`'s registration calls
  `AddFisherAsyncDaemonHealthCheck` itself and reads it back from `HealthCheckServiceOptions`, which is why
  `Fisher.Tests` now references `Fisher.AspNetCore`.

## One database per file under dynamic tenancy (fisher#737)

`DynamicTenancy` builds one `FisherDatabase` per `SqliteDatabaseIdentity.KeyFor`, as #252 made
`SeparateDatabaseTenancy` do, so two runtime tenants sharing a file in a conjoined store get one database, one
connection pool, one `AllDatabases()` entry (so `GetRecentStreamsAsync` reads the file once) and one daemon.

- **Two maps.** The lock-free cache is `_tenants`: tenant (case-insensitive) to `ResolvedTenant(TenantId, Database,
  DatabaseKey)`. `DatabaseFor`, `ExistingDatabaseFor` and `TenantIdFor` read it without a lock, as before. Under
  `_registering`, `_databasesByKey` maps the key to the database and the set of tenants resolved to it, and
  `AllDatabases()` returns a published array snapshot of it.
- **`TenantId`.** A database built while other known tenants (an `InMemoryTenantSource`'s, a registry's seeded ones)
  name the same file is built shared, as #252 builds one: identifier `acme+globex`, `TenantId` null. A tenant that
  appears later joins the database it finds, which then calls `FisherDatabase.ShareAmongTenants()`: `TenantId`
  becomes null, one way only, and the identifier stays, because the hosted daemon is keyed by it. A file that held two
  tenants in this process is built shared again even if only one comes back, since the other's rows are still there.
  `TenantIdFor` keeps each tenant's spelling on `ResolvedTenant` rather than reading the database's `TenantId`.
- **Revocation is reference counted.** Suspending, removing (`OnTenantRevoked`) or `ForgetTenantAsync` drops the
  tenant and disposes the database only when it was the last tenant on it, so the other tenant keeps the database,
  its pool and its daemon. The hosted service retires a daemon when its identifier leaves `AllDatabases()`, which now
  happens only with the last tenant.
- **Private `:memory:`** keys (`IsSharedAcrossDatabases` false) are keyed per tenant, so still one per tenant.
- Weasel's `TenantIds` on a shared database is the tenants resolved to it, added on join and removed on release.
- Tests: `dynamic_tenancy_one_database_per_file` (in-memory and registry sources, the daemon and the hosted service).

## The shared-file guard under dynamic tenancy (fisher#733) and `[SoftDeletedAtMetadata]` (fisher#734)

`DynamicTenancy` now overrides `SharedFiles()` and keeps an index of the tenants it knows, grouped by
`SqliteDatabaseIdentity.KeyFor`, so #257's rules hold for runtime tenants as they do for configured ones.

- **At startup.** The constructor seeds the index from what a source lists without I/O: every tenant of an
  `InMemoryTenantSource`, a registry's seeded tenants (`MasterTableTenantSource.SeededRegistrations`). The default
  tenant joins it when `DocumentStore` reads `Tenancy.Default`. `DocumentStore`'s existing
  `AssertTenantsSharingAFileCanBeToldApart(options, Tenancy)` then checks it, so the message is the static one.
- **At every registration after that.** `DocumentStore` calls `GuardRegistrations()` right after that check, and
  from then on `register` (reached from `DatabaseFor`, `ExistingDatabaseFor`, `RefreshAsync` and `Default`) runs the
  one-file overload of the guard under a lock before it builds the database. The lock is taken on a cache miss only.
  Before that call nothing is checked per registration, because the configuration is not final when
  `Tenancy.Default` is read.
- **A refresh registers every tenant that passes and then throws the first refusal**, so host startup fails with it
  and the daemon's tenant poll logs it each tick. The registry's control-table rows are first read there.
- The tenant already using the file keeps it. A revoked tenant (suspended or removed) leaves the index;
  `ForgetTenantAsync` does not remove it. A private `:memory:` key never counts as shared here
  (`SqliteDatabaseIdentity.IsSharedAcrossDatabases`): each tenant has its own `FisherDatabase`, so its own memory
  database. When a shared file appears, the tenancy republishes `StoreOptions.SharedTenantFiles`, so a type mapped
  lazily later is caught at provisioning.
- One `FisherDatabase` per file since #737, below.

`[SoftDeletedAtMetadata]` is a sealed subclass of `[DeletedAtMetadata]`, which is unsealed with `Apply()` sealed,
the shape #731 used for `[SoftDeletedMetadata]`. Property and field targets, as in Marten and Polecat. Neither name is
obsolete. Tests: `dynamic_tenancy_shared_file_guard`, `soft_deleted_at_metadata_attribute`.

## The projection-lag health check (fisher#728)

`AddFisherAsyncDaemonHealthCheck()` / `AddFisherAsyncDaemonHealthCheck<T>()` in `Fisher.AspNetCore`, Marten's
`AddMartenAsyncDaemonHealthCheck` as it is after marten#6189: Unhealthy when a shard of an async projection is
`maxEventLag` (100) events or more behind the high-water mark, and with `maxSameLagTime` only once it has sat at one
sequence that long, counted from the first check that saw it lagging there. Same descriptions, no result `Data`, as
in Marten.

- **Store-neutral logic.** It needs only `ProjectionGraph.All`, `ShardName` and
  `IEventDatabase.AllProjectionProgress`, so Marten, Polecat (polecat#1190) and Fisher carried the same code. It now
  lives in JasperFx.Events as `ProjectionLagHealthCheck` (fisher#736, above).
- **Databases through `Tenancy.AllDatabases()`**, refreshing a `DynamicTenancy` first, as the high-water check does:
  a marker store arrives as a `DispatchProxy`, which is not an `IEventStore`. Database per tenant is checked file by
  file (`every_tenant_database_is_checked`).
- **The generic overload keeps its own tracker**, and has to: a single-file store's database is identified as
  `"Fisher"` whichever store it belongs to.
- **No daemon-mode gate.** It only reads `fi_event_progression`, so it answers the same in a process that does not
  run the daemon, and a file the daemon never ran against has no `HighWaterMark` row and is Healthy.
- **The tests drive a daemon built from the store, not a hosted one.** A hosted coordinator restarts a stopped shard
  on its next poll, and `JasperFxAsyncDaemon.StopAgentAsync` stops the high-water agent when the last shard stops, so
  a second projection keeps running beside the one that is made to lag.

## JasperFx 3.21.1: tag type discovery and query-session tag reads (fisher#721)

From JasperFx 3.21.0. The two DCB pieces Marten had and Fisher lacked, lifted into JasperFx.Events
(jasperfx#1349 / #1350, PR jasperfx#1354), plus per-assembly names for the generated `[DcbTag]` readers and input
parsers (jasperfx#1348 / #1352 / #1353), which nothing in Fisher referenced by name.

- **Tag type discovery** (`SupportsTagTypeDiscovery` on): `EventRegistry.AutoDiscoverTagTypes` is **on by default**,
  as in Marten, and `DocumentStore`'s constructor calls `DiscoverTagTypesFrom(Projections.All)` before
  `AssertValidity`. A discovered tag type is one more empty tag table, created by the ordinary migration, and costs an
  append nothing unless an event carries the tag, so SQLite's single writer gives no reason to differ.
  `RestoreV1Defaults()` turns it off. `opts.Events.AutoDiscoverTagTypes` forwards to the registry.
- **Tag reads through a query session** (`SupportsTagQueriesThroughQuerySession` on): no Fisher change, the query
  session's `Events` is the full `EventOperations`.

`DcbTagQueryAndConsistencyCompliance` went from 33 to 37. No new suite.

## JasperFx 3.21.0: DCB parity with Marten 10 (fisher#716)

From JasperFx 3.20.1. The DCB parity release (jasperfx#1342 / #1343): `[DcbTag]`, the tag rules lifted onto
`EventRegistry`, and `EventRegistry.ApplyEventTags`, which `EventGraph.BuildEvent` now calls on both branches.
Three suites are new and enrolled, all green: `DcbTagRuleCompliance` (9), `DcbTagAttributeCompliance` (11) and
`DcbIdentityFromTagCompliance` (6), with `SupportsTagRules` and `SupportsSharedTagSources` on.
`DcbHasTagLinqCompliance` (6) is green too, since `HasTag` got a parser (`SupportsHasTagLinqPredicates` on). What
Fisher still lacked against Marten was store-neutral and filed upstream: tag type auto-registration from a projection
identity (jasperfx#1349) and the tag reads on the shared `IQueryEventStore` (jasperfx#1350). Both arrived in 3.21.1
(fisher#721, above). The same PR carries
fisher#717 (nullable cursor keys), #718 (coordinator lifecycle lock, `ExposeDynamicTenantSource()`) and #719 (error
reference pages).

## JasperFx 3.20.1: the identity-rebuild race (fisher#703)

From JasperFx 3.20.0. One fix in the shared `SubscriptionAgent`
([jasperfx#1325](https://github.com/JasperFx/jasperfx/issues/1325)): a per-identity rebuild requested after a shard's
first batch committed, but before the agent recorded that commit, was refused with
`IdentityRebuildRefusal.ShardHasNeverCommitted`. The agent now holds the request until the commit is recorded. That
was fisher#703, `IdentityRebuildCompliance` failing intermittently. Delaying `FisherProjectionBatch.AfterCommitAsync`
by 500 ms turns the race deterministic: on 3.20.0 ten of the suite's 18 facts fail, refused as
`ShardHasNeverCommitted`, and on 3.20.1 all 18 pass.
No API change and no new suite.

## JasperFx 3.20.0: the CritterWatch 2.0 diagnostics (fisher#705–#710) and rebuild storage (fisher#708)

From JasperFx 3.19.0. Five new members, each with a throwing or null default and a fixture gate that defaults off,
so the bump alone breaks nothing. Fisher implements all four and turns every gate on:

- `SupportsDcbConflictDetails`: `DcbTagQueryAndConsistencyCompliance` went from 28 to 33. A failed boundary names the
  first conflicting event (read by the statement that detects the violation, so success costs the same) and the
  query's tag values the conflicting events carry (read only on the failure path).
- `SupportsReadingEventTags`: `EventTagReadCompliance`, 10 tests. `EventQuery.IncludeTags` and
  `QueryByTagsAsync(query, includeTags)`, one statement per tag type keyed on the page's sequences.
- `SupportsTagValueListing`: `TagValueListingCompliance`, 20 tests. `FetchTagValuesAsync` is a keyset range scan
  over the tag table's `(value, seq_id)` key.
- `SupportsDocumentIndexUsage`: `DocumentIndexUsageCompliance`, 10 tests. `DescribeIndexUsageAsync` lists the
  indexes; SQLite counts no index use, so every count is null and the note says so. The fixture replays
  `DocumentComplianceConfig.Indexes` as declared expression indexes.
- `SupportsSingleStreamRebuild`: `SingleStreamRebuildCompliance`, 12 tests. `IEventStore.RebuildSingleStreamAsync`
  by type or projection name forwards to `Advanced.RebuildSingleStreamAsync<T>`. The store now tracks every daemon it
  builds, as Marten does, so the suite's hand-built daemon takes the rebuild instead of it being refused.

fisher#708 adds `fi_rebuild_plan`, `fi_rebuild_queue`, and `mode` / `rebuild_threshold` on `fi_event_progression`,
in step with marten#6212 and polecat#1167. Nothing reads or writes them until jasperfx#1321's rebuild is built.

## JasperFx 3.19.0: counting the events in sequence ranges (fisher#700)

From JasperFx 3.18.1. `IEventDatabase.CountEventsInRangesAsync` (jasperfx#1312) ships with a throwing default and a
fixture gate that defaults off, so the bump alone breaks nothing. Fisher implements it and turns
`SupportsEventRangeCounts` on, so `EventRangeCountCompliance` is enrolled, 12 of 12 green and none skipped: its
archived facts run because Fisher archives, its tenant fact because Fisher has conjoined event tenancy. CritterWatch
counts a lagging shard's pending work with it, `(tenant, shard sequence, high-water mark)`, and its events processed
between two observations, so backlog, rate and ETA are in events rather than in sequence distance, which reads 69.9%
where the real progress is 30.3% on a store with archived ranges (CritterWatch#1711).

- **The pending event ages' shape, a count instead of a seek.** The ranges are one JSON array of
  `[after, upTo, tenant]` triples that `json_each` unpacks, and each gets a correlated
  `count(*) where is_archived = 0 and seq_id > after and seq_id <= upTo`. One connection, one command:
  `event_range_counts.a_long_list_is_answered_in_one_call` asks about 40,000 ranges.
- **Each count is a range over `ix_fi_events_archived_seq` `(is_archived, seq_id)`**, so no new index. Without a
  tenant term the index covers the count and the table is never read; with the conjoined tenant term each event in
  the range is looked up for its tenant. `event_range_counts.each_count_is_an_index_range` pins both plans.
- **The tenant is a predicate only under conjoined tenancy**, as for the pending event ages. A file with no event
  table counts 0 everywhere (fisher#332), and results echo every range in the order given, duplicates included.

## JasperFx 3.18.1, and `SubscribeFromPriorVersionMark()` refused on a version-bumped aggregate (fisher#696)

The JasperFx Fisher 2.0 GA goes out on (from 3.15.1, spanning 3.16.0–3.18.0; 3.15.2 was never published). No
compliance suite changed and nothing broke the build. It brings `AsyncOptions.StartsFromPriorVersionMark`
(jasperfx#1293/#1295), which the port of marten#6186 reads: a version-bumped async single-stream or multi-stream
projection, or a composite projecting one, that starts from the prior version's mark is refused when the store is
built, because Fisher runs no backfills (fisher#643) and the new version's table would be built without the history
below the mark. Reproduced before the fix: a Version 2 tally read 1 where 4 events existed.

## JasperFx 3.15.1 and Weasel 10.0.0 (fisher#690)

The pins the 2.0.0-rc.2 publish goes out on, with no Fisher code change. Fisher bundles the 3.15.1 source generator,
so an application referencing Fisher alone gets the `JFXEVT010`–`JFXEVT017` natural key analyzers (fisher#690).
3.15.1 ships one new suite, `CompositeKeepUnchangedMembersCompliance` (jasperfx#684), excused in
`compliance_suite_inventory` until fisher#109 made rebuild teardown honour `MembersToTearDownAsync` (enrolled in 2.1).

## Natural keys at parity with Marten 10, and exclusive writes that lock (fisher#679, #688, #689)

**After 2.0.0-rc.2, two decisions brought the last differences in line with Marten 10 and Polecat 6:** a bare
`string` natural key on a string-identity store is refused at store build (fisher#692), and a fetch for writing by an
unknown natural key starts a new stream instead of throwing `UnknownNaturalKeyException` (fisher#694). The shared
suites still don't pin the second (jasperfx#764), so `natural_key_parity` does.

For 2.0 GA, from the Wolverine natural keys review (wolverine#5897). See CLAUDE.md, "Natural keys at parity with
Marten 10" and the exclusive-writes paragraph under "SQLite divergences".

- **Mapped keys, `FetchForWriting(key, expectedVersion)`, `FetchManyForWriting` by key, `batch.Events`, and
  `Nullable<TKey>` refused as a type argument.** `MappedNaturalKeyCompliance` (7) and the 7 mapped facts of
  `NaturalKeyRegistrationCompliance` ran for the first time and passed with no fixture change beyond the flag.
- **Marten's per-lifecycle fetch plans, key-to-stream cache index and `NaturalKeyMovedException` are not ported**,
  deliberately: they save PostgreSQL round trips, and Fisher's "resolve, then fetch by stream id" already uses the
  write cache and the identity map by stream id.
- **The exclusive methods hold `BEGIN IMMEDIATE` to the commit.** `exclusive_writing` proves five concurrent writers
  never overlap, and that every way out releases the lock. The old `append_exclusive_behaves_as_append_optimistic`
  is rewritten: against the lock it waits for the first session, which it never committed.

## JasperFx 3.14.0 and the Marten 10.0 burn-down (2.0.0-rc.2: fisher#677, #678, #680–#684)

From JasperFx 3.12.1, spanning 3.13.0. Three suites arrive: `AggregateStreamStatsCompliance` (fisher#678, all
facts green, including the archived, conjoined and string-key ones the in-memory store never runs),
`NaturalKeyRegistrationCompliance` and `MappedNaturalKeyCompliance`. Mapped natural keys came with fisher#679 (see
the next section), so `SupportsMappedNaturalKeys` is on and the mapped facts run.

- **Event metadata and the document metadata columns are opt-in again** (fisher#682, marten#6144). See CLAUDE.md,
  "Fisher 2.0's default changes".
- **A null from an explicit natural key source removes the key; from an inferred one it does not** (jasperfx#1287).
  Fisher 1 and rc.1 ignored every null, so the inferred fact passed before the change and the explicit one failed.
- **fisher#677's cause was not the one the issue named.** A base class in the same assembly was always mapped. What
  failed was a non-virtual base property in ANOTHER assembly, which the compiler reaches through a hidden private
  forwarder on the derived class (Wolverine's `Saga.Version`). `inherited_metadata_members` takes its bases from
  `Fisher.TestUtils` for that reason, and fails 5 of 7 without the fallback.
- **fisher#683 needed no fix**: `fetch_plan_folds` ports marten#6147/#6148/#6145 and is green.
- **`ProjectLatestForCommit`** (fisher#685, marten#6149) landed with the Weasel 10.0.0 pins: the pending events
  are numbered and stamped through JasperFx's `ClientSideAppendPlanner.NumberAhead` from the version the commit
  starts at, and the commit keeps them. `SaveChangesAsync` refuses a stream whose expected version moved after
  the call. `project_latest_for_commit` fails 8 of 12 without the stamping.
- **`AggregateStreamToLastKnownAsync`** folds once (fisher#687, marten#6194).
- **Left for later**: the docs review and sample conversion from fisher#684's item 4 are fisher#657.

## Weasel 10.0.0-rc.1 (fisher#674)

From alpha.13, with no Fisher code change. Weasel.Sqlite now depends on Microsoft.Data.Sqlite 10.0.15 on net10.0 and
11.0.0 on net11.0, the versions Fisher already pinned in #670, so both frameworks restore with no NU1605 and no
.NET 11 prerelease.

## JasperFx 3.12.1 and the .NET 11 GA packages (fisher#670, #667, #671)

From JasperFx 3.11.0. On net11.0, Microsoft.Data.Sqlite, the Microsoft.Extensions hosting/DI packages and EF Core
are on 11.0.0; net10.0 keeps the 10.x floors. No .NET 11 prerelease is left in any restore graph. The two
compliance suites that changed (parked identities) are green with no Fisher change.

- jasperfx#1273: `FetchParkedIdentitiesAsync` fills `ParkedIdentity.NaturalKey` from `fi_natural_key_*`, one lookup
  per projection whose single-stream aggregate has a natural key, matched on stream and (conjoined) tenant. The
  parked identities health check lists the identities, ten per projection, as `id (natural key)` (fisher#667).
- fisher#671: `EventStoreUsage.SubjectUri` was the database uri, so the JasperFx `projections parked` and floor
  commands found no Fisher store. It is the store's uri now, as in Marten and Polecat.
- jasperfx#1272 refuses a Guid natural key at registration (`natural_keys`); jasperfx#1277's throwing composite
  rebuild moved no Fisher test.

## JasperFx 3.11.0 and Weasel 10.0.0-alpha.13 (2.0.0-alpha.7)

From JasperFx 3.10.0 and Weasel 10.0.0-alpha.11. No compliance suite changed. Four things reach Fisher:

- jasperfx#1256: the daemon builds a projection batch that failed transiently again through
  `IEventStore.ResiliencePipeline`, which Fisher answers with `StoreOptions`' own Polly pipeline. Its retry already
  handles `SQLITE_BUSY`, `SQLITE_LOCKED` and `SQLITE_PROTOCOL`, so a batch that lost a race for the write lock is
  built again, and one that outlasts the five retries pauses the shard with `IsTransient` true
  (`transient_batch_build_failures`).
- jasperfx#1254 (PR #1259): `WithRecordMetadata(..., tagTypes)` puts a record's DCB tags back onto an event. The
  step-through uses it, and Fisher's own tag copy from fisher#654 (PR #655) is gone.
- weasel#901: `EventLoaderBase` reports a parking request's unreadable events on the page itself, so
  `FisherEventLoader`'s `AsyncLocal` workaround is gone.
- jasperfx#1255: the extended progression writer writes `Parked` and `Unparked` with heartbeats off. Fisher's
  `parked_count`, counted in the batch's own transaction, stays as it is: a state stamped before the batch
  committed can still be written after it, and the writer never overwrites the batch's count.

## JasperFx 3.10.0: parked identities (fisher#652)

From JasperFx 3.9.0. 3.10.0 carries marten#6003's parking: a failing async projection identity is parked instead of
skipping its event or pausing the shard. Fisher adds `fi_parked_identities`, the batch's park/unpark/slice-index
writes inside its `BEGIN IMMEDIATE`, one identity's events by stream, tag, slice index or scan, a slice index table
per projection version that asks for one, and parking as the 2.0 default (`RestoreV1Defaults()` restores skip).
`ParkedIdentityCompliance` (31) and `MultiStreamParkedIdentityCompliance` (44) are enrolled, all green. The
`EventLoaderBase` workaround for unreadable events is filed as weasel#901.

## JasperFx 3.8.0 and Weasel 10.0.0-alpha.11 (2.0.0-alpha.4)

From JasperFx 3.6.0, spanning 3.7.0 and 3.7.1. 3.8.0 carries jasperfx#1242: the generated Evolve dispatcher applies
conventional `Apply` methods inherited from a base class. 3.7.0 added three seams with default members and a suite
each. Fisher implements the event-range marks on `IEventDatabase` (jasperfx#1215 / #1222) over a new
`fi_event_range_marks` table, stored like the projection floors so a mark outlives rebuild teardown,
`DeleteAllEventDataAsync` and tenant wipes; `EventRangeMarkCompliance` is enrolled, 12 of 12 green. Since then the
stored-event rewrite (`EventRewriteCompliance`, jasperfx#1215) is implemented over those marks and enrolled, 8 of 8
green: each page and its cursor are read and written in one `BEGIN IMMEDIATE` transaction. The projection backfill
(`BackfillCompliance`) is not implemented and its suite is excused in `compliance_suite_inventory` until the backfill
half of [fisher#643](https://github.com/JasperFx/fisher/issues/643). That half is deferred: Jeremy is holding
projection backfill, so its first implementation (#648) was reverted.

## Per-identity rebuild on JasperFx 3.6.0 (fisher#629)

JasperFx 3.6.0 and Weasel 10.0.0-alpha.8. `IdentityRebuildCompliance` (jasperfx#1201) is enrolled, 18 of 18 green.
Fisher supplies the re-fold loader (`FisherIdentityRebuildLoader`: the daemon loader's query narrowed to one stream),
`HardDeleteById`, and soft-deleted projection documents through the registrar. An idle shard's empty `(C, C]` batch
passes the fisher#402 floor check unchanged. `RebuildSingleStreamAsync` for an async single-stream projection goes
through a hosted daemon, refuses with `ShardLiveOnAnotherNode` when the row shows a live agent Fisher cannot reach,
and otherwise rebuilds offline (migration guide). Fisher's daemon refuses a projection kept in `StorageProviders`
storage, which has no `HardDeleteById`. The session answers `LastAppendedPosition`; strong-typed Guid ids and the
patch `guid_version` use `SequentialGuid.NextPostgresOrder()`. jasperfx#1225 (a stopped agent's `Stopped` status
is lost on `StopAllAsync`) is worked around in `rebuilding_one_stream_beside_a_daemon` until 3.6.1.

## `decimal` aggregates are exact (fisher#606)

SQLite's `sum`/`avg`/`min`/`max` ran in double over `json_extract`'s REAL, so `g.Sum(x => x.Amount) == 0.3m` missed
the group holding `0.1m` and `0.2m`, a 16-digit total and a 28-digit mean came back rounded, and `Min`/`Max` were wrong
for values no double holds. All four now read the JSON text (`IQueryableMember.JsonTextLocator`) through
`fi_decimal_*` aggregates Fisher registers on every connection, borrowed ones included, and the grouped forms carry an
`fi_decimal` collation so `HAVING`, grouped `OrderBy` and `Distinct` compare as numbers. `decimal_aggregates`
(17 facts, LINQ to Objects as the oracle) fails 14 on the previous build. Plain `Select`/`Where` beyond 15
significant digits is fisher#609. The collation is registered through Weasel's `SqliteFunctionRegistry.AddCollation`
(weasel#861).

## Comparing two decimal members is exact (fisher#615)

`x.A < x.B` and `x.A == x.B` over decimals compared their `json_extract` REALs, which are one value for decimals
that differ past the fifteenth digit. A comparison C# makes in `decimal` now compares both sides' `fi_decimal_key`s,
keyed from the JSON text (or from the INTEGER of an integral side), with fisher#595's and fisher#608's null answers.
`(decimal)x.Ratio` is refused by name, since C# rounds a double to fifteen digits first. `decimal_member_comparisons`
(20 tests, LINQ to Objects as the oracle) fails 14 on the previous build.

## `decimal` reads, comparisons and ordering are exact (fisher#609)

`Select`, `Where` (`==`, ranges, `IsOneOf`, `Contains`), `OrderBy`, a keyset cursor, `Distinct`, `DistinctBy`,
`GroupBy` keys, join keys and event-body queries over a `decimal` read the JSON text instead of `json_extract`'s REAL,
so values that differ past the fifteenth digit stay distinct. Comparisons keep the REAL as a band, so the duplicated
field's index still serves them. Ordering and grouping use an `fi_decimal_key` BLOB, which means an index no longer
serves `OrderBy` over a decimal. `decimal_precision` (20 facts) fails 16 of its first 19 on the previous build; two are pins, one tests the new
sort key, and one checks that decimal comparisons keep fisher#608's null-safe `!=` and negation.

## A null member compares as C# compares it (fisher#608)

`x.N != 3`, `!(x.N == 3)` and `!(x.N > 3)` dropped every row whose member was null or absent, where C# says
true. `!=` now renders `is not`, and a negation goes through `SqlNegation.Negate`: `is` / `is not` for equality,
`not coalesce(…, 0)` for a range, De Morgan over a compound. `!IsOneOf`, `!Contains` and modulo follow, and a null
in a `Contains` set matches a null member. `==` and ranges stay plain and still use an index. A string method on a
null member keeps SQL's answer, since C# would throw. `nullable_negation_semantics` (62 tests, LINQ to Objects as
the oracle) fails 50 of 62 on the previous build; `child_collections` gained one test, because its `All` test
pinned the old SQL answer for `s.Port != "Oslo"`.

## A float comparison binds the value its stored text reads back as (fisher#605)

`x.Weight == 0.3f` bound the widened double `0.30000001192092896` against the stored `0.3`, so it matched nothing
and ranges were off at the boundary. A float comparison value is now bound as `double.Parse(f.ToString("R"))` in
`ComparisonFilter`, `WhereInFilter` and raw SQL; `ExtractValue` keeps float/double conversions so a float compared
with a double member is still widened; and a double against a float member is moved onto the neighbouring float.
`float_comparisons` (33 tests, LINQ to Objects as the oracle) fails 30 of 33 on the previous build.

## Decimal arithmetic is folded, never computed in SQLite (fisher#603)

`x.Price - 0.1m < 0.2m` was rendered as `(price - 0.1) < @p0`, which SQLite computes in double, so a price of 0.3
matched. A decimal member ± constants, either side of the comparison, is now folded into one constant in .NET
`decimal` arithmetic (`0.3m - x.Price < 0.2m` becomes `price > 0.1`). Two decimal members, `float` arithmetic, a
`float` member widened to double, and any non-integral `%` (SQLite truncates both operands) are refused by name.
Integral and `double` Add/Subtract still translate. `decimal_arithmetic_in_predicates` (41 tests, LINQ to Objects
as the oracle) fails 29 of 41 on the previous build; `sql_injection_hardening`'s fractional-modulo test now pins
the refusal instead of the wrong answer.

## Comparing two members translates (fisher#595)

`x.A < x.B`, `x.A == x.B` and `x.A - 1 < x.B` failed with an internal `InvalidOperationException`, because the
where parser compiled one member side as a constant. They now render as two typed locators: `is` / `is not` for
equality, so two nulls are equal as in C#, and `coalesce(… < …, 0)` for a range, so a negation keeps the null rows.
Sides of different kinds, string-stored enum ranges, value-changing conversions and `decimal`/`float` arithmetic
are refused by name, and `ExtractValue` now refuses any row-reading expression by name. CLAUDE.md's "LINQ" has the
rules. `member_to_member_comparisons` (56 tests, LINQ to Objects as the oracle) fails 53 of 56 on the previous build.

## A closed ordering key after a join is dropped (fisher#596)

The join half of fisher#591. `OrderBy(x => Statics.Quantity).ThenBy(x => x.Item)` after a `Join` or a
`GroupJoin(...).SelectMany(...)` was refused ("Fisher cannot order a join by ..."), never answered wrongly,
because `JoinedMember` accepts only a document member. `AddJoinOrdering` now drops a key that reads nothing from
the row, as `AddOrdering` does, so later keys decide and `Last` over only such keys is refused as having no
`OrderBy`. A dropped `OrderBy` still starts a new group (`DropConstantKey`), which the merge of #593 and #594
needs on both paths: without it `OrderBy(a).OrderBy(constant).ThenBy(b)` renders `a, b`.
`join_ordering_closed_values` (14 facts, LINQ to Objects as the oracle): 12 fail on the previous build, and the
two re-sort facts fail with the group reset removed. The header counts are from a real run of this branch,
which carries #594: they also take in #593's 13 tests and #594's 16, neither of which bumped them.

## Event-table queries apply operators after Take/Skip to the page (fisher#599)

`QueryRawEvents()`, `QueryStreamStates()` and `QueryEventData<T>()` folded a `Where` or an `OrderBy` written after
`Take`/`Skip` into the one statement, so it ran before the `LIMIT`. `EventTableQueryProvider` now composes
consecutive paging into one `LIMIT`/`OFFSET` (`Take(n).Skip(k)` is `LIMIT max(n−k, 0) OFFSET k`, where it used to
be refused, and a negative count is zero), and wraps the paged statement as a subquery for anything else, as many
levels deep as the chain goes. Nothing is refused. The page's ordering breaks a re-sort's ties, and the scope
(tenant, event type, archived filter) stays inside the page. `FirstOrDefault` no longer lifts a smaller limit.
`event_queries_after_paging` (36 facts, LINQ to Objects as the oracle) fails 30 of them on the previous build; the
6 that pass pin the consecutive `Take`/`Skip` composition that already worked.

## Operators after `Take`/`Skip` apply to the page (fisher#589)

`Take`/`Skip` used to overwrite the statement's paging, and every later operator was folded into the same
statement, so it ran before the LIMIT: `OrderBy(n).Take(3).Where(n > 1)` filtered the table and then took
three. Consecutive paging now composes (`Take(a).Take(b)` is the smaller, `Skip`s add up, `Take(n).Skip(k)`
is LIMIT `max(n−k, 0)` OFFSET k). A `Where`, the `OrderBy` family, `Distinct` after a `Select`, a terminal's
predicate and further paging after it become a subquery over the page; anything else after paging, and
anything after a join's or a grouped page's paging, is refused by name. Terminals cap the limit rather than
replacing it, so `Take(0).FirstOrDefault()` is null and `Take(1).Single()` no longer refuses.
⚠️ **`ToPagedListAsync` over an already-paged query changed**: its paging composes and the total counts the
caller's page, where both used to discard it. `ToCursorPageAsync` refuses a paged query.
`operators_after_paging` fails 18 of 19 against the previous build.

## `Distinct()` and identity ordering after a computed `Select` (fisher#590)

Both act on the select list, which held the members a projection read rather than the value it computed, so
`Select(x => x.Number % 3).Distinct()` deduplicated `Number` and `Select(x => -x.Number).OrderBy(n => n)` ordered
by it. `SelectProjection` and `GroupProjection` now report `IsFaithful`, and the parser's
`RequireFaithfulProjection` either moves the arithmetic into SQL (`ComputedColumns`: integer `%` and `/` by a
constant other than 0 and -1, and unary minus guarded at the type minimum, over integer members, a group's key or
its aggregates) or refuses by name. `*`, `+`, floating point, enums and string calls are refused. A projection no
operator acts on still computes in .NET. `computed_projection_ordering_and_distinct` uses LINQ to Objects as the
oracle; 17 of its 22 facts fail on the previous build.

## The open gate no longer starves the thread pool (fisher#587)

#582's gate (fisher#576) was a `SemaphoreSlim`. A contended async open handed its wait to the thread pool while
synchronous opens held pool threads, and a first burst of synchronous Hi-Lo stores stalled for 29 s. The gate
is now a `Lock` held around a wholly synchronous open in both the sync and async paths (0.56 s for the same
burst). `serialized_connection_opens.a_contended_async_open_completes_before_it_returns` fails against the old
gate. `synchronous_hilo_burst` reproduces the stall when run alone. Found by checking marten#5969 against Fisher.

## A second `OrderBy` re-sorts (fisher#588)

`OrderBy(a).OrderBy(b)` rendered `order by a, b`; LINQ's `OrderBy` is a stable re-sort, so it means `b, a`.
`LinqQueryParser` now puts an `OrderBy`/`OrderByDescending` (and `OrderByRelevance*`) in front of every key so
far, and a `ThenBy` straight after the keys of the `OrderBy` it refines, since `OrderBy(a).OrderBy(b).ThenBy(c)`
is `b, c, a` rather than `b, a, c`. `OrderByMembers` moves with `OrderBys`, so keyset paging still checks the
right terminal key. The join path (`GroupJoinData.OrderBys`) and the event-table providers (`QueryRawEvents`,
`QueryStreamStates`, which used to drop the earlier keys altogether) follow the same rule.
`repeated_order_by` (12 facts, LINQ to Objects as the oracle) and one `raw_event_queries` fact all fail on the
previous build.

## The shared contract's hook members (fisher#581)

`FisherSession` implements the three JasperFx 3.3.0 `JasperFx.Events.Documents` members it left to throwing
defaults: `StoreObjects`, `AddTransactionParticipant(IDbTransactionParticipant)` and `AddSaveListener`. The last is
what Wolverine's `Enroll` needs to flush its outbox on a session the application opened. All three are explicit
implementations over a per-session JasperFx `DocumentSessionHooks`, on both commit paths for participants.
`shared_session_hooks` (19 tests, all holding the session as the contract) fails 19 of 19 on the previous build. fisher#812 retired two of them that `DocumentWriteContractCompliance` covers.

Decisions: a shared participant is released when its commit lands and is refused on an enlisted session; a save
listener is refused on a projection batch's session and fires only its before hook on an enlisted one; both land on
the parent from a tenant scope. Behaviour change worth release notes: `SaveChangesAsync` now runs the message
outbox's `BeforeCommitAsync` after every transaction participant, as the projection batch already did, where it
used to run first. CLAUDE.md's "The store-agnostic document contract" has the detail. No shared compliance suite
covers these members yet.

## The daemon's allow list binds as one parameter (fisher#583)

`SqliteEventPagingDialect` binds an event-type allow list longer than 1,000 names as one JSON array,
`type in (select value from json_each(@types))`, which is what weasel#846 requires of a dialect. Shorter lists
keep one parameter per alias, so nothing a real shard runs changes. Past SQLite's 32,766 variables the old form
failed the shard with `too many SQL variables`. No real registry gets near that, so this is conformance rather
than a reported failure. `event_type_allow_list_binding` covers the page and the skip-ahead probe over a
33,000-name list, upcast source names on the `json_each` form (fisher#191), and the query plan.

## Weasel 10.0.0-alpha.7

Weasel 10.0.0-alpha.6 → 10.0.0-alpha.7, no Fisher change. Everything in it is Weasel.SqlServer (weasel#868,
weasel#872), and no dependency floor moved.

## Weasel 10.0.0-alpha.6

Weasel 10.0.0-alpha.4 → 10.0.0-alpha.6, spanning alpha.5. Two changes reach Fisher's code. The `fi_decimal`
collation is registered with `SqliteFunctionRegistry.AddCollation` (weasel#861), and `DecimalCollation`, the
`SqliteFunction` subclass that stood in for it, is gone. weasel#863 stops `JsonColumnStreaming` asking a
`SqliteDataReader` for `GetStream`, which closes the document half of fisher#613: a document whose `data` is a
computed column beside another computed column used to kill the process with exit 139 inside Weasel's selector.
`a_computed_document_beside_another_computed_column_is_read` pins it (exit 139 on alpha.4). AdvancedSql's JSON
reader keeps reading with `GetString`, since a custom `ISerializer`'s `DbDataReader` overload is not Weasel's.

Weasel.Sqlite now depends on Microsoft.Data.Sqlite 10.0.15 (weasel#857), which fixes the pool lending one native
handle to two connections (fisher#576), so Fisher's pin moves with it. The open gate stays; it also keeps a burst of
synchronous opens off the thread pool (fisher#587). weasel#849 (Hi-Lo floors), weasel#851 (upcast source aliases
on a `dotnet_type` dialect) and weasel#850 (synchronous control-table provisioning) need nothing from Fisher.

## Weasel 10.0.0-alpha.4 (fisher#575)

Weasel 10.0.0-alpha.3 → 10.0.0-alpha.4, no compile break and no Fisher code change. weasel#845 is the one that
reaches Fisher. `FisherEventLoader` pushes a shard's event types into SQL through `EventTypeAllowList.For`, which
turned an interface or abstract type (`IncludeType<IFoo>()`, or a projection's `Apply(IFoo e)`) into that type's
own alias. No stored row carries it, so the page came back empty, the ceiling claimed the high-water mark, and the
shard reported itself caught up with nothing applied and nothing logged. The allow list now admits every type in
that case, as Marten's loader always has, and the projection or subscription dispatches after hydration.
`interface_event_type_filtering` pins it at both levels: the loader filtered on an interface and on an abstract
record, and through the async daemon an `Apply(IQuestMilestone)` snapshot and an `IncludeType<IQuestMilestone>()`
subscription. All four fail on alpha.3; the daemon still reported the shards non-stale.

weasel#846 (bind the allow list as one parameter) is done in fisher#583, above. weasel#840 (Hi-Lo blocks only move up) is inside `HiloSequenceBase` and needs nothing from Fisher;
weasel#838/#839 are tenancy and PostgreSQL additions Fisher does not use.

## `EventGraph` uses `EventRegistry`'s registries (fisher#574)

JasperFx 3.3.0 lifted masking rules, DCB tag types, binary serializers and type/alias resolution onto
`EventRegistry` as non-virtual members, and `EventGraph`'s same-named copies hid them (29 CS0108 warnings). Anything
configuring the graph through `EventRegistry` was silently dropped: 11 of the 12 facts in
`event_registry_base_typed_configuration` failed on the previous build. Fisher's copies are deleted and the base's
are used through its hooks (`AliasFor`, `RegisterDotNetTypeNames`, `DefaultTagTableSuffixFor`,
`OnBinarySerializersChanged`). `FisherDatabase` overrides `FindFeature` so Weasel's own `EnsureStorageExistsAsync`
works, and its `IEventDatabase` member is `new`. The interface redeclarations are `new` after an interface-map
check. `src/Fisher` builds with zero CS0108.

Visible changes: a `Func` masking rule reaches a hierarchy; a failed tag inference throws JasperFx's
`InvalidOperationException`; re-registering a tag type with a different inner type is refused. CLAUDE.md's
"`EventGraph` is JasperFx's `EventRegistry`" has the detail.

## One native connection, two sessions (fisher#576)

The intermittent "This SqliteTransaction has completed" from the gapless-invoice DCB compliance fact was a race in
Microsoft.Data.Sqlite's pool. `SqliteConnectionInternal.Activate` marks a connection active before it records its
owner, outside the pool lock, so a concurrent `Open` that runs the pool's leaked-connection scan can reclaim a
connection being opened and give its native handle to someone else. Two sessions on one handle then roll back each
other's transactions, fail `Dispose` with "unable to delete/modify user-function due to active statements", or
crash the process in SQLitePCLRaw's rollback hook. All three showed up under a 12-way loop: 3 failures in 400 runs.

`SerializedOpenDataSource` (a `SqliteDataSource` subclass) serializes every Fisher open of one connection string,
including a connection it hands out unopened, and `ReleasePooledConnections` clears the pool under the same lock.
The loop went from 5 failures in 1900 runs to none in 3000. Opens cost more under saturation (about 130k/s instead
of 210k/s at 16 threads, Debug), which no session commit comes near.
`serialized_connection_opens` has the premise, planted by reflection, and three regression tests that fail in
milliseconds without the lock. Weasel's migration connections still open outside it. The workaround belongs in
Weasel.Sqlite's data source, and the race upstream in Microsoft.Data.Sqlite; neither is filed yet.

## The closed-shape document family is Weasel's (fisher#465)

The last item of fisher#465. Fisher's own `IDocumentStorage<T,TId>` family (`FisherDocumentStorage` and its nine
leaves, ~1,000 lines) is gone, and the storages are Weasel.Storage's closed-shape family, on Weasel
**10.0.0-alpha.2** for weasel#811's public tracking-mode bases. CLAUDE.md's "Document storage layout" has the
arrangement; in short:

- `FisherStorageRules<TDoc,TId>` (an `IClosedShapeStorageRules`) holds every SQLite decision: read SQL per tracking
  mode, delete/undelete/restore SQL, the tenant and soft-delete filters, identity assignment and `MappedVersionFor`.
- The four storages derive Weasel's public tracking-mode bases, and `SubClassFisherStorage` derives
  `ClosedShapeSubClassDocumentStorage`, only to carry `IFisherDocumentStorage`, so no call site changed.
  `ClosedShapeDocumentProviderFactory.Build` is not called: its leaves are sealed and internal, and cannot carry
  a store's interface.
- `DocumentProviderRegistry` is a `ProviderGraphBase`.
- The write SQL, the positional `?` contract and `SqliteGuidIdentification`'s lowercasing did not move.

Small behaviour changes, all now Weasel's: the identity map's second-instance refusal has Weasel's shorter
message and fires `DocumentAddedForStorage` before refusing; truncating a type whose table does not exist yet is
a no-op. An empty load-many still costs no statement, guarded in the session now
(`loading_many_through_the_contract.an_empty_load_many_runs_no_statement` is new).

## Weasel 10.0.0-alpha.2 (fisher#551)

Weasel 10.0.0-alpha.1 → 10.0.0-alpha.2, no compile break. weasel#809 makes the master-table base evict a cached
tenant the control table no longer offers, through a new `EvictStaleTenantAsync` hook. That emptied the comparison
`MasterTableTenantSource.AllAsync` used to find tenants removed by another process, so they stopped being revoked
and #487 came back: `tenant_registry_across_processes.a_tenant_forgotten_elsewhere_is_unknown_after_a_refresh` failed
on the bump alone. Fisher now overrides the hook to revoke, drops its own read of the enabled ids, and remembers
removed tenants across refreshes. `a_seeded_tenant_forgotten_elsewhere_stays_unknown_across_refreshes` is new and
pins that last part.

## Runtime-async on by default for net11.0 (fisher#550, fisher#727)

`Directory.Build.props` adds `<Features>runtime-async=on</Features>` for `net11.0` unless a build passes
`-p:FisherRuntimeAsync=false`; when on, it also defines `FISHER_RUNTIME_ASYNC`. `net10.0` cannot load it. It was on by
default from 2.0.0-alpha.2 through 2.0.0-rc.5 (fisher#550), and off from 2.0.0-rc.6 through 2.0.0 because crossgen2
(ReadyToRun) crashed on some runtime-async code (dotnet/runtime#137734, jasperfx#1338), matching JasperFx and Marten.
2.1 turns it back on ([#727](https://github.com/JasperFx/fisher/issues/727)) on Fisher's own ReadyToRun result rather
than waiting for a servicing release: the `ready-to-run` job in `fisher.yml` publishes `smoke/ready-to-run-consumer`
with `PublishReadyToRun=true`, so crossgen2 compiles Fisher, Fisher.AspNetCore and Fisher.EntityFrameworkCore, then
runs it with `expect-ready-to-run`, which asserts each is a ReadyToRun image with runtime-async methods and drives
documents, LINQ, an inline snapshot and stream reads against a SQLite file. A crossgen2 that rejects one of them fails
that job rather than a consumer's publish. Fisher builds no code at runtime through `GenerationRules`, so that switch is
all of it. `runtime_async_defaults` pins it from the assembly's metadata, since async code behaves the same either
way: on `net10.0`, or with the switch off, Fisher has no runtime-async methods, and by default on `net11.0` it has
runtime-async methods and no compiler-built state machines except async iterators'.

## The side-effect gate on a Fisher file (fisher#469)

JasperFx 3.0 turned `GateSideEffectsBehindPriorVersion` on for every store (jasperfx#1075), and the migration guide
said what that did to a Fisher file only once it was measured. `side_effect_gate_behind_prior_version` is the
measurement: version 1 of a projection publishes for two quests, version 2 over the same file replays all three and
publishes only the third, and with the gate off it publishes all three. No schema is involved, since the prior mark is
the previous version's `fi_event_progression` row. JasperFx's own gate tests use a substituted database, so this is
the only place Fisher's shard names are shown to parse back into what the gate looks for. The guide entry is no
longer pending, and neither is anything else in it.

## The Community Toolkit's SQLite connection string, measured (fisher#468)

`docs/configuration/aspire.md` said a CommunityToolkit.Aspire.Hosting.Sqlite connection string works with
`AddFisher(connectionString)`, "not verified". Measured against 13.6.1 (Aspire.Hosting 13.6.4): it is
`Data Source={path};Cache=Shared;Mode=ReadWriteCreate`. `community_toolkit_connection_string` pins Fisher against
that string: the file is in WAL once the store has written, and 8 writers × 25 appends commit with the async daemon
reading. `Cache=Shared` was the part worth checking, since SQLite discourages shared cache beside WAL. The README now
lists `Fisher.Aspire.Hosting`. A smoke consumer reference was not added. `Aspire.Hosting` moves 13.6.4 → 13.6.5 for
CVE-2026-120006 (GHSA-f7vh-h5g3-7jrh, high, elevation of privilege), which `Fisher.Aspire.Hosting` depended on.

## The JasperFx 3.3.0 bump (fisher#553, fisher#554)

JasperFx 3.0.1 → 3.3.0, spanning 3.1.0 and 3.2.0. There was no compile break. The bump added two compliance changes:
- `DcbAppendConditionCompliance` (jasperfx#1183) is new and enrolled by fisher#553: 23 pass, and 1 skips because
  `SupportsHoldingAnAppendOpen` is false.
- `StreamArchivingCompliance` grew from 27 to 35 when `UnArchiveStream` moved onto the shared
  `IEventStoreOperations` (jasperfx#1186). Fisher's existing methods implement it, and the fixture hook is gone
  (fisher#554).

fisher#555 is the rest of 3.3.0. `non_public_aggregate_constructors` pins jasperfx#1188: an aggregate with only a
private parameterless constructor now has that constructor and its field initializers run, on live aggregation and
`FetchForWriting`. The pooled-buffer members of `IEventBinarySerializer` (jasperfx#1187/#1190) are measured and not
used: Microsoft.Data.Sqlite has no allocation-free read of a BLOB, and the write parameter needs a `byte[]` anyway.
CLAUDE.md's binary-event section has the numbers.

fisher#530 is finished: Fisher's `StreamLockedException` subclass is deleted and `FisherSession` throws
`JasperFx.Events.StreamLockedException` through its `StreamIds` constructor (jasperfx#1172). The subclass had to use
the base's message constructor, which records only the first id, so a caller catching the JasperFx type used to see
one stream. It now sees all of them.

## The JasperFx 3.0.0 bump — Fisher 2.0 on net10.0;net11.0 (fisher#460, fisher#530, fisher#465)

The major: `net9.0` dropped, JasperFx **3.0.0**, Weasel **10.0.0-alpha.1**, SQLitePCLRaw bundle 3.0.5. The pin moved to
3.0.1 for jasperfx#1173, which lets `MessagePublishing` run in a Native AOT image (fisher#542).
`JasperFx.Events.ComplianceTests` 3.0.1 ships 65 suites and Fisher enrolls all 65: `ProjectionStepThroughCompliance`
(4 tests) is new and enrolled; `SingleTenantedEventSlicingCompliance`, the one suite 2.x shipped that Fisher could
not enroll, no longer ships. Three enrolled suites grew on the bump: `StreamArchivingCompliance` 20 → 27,
`FetchForWritingCompliance` 18 → 21, `EventDataMaskingCompliance` 11 → 13. Fisher's exception types are
JasperFx.Events' own (fisher#530); `StreamLockedException` followed on 3.3.0, once jasperfx#1172 added `StreamIds`.

## The JasperFx 2.102.0 bump — pending event ages (jasperfx#1150)

**No compile break: `IEventDatabase.FetchFirstEventTimestampsAfterAsync` ships with a throwing default and the
new fixture gate defaults off.** Fisher implements it and turns `SupportsPendingEventAges` on, so
`PendingEventAgeCompliance` is enrolled, 12 of 12 green and none skipped: its archived facts run because
Fisher archives, and its conjoined fact runs because Fisher has conjoined event tenancy. It is what lets a
monitoring console report a shard's lag in time rather than in events: for each `(tenant, sequence)` it asks
for, the timestamp of the first live event after that sequence, or null when the shard is caught up.

- **One statement for the whole list.** The positions are bound as one JSON array of `[sequence, tenant]`
  pairs that `json_each` unpacks, the way a load-many binds its ids, and each gets a correlated
  `seq_id > ? and is_archived = 0 order by seq_id limit 1`. One connection, one command, and no parameter
  limit to chunk around: `pending_event_ages.a_long_list_is_answered_in_one_call` asks about 40,000.
- **Each lookup is a seek, never a count or a scan.** The two predicates are exactly the two columns of
  `ix_fi_events_archived_seq` `(is_archived, seq_id)`, the index `FisherEventLoader` pages through, so no new
  index. `pending_event_ages.each_lookup_is_an_index_seek` pins the `EXPLAIN QUERY PLAN`, with and without
  conjoined tenancy. Archived events are left out because the daemon never loads them.
- **The tenant is a predicate only under conjoined tenancy**, as in every other event read. Under single
  tenancy it is ignored (`a_tenant_is_ignored_under_single_tenancy`), and under a database per tenant the
  file already is the tenant. A null tenant means every tenant. `tenant_id` is not in the index, so one
  tenant's lookup walks the index past other tenants' events, in `seq_id` order, until it reaches its own.
- **The timestamp goes through `SqliteTimestamp`**, as the row readers parse it, so it equals the
  `IEvent.Timestamp` a stream read gives for the same event.
- **A file with no event table answers every position as caught up**, like the other diagnostic reads
  (fisher#332). `diagnostic_reads_without_schema.pending_event_ages_answer_caught_up` pins it.

## The JasperFx 2.95.0 bump — the CritterWatch 1.1 checklist (fisher#475), and fisher#372

**No compile break: every new member is default-implemented and the three new fixture gates default off.**
All five store-side asks are implemented, and all three gates are on:

- **jasperfx#1077**: `QueryDocumentsAsync` calls the shared `AssertMetadataFiltersAreCaptured` with the root
  mapping's flags before anything else, and the silent `column.Enabled` skip is gone.
  `RefusesUncapturedMetadataFilters` on.
- **jasperfx#1081**: `IndexesReported` / `DuplicatedFieldsReported` are set only once the table model built
  and both lists were read off it; the `catch { return; }` path leaves them false. Per-type `Metadata` reports
  real columns only (Version only with a version column, TenantId only when conjoined).
- **jasperfx#1078**: `ExplainDocumentQueryAsync` runs `EXPLAIN QUERY PLAN` over the same page statement the
  query builds (one shared SQL builder), no row counts, `ScansTable` only for a `SCAN` of the document table.
  A type with no table yet is a plan of nothing, and the table is not created. `SupportsDocumentQueryExplain` on.
- **jasperfx#1079**: `QueryStreamStatesForAllTenants()` over `fi_streams` with no tenant term on a one-file store;
  a file-per-tenant store refuses rather than merge-sort in .NET. `StreamState.TenantId` is the row's column
  under conjoined tenancy and the file's tenant under database-per-tenant. `SupportsAllTenantStreamStates` on
  (the two default-tenant-disabled facts skip: Fisher cannot disable its default tenant).
- **jasperfx#1082**: `AggregateDocumentJsonAsync` live-aggregates in the tenant's own session and renders with
  `StoreOptions.Serializer`; `DocumentTypeRef.SingleStreamProjection` names top-level single-stream projections.
- **jasperfx#1080 parity**: rebuild teardown clears composite members through `ConstituentShardNames`, and
  `AllAsyncProjectionShardNames(includeCompositeMembers: true)` lists them. The plain `AllAsyncProjectionShardNames()`
  lists startable shards only (1.24.1; 1.24.0 listed members there, as JasperFx 2.95.0 did in
  `RegisteredShardNames()`, and an agent per member was refused as an unknown shard).
- **fisher#372**: a `Contains()` over more than 1,000 values binds one JSON array (`json_each`), and an enum
  array's `Contains()` translates on net10.0 (C# 14 binds it to the 3-argument `MemoryExtensions.Contains`).

`ConjoinedEventTenancyCompliance` went from 18 to 21 and `DocumentStoreDiagnosticsCompliance` from 86 to 94.

## The JasperFx 2.94.0 bump — three CritterWatch asks implemented, one suite enrolled

**No compile break: every new member is default-implemented and both new fixture gates default off.**
jasperfx#1070, #1071 and #1073 are implemented rather than left on their defaults:

- **`DocumentTypeRef.IsSoftDeleted`** (jasperfx#1070), from the mapping's own delete style, with a
  sub-class reporting its root's. `ReportsDocumentDeleteStyle` on; `document_diagnostics_contract` pins
  a soft-deleted hierarchy, which the shared suite's hard-deleted one cannot tell from `false`.
- **`PreviewDocumentJsonAsync`** (jasperfx#1071), a dry run of the diagnostics save. The save's
  deserialize and id check are now two shared helpers, `ReadWriteRequest` and `AssertIdentityAgrees`, so
  the two refuse the same requests. The answer is the store serializer's `ToJson`, which is what the
  closed-shape upsert binds into `data`. No lock, no read, no write, `ExpectedVersion` ignored.
  `SupportsDocumentWritePreview` on, so `DocumentStoreDiagnosticsCompliance` went from 80 to 86.
  `document_diagnostics_contract` adds the tenant's file, and preview-equals-save for a Guid version and
  a numeric revision.
- **`IReadOnlyEventStore.QueryEventData<T>()`** (jasperfx#1073), an `IQueryable<T>` over `fi_events`
  bodies of exactly `T`. `QueryStreamStates()`'s provider is split into `EventTableQueryProvider<TElement>`
  (operators, terminators, session lifetime) and a per-table subclass. `EventDataQueryProvider<T>` is the
  second subclass, using the mapping-less `MemberFactory` that `QueryEventDataAsync` (fisher#41) already
  used, with the `type` alias as the "exactly `T`" term. It follows `QueryStreamStates()`'s tenant rule.
  `EventDataQueryCompliance` enrolled, 9/9. `event_data_queries` (6) pins the refusals, the default order
  and archived streams, and `tenant_scoped_read_only_event_store` (2 more) pins the tier's tenant.

## The JasperFx 2.93.0 bump — five new members implemented, three suites enrolled

**No compile break: every new member is default-implemented and every new suite or fact is gated off.**
fisher#470 and fisher#471 implement them rather than leaving the defaults in place:

- **`IEventStore.PreviewHighWaterAdvanceAsync` / `AdvanceHighWaterMarkToLatestAsync`** (jasperfx#1031,
  fisher#470). A compare-and-set under `BEGIN IMMEDIATE` that never moves a mark backwards, which changed
  `Advanced.AdvanceHighWaterMarkToLatestAsync` too: it shares the path and no longer lowers a mark above
  `max(seq_id)`. `HighWaterAdvanceCompliance` is the shared suite; `high_water_advance_contract` keeps the 5 tests it does not cover (fisher#812).
- **Projection start floors** (jasperfx#809) in a new `fi_projection_floors` table that survives rebuild
  teardown, `ResetAllDataAsync` and a tenant wipe. `ProjectionFloorCompliance` enrolled, 9/9;
  `projection_start_floors` (5) covers the daemon actually using one.
- **`UndeleteDocumentAsync`** (jasperfx#1059) and **`OrderByMetadata`** (jasperfx#1058) on the document
  diagnostics. `DocumentStoreDiagnosticsCompliance` went from 66 to 80 with both flags on;
  `document_diagnostics_undelete_and_ordering` (8) covers the two real version columns, conjoined tenancy,
  a hierarchy and a byte-exact body. A soft-deleted row's content-hash version now folds in `deleted_at`.
- **`SoftDeleteCompliance` (15) and `DocumentMetadataCompliance` (5)** (jasperfx#785). The tracking facts
  needed `ITracked` mapped onto the session metadata columns by convention, as Marten's `TrackedPolicy`
  does; one created-time fact skips, the suite's `ComplianceWidget` not tracking `created_at`.

**Release-note item, no code:** with `SkipApplyErrors` on, a permanent `SqliteException` from projection
code now pauses the shard (`ShardFailure.IsTransient = false`) instead of dead-lettering every following
event (jasperfx#1029).

## The JasperFx 2.88.0 bump — jasperfx#1015, a Rebuild-mode shard that resumes

`IProjectionDaemon.StartAgentInRebuildModeAsync` starts a shard in Rebuild mode: no side effects, it
keeps following the store past the high-water mark, and it resumes from its own row in
`fi_event_progression` rather than rewinding to 0. That is the blue/green warm-up role of
wolverine#4569. `ProjectionSideEffectCompliance` gains three facts for it, all green.
`rebuild_mode_start_resumes_after_a_failure` is the store-local case, ported from Marten: a Rebuild-mode
run that pauses on an apply error part of the way through (it commits 50 of 100 events in pages of 10)
can be stopped, fixed and started again, and finishes with every document folded exactly once. Against a
JasperFx build with the resume disabled, the 50 committed documents end at `Count == 2`.

## The JasperFx 2.84.0 bump — jasperfx#869, Dynamic LINQ criteria in the document diagnostics

`IDocumentStoreDiagnostics.QueryDocumentsAsync` applies `Where` / `OrderBy` / `Arguments`, and
`SupportsDocumentDiagnosticCriteria` is true: every criteria-filtering fact in
`DocumentStoreDiagnosticsCompliance` runs, and the criteria-*refusal* fact skips in their place. The text
goes through `Query<T>()`; the read takes the provider's statement and selects the stored row from it — see
the remarks on `DocumentStore.DocumentDiagnostics.cs`. `CriteriaShapeRules` refuses the shapes the provider
answers wrongly without saying so (date/time parts, `Nullable<T>.Value`, null-blind `<>` / `not`), each
measured against a LINQ-to-objects oracle by `document_diagnostics_criteria`. The date-part one is a real
provider gap: typed `x.PlacedAt.Year == 2026` renders `json_extract(data, '$.placedAt.year')` and matches
nothing. fisher#304's decimal comparison is fixed — all eight decimal shapes match the oracle.

**The same bump carries jasperfx#953, adopted as fisher#434.** A stopping subscription's drain is
bounded by `DaemonSettings.StopAndDrainTimeout` (5 s), cancelling the range in flight at the timeout.
Checked against Fisher's runner with `subscription_drain_cancellation`: a cancellation before the commit
rolls back writes and progression together, leaves the file intact and frees the write lock at once — that
was already true. A cancellation **after** the commit was not handled: the post-commit listener got the
cancelled token and a listener honouring it lost its work for good, since the progression had committed.
Post-commit work (listener, participants, outbox flush) now runs on a token the drain does not cancel.

## The Weasel 9.46.0 bump — nothing for Fisher to act on

**Green on the bump, spanning 9.43.0 through 9.45.1; nothing in Fisher changed.** What reaches
Weasel.Sqlite, Weasel.Storage and Weasel.Core: weasel#706 (a migration file creates only the schemas it
changes, and its `.drop.sql` never drops a schema; SQLite has none to drop), weasel#707's
`TableBase.PrimaryKeyName` being empty for a table that declares no primary key (every Fisher table
declares one), weasel#723 (a catalog re-read that only Firebird asks for), and weasel#724 (a trim
annotation restored on `MultiCommandDataReader.GetFieldType`). The rest is SQL Server, PostgreSQL and
Oracle. No count moved.

## The Weasel 9.42.0 bump — nothing for Fisher to act on

**Additive and green on the bump.** weasel#695 is SQL Server's advisory lock, weasel#696/#698 PostgreSQL
table storage parameters, and weasel#697 roots the `Identifications` factories for Native AOT, which
Fisher does not call (it declares strong-typed ids generically, fisher#386). No count moved.

## The Weasel 9.41.0 bump — a Type-based identity runtime

**Additive and green on the bump; nothing in Fisher changed.** weasel#689/#690 add a non-generic
`IIdentification` facade and `Identifications.For…` factories, so a store holding only `Type`s can build
an identity strategy in a native image, including a strong-typed id (`ReflectedValueTypeIdentification`).
Fisher declares strong-typed ids generically (fisher#386), so it does not need them yet. Whether they let
the reflective, convention-found wrapper path work natively is part of fisher#430.

## The Weasel 9.40.0 bump — a builder's parameter count

**From 9.36.0, spanning 9.37–9.39, and green on the bump.** The one change Fisher acts on is weasel#675:
`ICommandBuilder.ParameterCount`, default-implemented as `UnknownParameterCount` (-1) so that a builder
compiled against an older Weasel still loads (weasel#682). `LiteralRenderingCommandBuilder` renders
values as literals rather than binding them, so its honest answer is a definite 0. Inheriting the
default would have sent a caller sizing a value list down a conservative path for no reason
(fisher#389). Also in the span, and inert for Fisher: creation scripts in dependency order with guarded
foreign keys (weasel#677/#681), a `TableDelta` for a table that does not exist answering instead of
throwing (weasel#658), and the migration lock released when an apply fails (weasel#659).

## The JasperFx 2.80.2 bump — strong-typed aggregate ids in a native image

**One upstream change, jasperfx#950, and no suite or count moved from the bump itself.** It finishes
what jasperfx#942 started: `JasperFxSingleStreamProjectionBase`'s identity sources no longer
`CompileFast()` for a wrapper id, so `Projections.Snapshot<T, TId>()` and
`Projections.LiveStreamAggregation<T, TId>()` (fisher#412) run in a native image. The fix was written
from this repository and verified against `smoke/aot-consumer` before it shipped. It closes fisher#412.

## The JasperFx 2.80.1 bump — jasperfx#942's workaround goes, and five skipped facts run

**No compile break and no new suite; two document suites widened, by nine facts.** fisher#423.

- **jasperfx#942 — `ValueTypeInfo.CreateWrapper`/`UnWrapper` fall back to reflection in a native
  image.** Fisher's local copy of that fallback is deleted. `smoke/aot-consumer` shows it is the
  upstream one now doing the work: pinned back to 2.79.2 with the copy deleted, the native run fails at
  `ValueTypeInfo.CreateWrapper`.
- ⚠️ **A strong-typed *aggregate* id still cannot run natively** — jasperfx#950, filed from this bump.
  `JasperFxSingleStreamProjectionBase`'s identity sources `CompileFast()` unconditionally. Fisher keeps
  refusing it by name, now naming #950, and the smoke asserts the refusal. The one open item of #412.
- ⚠️ **jasperfx#943 — five `GuidOptimisticConcurrencyCompliance` facts over a mapped version member
  were SKIPPED on the bump, not red.** They gate on `SupportsMappedConcurrencyMember`, default false.
  Fisher has the route (fisher#245), so the fixture now replays `MappedVersionMembers` and opts in; all
  five pass, and dropping the replay fails four.
- **jasperfx#944 — four `DocumentSearchCompliance` hierarchy facts**, green on the bump alone: Fisher's
  search has gone through `Query<T>()`'s `doc_type` filter since fisher#285.
- jasperfx#948 (2.80.1) — `ResilientEventLoader` really wraps a load failure in `EventLoaderException`
  now. Nothing in Fisher matches on that type, and the dead-letter and skip suites are unchanged.

## The JasperFx 2.79.2 bump — the generated evolver survives Native AOT

**One upstream change, jasperfx#940, and no suite or count moved.** The source generator now keeps the
evolver constructors it emits under Native AOT, so ILC no longer trims a conventional aggregate's
generated dispatcher. Nothing in the managed suite can see that. It is the floor fisher#398's
event-store AOT work builds on, and `smoke/aot-consumer` is what will exercise it.

## The JasperFx 2.79.1 bump — sub-classes in the type picker, and a batched load-many

**No compile break and no new suite; four suites widened.** `DocumentLoadAndStoreCompliance`,
`FetchForWritingCompliance` and `StringStreamIdentityCompliance` gained the load-many and fetch-many
facts of jasperfx#930, and `DocumentStoreDiagnosticsCompliance` the two sub-class listing facts of
jasperfx#932. Exactly one fact was red on the bump.

- **jasperfx#932 — `DocumentTypesAsync` lists sub-classes.** Fisher listed mapped roots only, so
  `document_types_list_sub_classes_under_their_root` failed. Each registered sub-class now follows its
  root with `RootTypeName` set and the `doc_type` discriminator as its alias, which is Polecat's answer.
- **jasperfx#930 — `LoadManyAsync<T>(IEnumerable<Guid|string>)` on the document contract.** Green on the
  bump, and that was the warning: the default loads one id at a time, the suite pins the result rather
  than the round trips, and Fisher's own `params` overloads do not implement the `IEnumerable` members.
  Two explicit forwarders on `FisherSession` make it one `json_each` statement.
  `loading_many_through_the_contract` counts statements through the session logger; mutation-verified —
  with the forwarders compiled out the suite stays green and both local tests fail.
  `FetchManyForWriting` kept the default at the bump and is native since #374: two statements in total,
  one version read and one event read across every id, folded per stream.
- **Inert:** jasperfx#931 (diagnostics defaults so older stores load), jasperfx#933 (a test-only
  ratchet), and jasperfx#939 in 2.79.1 (a composite member no longer disposes the composite's shared
  batch inside `ProjectionExecution` — Fisher's `CompositeIProjectionSource` already declined to).

## The JasperFx 2.78.0 bump — every tenant's documents in one read

**One upstream change, jasperfx#928: `DocumentQueryOptions.AllTenants`.** Since 2.77.0 a blank
`TenantId` means the default tenant, which left a console no way to read every tenant's documents
(CritterWatch's Document Explorer "All tenants"). It is an init property rather than an abstract member,
so the bump compiled clean and an ignoring store would have narrowed silently — the suite's refusal
fact exists for that. `DocumentStoreDiagnosticsCompliance` went from 41 facts to 50, and Fisher honours
the flag (fisher#368), so the all-tenants facts run and the refusal fact is the one that skips.

**fisher#368 assumed no fan-out was needed, because it assumed Fisher had no database-per-tenant.** It
has. So the read counts matching rows per tenant in every database, orders those segments by tenant id,
and reads only the ones the page overlaps. `document_diagnostics_contract` pins the fan-out and the case
the suite cannot reach: tenants sharing one file interleaving in tenant order with a tenant alone in
another. Mutation-verified: reading only the default file fails both local tests, dropping the segment
sort fails the interleave test, and keeping the tenant predicate fails three suite facts.

## The JasperFx 2.77.0 bump — the document diagnostics contract, and two liveness facts

**The bump broke the build on purpose.** jasperfx#870/#927 grew `IDocumentStoreDiagnostics` with two
**abstract** members, `Subject` and `LoadDocumentAsync(type, id, tenantId)`, so Marten, Polecat and Fisher
land in one wave (fisher#364). Fisher is the first of the three to implement it. One new suite,
`DocumentStoreDiagnosticsCompliance` (41 facts): **36 pass, and the 5 criteria-filtering facts skip**
because `SupportsDocumentDiagnosticCriteria` stays false. The criteria-*refusal* fact runs in their place
and passes, so `Where`/`OrderBy` are refused with `DocumentCriteriaNotSupportedException` rather than
ignored. Applying them needs jasperfx#869's Dynamic LINQ translation, which has not shipped.

What the contract changed, and where Fisher stood:

- **Tenancy.** `options.TenantId ?? DefaultTenantId` turned `""` into a tenant named `""`, and
  database-per-tenant read the default file for every tenant. Both are fixed: the tenant goes through
  `DocumentQueryOptions.NormalizeTenantId`, and the read goes through `Tenancy.DatabaseFor`.
- **Soft deletes.** Soft-deleted rows were always filtered out. Now they are excluded unless
  `IncludeSoftDeleted` is set, and a load by id returns a soft-deleted row flagged with `IsDeleted`.
- **The version token.** It is opaque text. For an optimistic type it is `guid_version`, rendered
  lowercase because Weasel's binder stores it uppercase. For numeric revisions it is the revision. For a
  type with neither it is a SHA-256 of `last_modified` and `data`. `last_modified` alone is millisecond
  precision, so two writes within one millisecond would share a token.
- **The writer.** It opens its own `BEGIN IMMEDIATE`, reads the row and checks the expected version under
  that lock. Only then does it save through an **enlisted** session, which it seeds with the version it
  read. Without that seed, fisher#245's guard would refuse every console edit of an optimistic document:
  a session that has read nothing has no version to guard with. A numeric revision is written as auto
  (0), because Marten's strictly-greater rule would otherwise refuse every edit a console makes with the
  revision it read.

Mutation-verified: normalizing the tenant raw fails the `""`/`"  "` theories, and loading with the
soft-delete filter on fails the two flagged-row facts.

**#362 and #363 are the two other facts this bump adds, and both passed once wired.** The composite
builder's `Add(ProjectionBase, int)` is one cast to Fisher's `IProjectionSource` overload, and the async
phantom-deletion fact passes on SQLite. `AllProjectionProgress` now carries `last_updated`, and the
idle-daemon fact passes through fisher#60's liveness re-stamp with nothing added. Setting
`HighWaterLivenessInterval` to zero fails that fact with "did not move on an idle daemon", which is what
shows the re-stamp is what satisfies it.

## The JasperFx 2.75.x bump — conjoined document tenancy, and the hazard it uncovered

**The bump is the work.** jasperfx#898/#899 added the document half of a tenancy seam the shared library
had never had: one new suite (`DocumentConjoinedTenancyCompliance`, 10 facts) and seven more facts on
`ConjoinedEventTenancyCompliance`, which had eleven. Fisher's tenancy itself needed nothing — the
statement-level tenant pass fisher#51 built is what the facts want — but three things around it did.

**The route, and it is the one that would have read as a product bug.** `IDocumentSessionFactory`
gained `LightweightSession(string)` / `QuerySession(string)` **additively, with throwing defaults**, and
Fisher's own members take `string? tenantId = null` — which satisfies neither the parameterless member
(an optional parameter does not implement one) nor the string one (the nullability differs, and a hiding
declaration on a derived interface never implements the base's anyway). So `IDocumentStore` forwards all
four explicitly and marks its own two `new`. ⚠️ **Delete the forwarders and Fisher still compiles, is
still perfectly correct about tenancy, and every fact in the suite fails with `NotSupportedException`**
— on the one route the shared contract exists for, which is the route least likely to be exercised by a
Fisher-local test. Same near-miss `IDocumentReadOperations.Events` and
`IDocumentSessionOperations.PendingStreams` already carry.

**The event fixture had to conjoin its documents, and that is a gap rather than a fixture detail.** The
conjoined store now registers two snapshots, and a snapshot document keyed on the stream id alone holds
one row for a stream id two tenants both wrote — so the second tenant's projection **overwrites** the
first's, with no error appending and no error reading, and both tenants then read a document describing
the other one's stream. Marten refuses to build such a store ("Tenancy storage style mismatch",
marten#5343), so the fixture calls `Policies.AllDocumentsAreMultiTenanted()` exactly as Marten's does.
**Fisher now refuses too** (fisher#335, decided as a refusal rather than auto-marking the document):
`ProjectionTenancyGuard` fails the store's construction naming the type and the line that fixes it —
see CLAUDE.md. It found one existing test doing exactly this, `aggregate_write_cache`'s
shared-stream-id fact.

**`OpenReadOnlyEventStore(tenantId)` (jasperfx#888) was cheap and the cheapness is structural.** The
interface default throws for any non-null tenant, which leaves the whole read-only tier unreachable on a
store whose default tenant is refused. `FisherReadOnlyEventStore` already opens a session per read
precisely so it holds none (the divergence from Polecat, which leaks one per call), so the tenant goes on
the session and every read it serves is scoped by the same code that scopes an application's. Closes a
bullet of fisher#335.

⚠️ **Implementing it uncovered a real hazard one member over, and the two halves fail differently.** A
tenant scope has two mechanisms: under conjoined tenancy a `tenant_id` predicate, under
database-per-tenant the *file*. `QueryStreamStates` is the one member on the tier that takes a tenant of
its own, and it took **only** its own — so `OpenReadOnlyEventStore("north").QueryStreamStates()` answered
about `*DEFAULT*`, a reader whose two halves disagreed about whose streams they were reading. And the
provider behind it opened its session with no tenant at all, so under database-per-tenant it read the
*default file* rather than north's — not a wrong row set but a wrong database, and on a fresh store an
empty one, which reads as "this tenant has no streams". Both are closed, an explicit argument still
outranks the tier's, and `tenant_scoped_read_only_event_store` pins all five facts; **each half was
verified by reverting it, and they fail different tests**.

- **`DocumentStore.IsTenanted()` is one predicate for "does naming a tenant mean anything here"**,
  because the tier now has two refusals that must not drift. It is deliberately **broader** than the
  conjoined-only test `QueryStreamStates` used to carry: that refused a tenant on a database-per-tenant
  store, where a tenant is the most meaningful thing a caller can name. What stays refused is a store
  with no tenant dimension of either kind, where the read would answer from the unscoped tables and
  report every tenant's events as one tenant's.

### The one fact that was red, and what 2.75.1 fixed

**`DocumentConjoinedTenancyCompliance.optimistic_concurrency_is_scoped_to_the_tenant_for_a_shared_id`
shipped in 2.75.0 asserting a refusal no correct store can produce**, and Fisher found it by being the
store that ran the suite — first-contact validation of the document arm, the way wave 13 was for the
event suites. Nine of its ten facts passed.

⚠️ **Two shared facts contradicted each other, so no store could be green on both.** The tenancy fact
advanced tenant A's row by storing the very instance it loaded, then re-stored *that same instance* and
required a `ConcurrencyException`, on the premise that it still carried its pre-update version. It did
not: `GuidOptimisticConcurrencyCompliance.a_successful_write_moves_the_instances_own_version_on`
**requires** a committed write to write the landed version back onto the caller's instance, so the
re-store guarded on the current version and was admitted. A store could only have passed by dropping
the write-back — failing the suite this fact is a tenanted special case of.

**jasperfx#903, fixed in 2.75.1 (jasperfx#905), and the fix is the one the issue proposed**: the stale
instance is now read first on its own session and never written until the end, which is what "stale"
has to mean on a store with write-back. The suite is 10 of 10 here.

**`tenant_scoped_concurrency_guards` stays, and the reason changed rather than expiring.** It was
written to pin the behaviour the red fact was *about*, so a real regression could not hide behind an
already-failing fact. Now that the shared fact is correct there is overlap — but the local one still
says two things the suite does not: revisions are counted per `(tenant, id)` over a deliberately
advanced count, and Fisher's "strictly greater" explicit-revision rule (fisher#228) is what a caller
meets here, which is why the test reaches for `UpdateRevision` rather than `Store`. Cheap, and it
documents the interaction of two rules that arrived from different directions.

**Weasel 9.35.1 (from 9.32.0) is inherited whole** — a message-and-diagnostics wave with no Fisher
change and the whole suite green unedited. The two that reach Fisher are weasel#595 (a numeric-revision
`ConcurrencyException` always carries the `UpdateRevision` hint — met while writing
`tenant_scoped_concurrency_guards`, which is a better demonstration than a test) and weasel#596 (the
per-event append gets the exception-transform hook the stream insert had, so both halves of an append
now translate). `Directory.Packages.props` has the full accounting, including what is inert and why.

## The high-water opt-out, audited (#199)

**`FisherHighWaterDetector` opted out of Marten's whole high-water/gap-detection cluster** —
marten#4953, #4964, #5057, #5090, #5091, #5108, #5125, #5239, #5305 and #5327 wontfix, between them
`GapLivenessProbe`, a durable allocation fence reading `is_called`, and
`SkipStaleGapsDespiteLiveTransactionsAfter` — on the strength of a comment. #199 asked for the comment
to be tested rather than accepted.

**Verdict: the opt-out is sound. No machinery ported, because there is no reachable gap to port it
for.** What changed is how the reason is stated, and that is not cosmetic — the shorthand is what sent
one agent looking for a bug.

⚠️ **"Committed `seq_id`s are contiguous" is false as written.** Deleting events leaves permanent
holes. The property that actually holds, and the only one the daemon needs, is narrower:

> A sequence at or below the mark can never later become a committed row the daemon has not read.

Two facts give it. **Allocation happens only while the writer holds the file's one write lock**, so no
writer can commit past another's pending allocation — which is exactly the hazard a PostgreSQL
sequence or SQL Server IDENTITY creates by handing out numbers *outside* the transaction, and what
Marten's safe-zone polling, stale-gap skipping and `SafeStartMark` exist to establish. And
**`AUTOINCREMENT` never reissues a number**, so a hole can never be filled in afterwards.

**Contiguity is not unconditional and does not need to be.** A hole is a sequence that is *gone*, not
one that is *coming*. The loader pages a range rather than counting rows, so it steps over one; the
mark cannot follow a fallen ceiling down, because `HighWaterStatistics.HasChanged` is
`CurrentMark > LastMark`; and `DeleteAllEventDataAsync` — the one supported operation that empties the
table outright, and the one the compliance fixture runs before every test — clears
`fi_event_progression` in the same pass, so the two can never disagree. fisher#174's finding that
`max(seq_id)` can drop below recorded progress is real and is reproduced here as a test; it is a state
`Advanced.TryCorrectProgressInDatabaseAsync` exists to repair, not a gap.

⚠️ **One reachable state would genuinely break it, and it is closed one repository away.** SQLite
cannot alter most of a table, so any migration beyond `ALTER TABLE ADD COLUMN` rebuilds it — create,
copy, drop, rename — and **a bare rebuild resets `sqlite_sequence` to the highest *surviving* row**. On
an `fi_events` whose newest rows a tenant wipe or a compaction had removed, that reissues numbers
already handed out: precisely the reuse `AUTOINCREMENT` is on that column to forbid, and invisible,
because the reissued events sit below the mark. Weasel's `TableDelta` emits the carry-over that
prevents it. **Nothing in Fisher checked that it does**;
`a_table_rebuild_carries_the_autoincrement_counter_forward` now does, and asserts the rebuild really
happened so it cannot pass vacuously through a no-op migration.

Scenarios tested and cleared, all in `high_water_contiguity_audit`:

| Scenario | Result |
|---|---|
| `ROLLBACK` mid-batch | Already pinned by `high_water_detection`; the sequence is returned |
| Connection abandoned mid-transaction | Sequences returned |
| **Crash before commit** (database + `-wal` copied out from under a live uncommitted transaction, which is what a machine that lost power has on disk) | Recovery discards the allocation *and* the counter with it |
| Concurrent writers | Contiguous — allocation needs the write lock |
| Two stores over one file | Contiguous — the lock is on the file, not the pool |
| WAL checkpointing | No effect on allocation |
| `VACUUM` | **Preserves** the counter, including over deleted rows |
| Deleting from the middle | Permanent hole; the daemon reads across it |
| Deleting the newest events | `max(seq_id)` drops below the mark; the mark does not follow |
| Append after a delete | Never reuses a sequence |
| Full event wipe | Clears the progression rows with the events |
| **Table rebuild migration** | Counter carried forward by Weasel — the one that would have broken it |

## Weasel 9.31.0 — the internals Fisher stopped carrying (#198)

**Three of the five candidates landed, one was already done, and one is deferred with a reason.** The
bump is what surfaced the duplication rather than merely permitting the adoption: pinning 9.31.0
alone fails the build with `CS0104: 'StorageSerializerAdapter' is an ambiguous reference between
'Fisher.Serialization.StorageSerializerAdapter' and 'Weasel.Storage.StorageSerializerAdapter'`, at two
call sites, before a line of Fisher changed.

| Lift | Outcome |
|---|---|
| `ProjectionLagCalculator` / `ProjectionLag` (jasperfx#619) | **Adopted** in `WaitForNonStaleProjectionDataAsync` |
| `Weasel.Core.SqlGeneration.ISqlFragment` | **Already adopted** — no Fisher copy exists (commit b520cb3) |
| `SystemTextJsonSerializer` + `StorageSerializerAdapter` (weasel#555) | **Adopted** — one file deleted, one reduced to a subclass with an empty body |
| Generic `ITransactionParticipant<,>` (weasel#561) | **Adopted** — Fisher's is a one-line derived alias |
| Flat-table DSL (weasel#568) and `EventLoaderBase` (weasel#566) | **Deferred**, reasons below |

**The lag calculator went somewhere the issue did not predict, and that is worth recording.** #198
placed Fisher's hand-rolled lag correlation in the AspNetCore high-water health check. It is not
there: that check correlates the *high-water agent's own* liveness — a poll-cycle age, with a
mark-versus-`max(seq_id)` gap as the secondary — which is a different question from per-shard
projection lag, and putting the calculator into it would have been the wrong shape. Fisher's actual
third copy of the upstream semantic is `FisherDatabase.WaitForNonStaleProjectionDataAsync`, which is
fisher#102's rule written out longhand and which the upstream xmldoc names by its Marten spelling.

⚠️ **The adoption is behaviour-preserving except in one deliberate respect, and the exception is the
thing to know.** `ProjectionLagCalculator` measures every cell against the **persisted high-water
row**; the wait keeps measuring against **`max(seq_id)`**, so it reads `HasProgressionRow` and
`Sequence` and pointedly does not read `IsCaughtUp` or `Lag`. The mark is the right bar for a status
endpoint and the wrong one here: a session that has just committed and then asks for non-stale data is
asking about *its own* events, which are at `max(seq_id)` and may sit above a mark the agent has not
polled up to yet — so the shared bar would return early on exactly the question the call exists to
answer. `a_mark_that_trails_the_committed_events_does_not_make_the_store_current` is the
discriminating fact: it asserts every cell reports `IsCaughtUp` and still requires the wait to time
out, so switching the check to `IsCaughtUp` fails it by returning.

What the adoption *buys* beyond collapsing the copy: a progression row is only ever consulted at the
shard's current **version**, and a row whose name does not parse as a shard identity is dropped rather
than string-compared (marten#5161). And `IEventDatabase.FetchProjectionLagAsync` — a default interface
method Fisher inherits with no implementation — is now exercised, so the shared read is known to work
here rather than assumed to.

**Why the last two are deferred, since "defer" is a claim that needs one.**

- **The flat-table DSL.** The blocker #198 named is gone: weasel#574 shipped the fisher#183 decrement
  negation in 9.31.0, so the shared `DecrementMemberMap` and Fisher's now agree and adopting would no
  longer cost the fix. What is left is that almost nothing about Fisher's copy is a swap. Its column
  maps are `internal` and render through `SchemaUtils.QuoteName` directly rather than through a
  dialect's quote/existing-row context, so each is a rewrite; `FlatTable : Table` exists to fold the
  store's logical schema into the physical name, which is Fisher's only isolation boundary between two
  stores in one file and has no counterpart in `FlatTableStatementBuilder`; and
  `FlatTableFeatureSchema` puts the table in the store's migration rather than creating it lazily,
  which is a deliberate divergence from Polecat. Churn through a projection type the compliance suite
  covers, for no behaviour change, is a node of its own with the fisher#183 semantics pinned first.
- **`EventLoaderBase`.** The base is well shaped and Fisher would gain something real —
  `ReportLastObservedSequence` (jasperfx#667), which closes a page whose every row was skipped taking
  a ceiling from no surviving event. What it costs is a SQLite `IEventPagingDialect` including a
  skip-ahead probe Fisher has no caller for, a mapping of the loader's constructor-time allow-list work
  onto `EventTypeAllowList` — **including fisher#191's expansion of a transformation's *source* event
  type names, which is the half that fails silently if it is lost, and which no compliance suite
  reaches** — and a home for `DaemonTrace.Record`, for which the base offers no hook. Two regressions
  the shared suites structurally cannot catch (fisher#153, fisher#191) is the wrong thing to carry as a
  rider.

### Cleared by JasperFx 2.66.0 — the five that were red

**All five were upstream, and the 2.66.0 bump is what closed them.** Nothing in `src/Fisher` was
implicated in any of them, and nothing in `src/Fisher` changed to make them pass — the pin bump is
the whole diff. Two were `stream_archiving_compliance`
(`capturing_an_archived_event_archives_a_string_identified_stream` and
`capturing_an_archived_event_through_an_async_snapshot_archives_the_stream`) and three were
`upcasting_compliance` (`a_raw_json_transformation_upcasts_without_the_old_clr_type`,
`upcasting_applies_in_live_aggregation` and `upcasting_applies_in_async_daemon_projections`).
Kept here rather than deleted, because both diagnoses are worth having the next time an
archiving or upcasting fact goes red.

**The first two were jasperfx#778, a real product bug in `JasperFx.Events` that Fisher found by being
the store that ran the suite.** An `Archived` event the aggregate applies nothing for did not archive
its stream, on any store. `Archived` carries no state, so an aggregate has no reason to declare an
`Apply` for it — which left it out of the projection's `AllEventTypes`, so `AppliesTo` answered
false, the inline path screened the whole stream out *before reading anything*, and the async shard's
own filter never delivered the event into a slice at all. Marten's four local archiving tests all
append a handled event beside the marker, which is why it survived there. jasperfx#780 closed the
innermost of three gates — and on Fisher changed nothing, which is what sent jasperfx#784 after the
two outside it.

**The last three were jasperfx#787, a suite bug**, and the first two of them are one cause:
`UpcastingCompliance`'s raw-JSON fact reached the stored body with a case-sensitive
`GetProperty("CartId")`. Property casing is a store-serializer decision — Marten's default
`PropertyNamingPolicy` is null, Polecat's and Fisher's is camelCase — so the fact passed on Marten
and threw `KeyNotFoundException` on the other two. The live-aggregation and daemon facts append a
coupon event and go down with it; the daemon one surfaces sixty seconds later as a shard that
recorded no progress. Fixed upstream in jasperfx#788.

jasperfx#779, the other suite bug this wave's enrollment turned up, was already in 2.65.0.
**jasperfx#784 and jasperfx#788 are the two that shipped in 2.66.0**, and between them they are the
whole of what turned this section from a red list into a cleared one.

Note that 440 is not quite *every* event suite the shared library has, and three of the shortfall are
enrolled-and-gated rather than absent:

- `SingleTenantedEventSlicingCompliance` (jasperfx#724, 2.59.0) is **not enrolled**, because its
  mixed-tenancy precondition cannot be constructed on Fisher at all — see jasperfx#727 — and its own
  guard would make every fact skip itself.
- `UpcastingCompliance` (jasperfx#752, 2.64.0) is **not enrolled** because Fisher has no upcasting
  yet; enrolling it today would be a suite that skips itself wholesale.
- `DcbHasTagLinqCompliance`, `AggregateToLinqOperatorCompliance` and `AggregateToManyCompliance`
  (2.64.0) **are enrolled and gated off**. (Since fisher#716, JasperFx 3.21.0, `DcbHasTagLinqCompliance` is green:
  `HasTag` got a parser over the same `EventMemberFactory` predicate path. The two aggregate suites stay gated.) All three terminate a cross-stream `QueryAllRawEvents()`
  returning `IQueryable<IEvent>`, which Fisher does not have and would need a second LINQ provider to
  grow: Fisher's is built over *document* storage, which is why `EventOperations.QueryEventsAsync`
  takes a predicate rather than returning a queryable. Nothing behavioural is declined — DCB tag
  querying is green through `DcbTagQueryAndConsistencyCompliance` and `AssignTagWhereCompliance`, and
  cross-stream aggregation is `AggregateByTagsAsync`.

`CompositeProjectionCompliance` (jasperfx#725) *is* enrolled since fisher#154 closed the
`AddCompositeProjection` seam on the fixture.

## Closed since the comparison

`IDocumentStore` (#45) · raw SQL, `QueueSqlCommand` and `IAdvancedSql` (#34) · LINQ aggregates and
`Last` (#22) · `Select` projections, `Distinct`, `DistinctBy` (#23) · `GroupBy` and `HAVING` (#24) ·
**a cross-tenant read (#51)** · the marker operators (#26) · offset and keyset paging (#27) · batching,
query plans, `CheckExistsAsync`, `ToSql` (#37) · JSON-returning reads (#28) · `Advanced` parity (#42) ·
patching (#35) · bulk insert (#36) · composite projections (#19) · event body queries (#41) ·
sessions, `SessionOptions` and enlistment (#30) · **LINQ joins (#25)** · aggregates and `Last` over a
join (#54) · `IgnoreDuplicates` (#53) · patch `Insert` at an index (#52) · **document metadata and
`MetadataForAsync` (#29)** · **natural keys (#40)**.

## Migration preview — what fisher#172 already covered, and what it did not

Worth reading before assuming this node built more than it did, because **most of the parity was
already there and in two different places.**

Already present, from **fisher#172** (PR #176) and from `Advanced` parity (fisher#42):

- `db-apply` / `db-assert` / `db-patch` / `db-dump`, end to end, over registered `ISystemPart` and
  `IDatabaseSource` — and `src/Fisher.Tests/Configuration/command_line_integration.cs` *runs* the
  commands rather than asserting registrations, which is the distinction that made them real.
- `IDocumentStore.AssertDatabaseMatchesConfigurationAsync`, spanning every tenant database, and
  `AssertDatabaseMatchesConfigurationOnStartup()` on both configuration expressions.
- `Advanced.ToDatabaseScript()` and `WriteCreationScriptToFileAsync`.

Added by **fisher#210**, all on `AdvancedOperations`: `CreateMigrationAsync()` /
`CreateMigrationAsync(tenantId)` / `CreateAllMigrationsAsync()`, `WriteMigrationFileAsync`,
`WriteScriptsByTypeAsync`, `AllObjects()` and `AllSchemaNames()`.

**Every one of the six is Weasel's, reached through `FisherDatabase : SqliteDatabase : DatabaseBase`
— they were on the database object the whole time.** Same shape as fisher#120: nothing about the gap
was dialect-specific, so no decision existed to prompt anybody to look, and it survived. The only
member with an argument behind it is the tenant-aware pair, because a store that is
database-per-tenant has N deltas rather than one and collapsing them would answer about whichever
file came first. `AllSchemaNames()` is carried as a constant `["main"]` and deliberately not
reinterpreted — see CLAUDE.md's "Previewing a migration programmatically" for why the prefix is the
wrong answer to give it.

`src/Fisher.Tests/Schema/migration_preview.cs` (11 tests) **applies what it previews**: the patch
file is executed against the real database and `sqlite_master` read back, because a delta object
carrying the right `SchemaPatchDifference` whose DDL does not run would pass every shape assertion.

## Natural keys — and the end of the last partial member

**#40 closes the one place `IEventStoreOperations` was still described as partial.** `FetchForWriting<T,
TId>` and `FetchLatest<T, TId>` are the natural-key and strong-typed-id entry point in both siblings;
fisher#14 closed the second half and this closes the first, so the qualifier comes out of CLAUDE.md.

As with the daemon, **the definition and the discovery are JasperFx's** — `NaturalKeyDefinition`,
`[NaturalKey]`, `[NaturalKeySource]` and `JasperFxAggregationProjectionBase` all ship in 2.45.0 — and
Fisher supplies the storage seam. Four divergences from Polecat, each verified:

- **No `is_archived` column on the lookup table.** Polecat copies the flag from `pc_streams` and keeps
  it in sync from a projection watching for the `Archived` event. Fisher archives with a direct
  operation rather than an event, and the lookup joins `fi_streams` anyway — reading the flag off the
  join makes the streams table the only place that knows, and removes the sync step and the projection
  together. **The one divergence fisher#206 left standing**, and it is stronger for it: a replay
  rewriting a lookup row cannot resurrect an archived stream's key here, where on either sibling the
  flag on the row would have to be handled.
- ⚠️ **The rows were written from the session rather than from an inline projection, and that is
  reversed** (fisher#206). The old note argued that being a projection is what forces the siblings'
  second rebuild-time entry point, and Fisher needed none. True, and backwards: the writer drove off
  the unit of work's `StreamAction`s, so a key could never be backfilled onto a stream that already
  existed and a rebuild could never repopulate the table. `NaturalKeyProjection` is now an inline
  projection on the append path with a replay hook in `StartProjectionBatchAsync`; the refusal stays
  in the SQL and the replay stays last-writer-wins.
- **A second stream claiming an existing key is refused.** Polecat's `MERGE` repoints, so the newcomer
  silently takes the key and the original becomes unreachable by the identifier it was created with.
  The conflict clause is guarded and the statement returns the row it settled on; "no row" is the
  failure, which is exactly how the optimistic document upsert reads its version guard.
- **No foreign key to `fi_streams`, uniformly** — Polecat has one for single-tenant stores and drops it
  under conjoined tenancy, so its two tenancy styles differ there.

The Guid trap showed up for the third time and behaved identically: binding the uppercase form makes
every lookup return nothing. Documents, tag rows, and now this.

One thing worth knowing that no test would have told you: **the lookup rows have to be cleared by
`DeleteAllEventDataAsync`.** Left behind, the duplicate guard fires on data that no longer exists — and
since the compliance fixture cleans before every test, that presents as an unexplained failure two
tests later rather than where the cause is.

## Document metadata — the wiring that was already there

**#29 asked for five columns Polecat has and Fisher did not, and Weasel.Storage already had a binder
for every one of them.** `DocumentCreatedAtBinder`, `DocumentCorrelationIdBinder`,
`DocumentCausationIdBinder`, `DocumentLastModifiedByBinder`, `DocumentHeadersBinder` and
`DocumentTenantIdBinder` were all sitting unused. The issue's step 3 said to check upstream first and
that if the binders existed this would be wiring; they did, and it was.

**The one thing the issue predicted wrongly is worth reading before touching the descriptor.** It
expected `created_at` to need a deliberate exception to the "assign every column from `excluded.*`"
rule — "that is exactly the kind of thing a later cleanup would simplify away". It needs none. The
upsert's set clause is built from the *write list*, so a column no write binder contributes is not in
it: `created_at` is filled by its own parenthesized DEFAULT and its binder goes into `readBinders`
alone. Making it a write binder is what breaks the test, verified by doing it. The rule stands
unqualified, which is a better outcome than a documented carve-out.

`tenant_id` is read-only too, for a different reason — it is part of the primary key and the storage
operations bind it inline ahead of the binder loop, so a write binder would be a second writer.

Three decisions that are about not shipping dead knobs:

- **Only the opt-in columns have an `Enabled` flag.** Whether `guid_version`, `revision`, `is_deleted`
  and `deleted_at` exist is decided by `UseOptimisticConcurrency()`, `UseNumericRevisions()` and
  `SoftDeleted()`; `last_modified` is always there. Marten puts `Enabled` on all of them, which here
  would be a knob doing nothing four times over — so `OptionalMetadataColumnExpression` is a separate
  type and `MetadataColumn.Enable()` throws on the rest.
- **Mapping an optional column enables it**, for the same reason in the other direction: a mapping
  onto a column that would not exist is configuration that silently does nothing.
- **Turning one back off throws.** Creating a column is a migration and so is dropping one, and the
  second has data in it.

`MetadataForAsync` is the other half, and like bulk insert's duplicate probe it is **deliberately not
routed through the LINQ path** — that path applies the soft-delete filter, and "when was this deleted"
is one of the questions this method exists to answer. It is the second place in Fisher where going
around an implicit filter is correct; both are now written down, because the default is the opposite.

Its return type is `StoredDocumentMetadata`, not `DocumentMetadata` as on both siblings. Fisher already
has a `DocumentMetadata` one namespace away meaning the configuration rather than the values, and two
same-named types with opposite jobs is a collision only noticed by whoever imports the wrong one.

One gap this closed on the way past: **`IDocumentSession` did not declare `CorrelationId`,
`CausationId`, `CurrentUserName` or `Headers` at all.** They were public on `FisherSession` and on no
interface, so Fisher's own tests set them by casting to an internal type. Tolerable while only events
read them; wrong the moment a document does.

## Sessions and enlistment — the one the ordering called a hard stop

**#30 was the only open issue ROADMAP described as a hard stop rather than an inconvenience**, and the
reason is structural. SQLite permits one writer per file and an application using Fisher keeps its own
tables in that file, so an application that wanted its rows and Fisher's in one atomic unit had no way
to get it: `QueueSqlCommand` (#34) covers "my SQL inside Fisher's transaction", and there was nothing
for "Fisher's writes inside mine". `SessionOptions.ForTransaction(tx)` is that half.

`SessionOptions` has **three modes with one rule each** — no connection and no transaction is the
ordinary session; a connection alone means Fisher opens and commits its own transaction on it and never
disposes it; a transaction means Fisher neither commits nor rolls back. Marten's
`OwnsConnectionLifecycle` / `OwnsTransactionLifecycle` pair is deliberately not carried, because four
combinations of which two are traps is a worse surface than two rules that are always true.

**The finding worth carrying forward is the command/transaction one, because the probe that was meant
to establish it got the wrong answer.** A scratch program said a command with `Transaction` unset
executes happily on a connection with an open transaction — so the design treated setting it as
tidiness. It is not: Microsoft.Data.Sqlite throws *"Execute requires the command to have a transaction
object when the connection assigned to the command is in a pending local transaction"*. The probe was
wrong because it built its command with `connection.CreateCommand()`, **which inherits the connection's
transaction**, while every Fisher statement is a detached command out of Weasel's builder. Six tests
fail with that exact message if `ConfigureCommandAsync` stops setting it. The lesson generalises: a
provider probe has to construct its command the way the production path does.

Four other things about the enlisted path, each of which would have been silently wrong the other way:

- **No resilience pipeline.** A retried `SQLITE_BUSY` re-executes the whole batch, and the failed
  attempt's writes are still sitting in the caller's transaction rather than having rolled back with
  it — so the retry would write everything twice. Same property as fisher#4 and fisher#12; third
  time this shape has come up.
- **No post-commit step.** `AfterCommitAsync` and the append observer both claim "everyone can see
  this now", and Fisher is not told when the caller commits. `BeforeCommitAsync` still fires.
- **No on-demand table creation.** That path runs a migration on its own connection, which would block
  against the write lock the caller's transaction holds — a session deadlocking against itself,
  presenting after thirty seconds as `database is locked`. It throws by name instead, and the
  existence check runs on the caller's connection so a table created inside the same transaction
  counts.
- **A deferred caller transaction weakens the append guard and Fisher cannot warn about it.** Safety
  holds (SQLite still refuses the second writer, so no lost update); what changes is the loser gets
  `SQLITE_BUSY` rather than a clean concurrency failure. The provider reports `Serializable` for a
  deferred transaction and an immediate one alike, so there is nothing to detect — documentation is
  the only instrument.

`IsolationLevel` is carried for parity and refuses exactly one value. Verified against
Microsoft.Data.Sqlite 10.0.9: `Unspecified`, `ReadCommitted`, `RepeatableRead` and `Serializable` all
produce the same `BEGIN IMMEDIATE` and all report `Serializable` back, so Polecat code setting its
`ReadCommitted` default ports across unchanged. **`ReadUncommitted` is refused**, being the one value
that begins a deferred transaction — and nothing would signal the loss, since the transaction still
describes itself as `Serializable`.

**Two of the issue's five listed `SessionOptions` members were deliberately not built.** `Tracking`
belongs to [#31](https://github.com/JasperFx/fisher/issues/31) (no identity map, no dirty tracking) and
`Listeners` to [#32](https://github.com/JasperFx/fisher/issues/32); shipping either now would be a knob
that silently does nothing, which is the one thing this codebase refuses. `LightweightSession(SessionOptions)`
and `OpenSessionAsync` are absent for the same class of reason — Fisher opens one kind of session and
opens its connection lazily, so one is a second name for `OpenSession` and the other has nothing to
await.

The read-only question the issue refused to leave implied is decided: **`QuerySession()`'s narrowing is
a convention, not a guarantee**, said on `IQuerySession` itself and pinned by
`a_query_session_is_the_same_session_type_narrowed`, so making it real is a deliberate change rather
than a discovery.

**#51 is the one to read.** It was a genuine cross-tenant data leak — a conjoined `Query<T>()` with no
`Where` returned every tenant's rows, because the tenant filter was applied by wrapping each caller
predicate and a query with no predicates got none. It is the same mistake `ApplyHierarchyFilter`
already documents, which fisher#17 fixed for `doc_type` and nobody revisited for tenancy. All three
implicit filters are now one statement-level pass each. Nothing caught it because the conjoined
compliance suite covers the *event* store and Fisher's document tests were single-tenant.

Two follow-ups were filed rather than shipped half-done: `Insert`-at-an-array-index
([#52](https://github.com/JasperFx/fisher/issues/52), because `json_insert` is a silent no-op at an
occupied path) and `BulkInsertMode.IgnoreDuplicates`
([#53](https://github.com/JasperFx/fisher/issues/53), because `insert or ignore` is a fifth statement
in the descriptor rather than a flag). **Both are now closed.**

### #52 — and the two bugs the probe found in `Remove`

The insert itself went as the issue predicted: a `Remove`-style rebuild, with the ordering taken from
an explicit ordinal rather than from `json_each`'s row order, which is not a documented guarantee.
Doubling the ordinals is what lets the new element sit strictly between two neighbours — an existing
element keeps `2k` below the insertion point and takes `2k+2` at or above it, and the new one is
`2*index+1`. Past the end sorts above everything and therefore appends, which is why that case needs
no length to check and no round trip to learn one.

**Probing it found two defects in the `Remove` that shipped with fisher#35**, both silent and both
invisible to an array of one type:

- **A JSON `true` came back as `1`.** SQLite has no boolean, so `json_each` hands one over as the
  integer 1 and `json_quote` writes it back as a number. Any rebuild — so any `Remove` — flattened
  every boolean in the array.
- **Every removal dropped every `null` in the array.** A JSON null element reads back as SQL NULL, and
  `where value <> ?` is NULL rather than true for it, so the filter excluded it along with the element
  actually named. `Remove(member, null)` also removed nothing.

Both are fixed here, because they live in the expression `Insert` had to generalise anyway. The
element expression is keyed on `json_each.type` and the comparison is `is not`. Each half was verified
by reverting it.

One more thing worth knowing, because nothing in `Remove` could have taught it: **json1's JSON subtype
does not survive a subquery.** `Insert` projects its elements through one, so
`json_group_array(v)` writes every element as a quoted string and the aggregate has to re-parse with
`json_group_array(json(v))`.

### #53 — `IgnoreDuplicates`, and the one place going around the filters is right

Not with the fifth statement the issue expected, but by
filtering: each batch reads which of its ids are already stored and queues only the rest. The read is
the interesting part, because it is the one place where going *around* the implicit filters is
correct. `LoadManyAsync` and `Query<T>()` both answer "which of these can I read" and apply the
soft-delete and hierarchy terms to do it; the question here is "which of these would collide", and a
soft-deleted row still holds the primary key. Adding the soft-delete term makes the batch fail with
`UNIQUE constraint failed`, which was verified. The tenant term stays, because a conjoined table keys
on `(tenant_id, id)`.

Two more things in it, both verified by reverting them. **Ids compare as invariant strings**, because
the reader hands an INTEGER column back as `long` while an `int` identity's raw value is an `int` and
boxed those never compare equal — an int-keyed type would find nothing and fail on the very
constraint the mode exists to avoid. And **the probe is outside the write transaction on purpose**:
closing that window means holding `BEGIN IMMEDIATE` across it through an enlisted session, which
forfeits the `SQLITE_BUSY` retry for the operation most likely to contend for the write lock. The
window is not silent — a concurrent writer makes the insert fail loudly rather than being skipped. `GroupJoin` ([#25](https://github.com/JasperFx/fisher/issues/25)) was left for last in that tier for
the right reason — every locator and all three implicit filters qualified for two tables — and is now
done; see below.

## Joins — the piece where the port stopped being the answer

**#25 is the one issue so far where following Polecat's shape would have made Fisher worse**, and it is
worth reading the two side by side before touching `Linq/Joins/`. Three divergences, each verified by
reverting it:

- **The join is a `JoinClause` on the ordinary `Statement`, not a parallel `JoinStatement`.** Polecat's
  join path re-implements the select list, the wheres, the ordering, the paging and the count; Fisher's
  `Count`, `Any`, `ToPagedListAsync` and `ToSql` serve a join without knowing it is one. The single
  place that had to learn about joins is `WrapAsSubquery` — a count over a *paged* join has to carry the
  join into the subquery or it counts the outer table. The test that catches that has to page to a size
  between the two counts, which the first version of it did not.
- **The table alias is threaded through `MemberFactory`, not rewritten into finished SQL.** Polecat has
  an `AliasingCommandBuilder` and a string-replacing `AliasLocator` because it applies aliases after
  rendering; that produces valid SQL reading the wrong table whenever a pattern matches something it
  should not. Removing the qualifier fails 17 of the 27 join tests, most of them silently wrong rather
  than erroring.
- **Both documents are materialized by their own storages' selectors**, the inner one through an
  offsetting `DbDataReader` view, because a closed-shape selector reads from fixed positions. Polecat
  deserializes the `data` column directly, which loses `doc_type` resolution — a joined sub-class comes
  back as its base — and every metadata binder with it.

**Polecat also drops the inner query's `Where` clauses silently**, collecting only its tenant and
soft-delete filters. Fisher parses the inner source with the same parser and the inner alias, so
`GroupJoin(session.Query<Catch>().Where(...))` means what it says.

The placement rule worth remembering: **everything about the inner side goes in the `ON` clause, and a
post-join `where` goes in the `WHERE`** — the first says which rows may match, the second which joined
rows survive, and on a left join the difference is visible in the answer. Moving the inner-side filters
to the `WHERE` fails five tests, all of them cases where a left join quietly became an inner one.

Two follow-ups were filed rather than shipped half-done, and **both are now closed** — #54 below, and
more than one join per query ([#55](https://github.com/JasperFx/fisher/issues/55)). #55's premise was
right: `Statement.Joins` was already a list and everything above it was written for exactly two sides.
What it cost in the end was one type. A second join is written against the *shape* the first produced,
so its outer key names no document until that shape is resolved back to one; `JoinShape` composes that
rung by rung, and the outer/inner pair everywhere else became a list of `JoinSide` without any new
idea. Two things only appear past the second join: a shape has to be carried whole as well as member by
member (a `GroupJoin`'s own selector names the entire previous rung), and a *third* join's shape holds
the second's shape, so a member access on it has to be folded or it lands on an anonymous-type
construction that evaluates in memory and translates to nothing.

### #54 — the aggregates and `Last` over a join, and the defect underneath them

The issue read as a missing feature and half of it was a **bug on the unjoined path**. Both terminals
reached `Build<T>`, which asks the schema for a mapping of the query's *element* type — and a join's
element type is the caller's result shape, a projection's is whatever it produced, and neither is a
document. So `Select(...).SumAsync(...)` did not refuse: it threw `InvalidOperationException` about
identity members, naming neither the operator nor the reason. Building from `SourceTypeFor` instead —
which every other terminal already used — answers the join and refuses the projection by name.

Three things worth carrying:

- **The seam is one closure, not a second resolver.** `JoinPlan.Member` holds the post-join member
  mapping the `Where` and `OrderBy` already go through, so an aggregate selector cannot disagree with
  the clauses on the same statement about which side a member belongs to. Re-deriving the projection
  and the two member factories would have been three chances to.
- **The two aggregate guards needed nothing.** They ask about the *resolved member* — does it order,
  is it a number — so they were already right for a joined selector. That is the dividend of fisher#22
  having made `AggregateFunction` an enum with two distinct guards rather than a SQL string.
- **A paged `Last` over a join cannot reuse `ReverseOverPage`**, and this is the one genuinely new
  piece. That wrapper works unjoined because `json_extract(data, …)` resolves against the subquery's
  own `data` column; a join's locator is `json_extract(outer_t.data, …)` and the alias does not survive
  into the enclosing scope — `no such column: outer_t.id`, verified by trying it. The keys are aliased
  into the page's select list and the outer statement orders by the alias, which is what keyset paging
  already does to sort on a locator no member of the result exposes. Reverting to the in-place reversal
  answers about the whole join rather than the page; both directions were run.

The aggregate's paged subquery carries `Joins` and `FromAlias` for the reason `WrapAsSubquery`
documents. Dropping them is `no such column: inner_t.data` rather than a wrong number — which is worth
saying because it is the *only* place qualification is a mercy: everywhere else in this feature an
unqualified locator produces valid SQL that reads the wrong table.

Both LINQ spellings are supported, which is more than the issue asked for: query syntax's plain `join`
clause emits `Queryable.Join` rather than `GroupJoin`, and a `where` or `orderby` after it names the
transparent identifier rather than the projected result. One rewriter collapses all of it onto
`(outer, inner) => …`; which shape a later clause names is decided by its parameter's *type*, and which
side a member belongs to by parameter *reference* — a self-join makes the type ambiguous.

## The 2.45.0 bump, and the first suite to check something nothing else did

`ConjoinedEventTenancyCompliance` (8 tests) and `SubscriptionCompliance` (6) were enrolled and were
green on the first run. **No production change** — the cost was two seam members and one small partial:

- `ComplianceStoreConfig.ConjoinedEventTenancy` → `options.Events.TenancyStyle = Conjoined`, which has
  to be set before `ApplyAllConfiguredChangesToDatabaseAsync` because it is a *schema* decision:
  `StreamsTable` and `EventsTable` read it when they build their columns and their primary key.
- `IComplianceStoreRegistrar.Subscribe(ComplianceSubscription)` → `Projections.Subscribe(...)`, with
  the name pinned to `ComplianceSubscription.SubscriptionName`. Fisher's `SubscriptionWrapper` happens
  to derive exactly that string from the type name, but progression is keyed on it and a store should
  not leave that resting on a naming convention it could reasonably change.
- `ComplianceSubscription.Fisher.cs`, the per-consumer partial — the same shape as
  `ComplianceFlatTableProjection` and for the same reason. Fisher's is the closest of the three stores
  to being writable once, because fisher#21 took JasperFx's lifted `IDaemonChangeListener` rather than
  copying Polecat's older product-local `IChangeListener`.

**The tenancy suite is the first to check a Fisher feature that had never had a cross-store test.**
Every other suite so far has either confirmed a port or demanded a new feature. Conjoined event tenancy
was built with the original schema work — `fi_streams` and `fi_events` have keyed on `(tenant_id, id)`
since then — and the only thing holding it was Fisher's own `event_store_schema_creation`, a schema
test. A schema test cannot see the property that actually matters: *isolation*, whose failure mode is
silent and asymmetric, since a store that leaks across tenants still answers correctly for the tenant
that owns the data and misbehaves only for the other one. The suite checks both directions on every
test, over a stream id deliberately reused across two tenants.

**Verified load-bearing rather than assumed.** A suite that passes on the bump is exactly where a
seam member that quietly does nothing would hide, so the flag was removed and the suite re-run: it
fails with `ExistingStreamIdCollisionException` from `AppendPlanner`, which is precisely the "collide
on append" outcome the suite's own design notes predict for a store keying on id alone. The flag is
doing the work.

Like 2.43.0 and 2.44.0 this is a compliance-tests-only release — the core assemblies are unchanged and
the whole diff is the two suite files, three seam additions and the version. **With it the upstream ES
compliance backlog is empty**, so twenty-eight was where the *event* half sat until a new one was
filed. 2.47.0 opened a second half rather than a twenty-ninth event suite — see the document contract
below. Two have been filed since, both from widened contracts rather than from a reopened backlog:
`BinaryEventSerializationCompliance` in 2.50.0 (the twenty-ninth) and `AggregateWriteCacheCompliance`
in 2.51.0, putting the event half at thirty.

## The 2.44.0 bump cost nothing whatever

The first bump to add suites and need **no Fisher change at all** — not a seam member, not a line of
production code. `RebuildAndCatchUpCompliance` (11 tests) and `DeadLetterCompliance` (6) were enrolled
and were green on the first run.

Both were filed upstream as needing a seam addition and neither did, which is worth recording because
the reasoning generalises. The whole rebuild surface — seven `RebuildProjectionAsync` overloads, both
`CatchUpAsync` forms, `PrepareForRebuildsAsync` — is declared on the shared `IProjectionDaemon`, which
the fixture's `StartDaemonAsync` already returns. The dead letter path is
`IEventStore<TOperations, TQuerySession>.ContinuousErrors` for the policy and
`IEventStore.AllDatabases()` → `IEventDatabase.QueryDeadLetterEventsAsync` for the rows; Fisher
implements all three because the daemon needs them regardless of any suite.

The trick the dead letter suite uses is worth knowing: it casts the fixture's **non-generic**
`IEventStore` to the closed generic to reach `ContinuousErrors`. That is safe because the suite is
generic over the same session pair the store closes over, and it reaches the entire generic store
surface without any seam member at all.

**The rebuild teardown test is the one with teeth.** A rebuild that replays onto surviving rows looks
correct for every stream whose events still exist, and is wrong only for rows the replay can no longer
produce — so it passes any assertion about a live aggregate and fails only on stale state. The suite
plants a document with no backing events and requires the rebuild to remove it. Fisher already had
this right; it is the same divergence `TeardownExistingProjectionStateAsync` had to learn for flat
tables via `IPublishesTables`, now checked for document projections too.

Like 2.43.0, this is a compliance-tests-only release — 2.44.0 is one commit past 2.43.0 and that
commit touched only the two new suite files and the version.

**One disclosure carried over from upstream.** The 2.44.0 commit message records two unreproduced
failures of `a_rebuild_reproduces_the_projected_state` on Polecat early in that suite's development,
with no error text and no reproduction, passing ever since. Not seen on Fisher: 15 consecutive runs of
the rebuild suite clean, plus two full 216-test compliance runs. Recorded so a first sighting here is
recognised rather than investigated cold.

## The 2.43.0 bump cost nothing but the seam

Both new suites went green **on the bump alone** — 21 tests, no production change. That is the point
of them: fisher#9 (masking) and fisher#10 (compacting) were ported from Polecat's shape before a
shared suite existed to check the shape was right, and this is what turns "ported faithfully" from a
claim into a fact.

`StreamCompactingCompliance` needed nothing at all. `CompactStreamAsync<T>` was lifted onto
`IEventStoreOperations` as a default-implemented throw back in 2.41.0, so the suite reaches it through
the shared operations surface — a store without compacting surfaces as a `NotSupportedException` from
the DIM rather than a compile error, which is exactly the shape that lets a suite ship ahead of an
implementation.

`EventDataMaskingCompliance` cost **three seam members and nothing else**. `IEventDataMasking` became
shared in the same 2.41.0 lift, but the entry point that hands one out did not — every store spells it
on its own `Advanced` surface and those share no interface. So:

| Seam member | Fisher's |
|---|---|
| `FisherComplianceFixture.ApplyEventDataMaskingAsync` | `Store.Advanced.ApplyEventDataMaskingAsync` — signatures already matched one for one |
| `FisherComplianceRegistrar.AddMaskingRule<T>(Action<T>)` | `EventGraph.AddMaskingRuleForProtectedInformation<T>(Action<T>)` |
| `FisherComplianceRegistrar.AddMaskingRule<T>(Func<T,T>)` | `EventGraph.AddMaskingRuleForProtectedInformation<T>(Func<T,T>)` |

The `Action` / `Func` split the seam demands is the split Fisher already had, and for the same reason
the suite gives: only the mutating form reaches contravariantly, because `IEvent<out T>` is covariant
while assigning a replacement back needs the closed `Event<T>`'s setter. See CLAUDE.md, "Event data
masking".

The core packages did not move — `JasperFx` and `JasperFx.Events` 2.43.0 are byte-identical in
documented public API to 2.42.2. This was a compliance-tests release.

**fisher#13's intermittent rebuild failure is gone**, fixed at `e3c9912` — the session's operation
queue was not thread-safe. Earlier handoffs described it as the one known flake; it no longer is.

## All seven filed issues closed

The tracker was empty when this pass started, while ROADMAP named five unbuilt features — against
Fisher's own convention that a deferred gap lives in the tracker rather than in a doc. Seven were
filed; all seven are done — #19, composite projections, was the last and shipped, so this list is
closed rather than outstanding.

Three of the seven turned up a real defect or a wrong premise, which is the useful part:

- **#18** — the difficulty was the *positional slot contract*, not the SQL. The shared upsert binds
  four trailing slots unconditionally, overwrite two; Fisher's `guarded` flag is false under Numeric
  because it means "Optimistic" to its caller, so reading it produced a two-slot statement for a
  four-slot binder and an `IndexOutOfRangeException` from inside Weasel naming nothing of Fisher's.
- **#20** — everything a container disposes was `IAsyncDisposable` only, and a `ServiceProvider`
  disposed synchronously *refuses* such a service. Since sessions register scoped, that made a scoped
  session unusable rather than merely less efficient.
- **#17** — this issue's own premise was wrong. `dotnet_type` cannot be the discriminator: it holds an
  assembly-qualified name and its binder takes no alias resolver. A separate `doc_type` column was
  needed after all.

| Issue | Why it is worth knowing |
|---|---|
| ~~[#15](https://github.com/JasperFx/fisher/issues/15)~~ `OpenReadOnlyEventStore` | **The one real finding.** Its doc comment blamed a missing paged event query layer; fisher#9 built one. `EventQuery` is flat exact-match filters plus paging, not an expression, and every column it names is on `fi_events`. Small, with a Polecat template. |
| ~~[#16](https://github.com/JasperFx/fisher/issues/16)~~ indexes | `Duplicate` is currently the only way to get one. SQLite indexes expressions directly, so this is *cheaper* here than on the siblings — but the indexed expression must be built from `MemberFactory`'s `TypedLocator`, or it is created, never used, and reports nothing. |
| ~~[#17](https://github.com/JasperFx/fisher/issues/17)~~ hierarchies | `dotnet_type` is already the discriminator, so no schema change. Decide whether it holds a short alias before anything writes rows. |
| ~~[#18](https://github.com/JasperFx/fisher/issues/18)~~ numeric revisions | The one item on this list with no SQLite-specific answer needed, which is unusual enough to say. |
| ~~[#19](https://github.com/JasperFx/fisher/issues/19)~~ composite projections | Nearly as free as it looked — `FisherCompositeProjection` closes JasperFx's base and `CompositeIProjectionSource` presents a bare `IProjection` as a stage. What it cost was member teardown (fisher#63): a wrapper holding a member must be asked what it publishes, or a rebuild replays onto rows the previous run left. |
| ~~[#20](https://github.com/JasperFx/fisher/issues/20)~~ `AddFisher` | The largest gap between "works" and "usable without boilerplate". |
| ~~[#21](https://github.com/JasperFx/fisher/issues/21)~~ subscriptions | `ISubscriptionRunner` is resolved by a soft `as` cast, so not implementing it fails at runtime rather than at compile time — which is why it reads as absent rather than broken. |

## Where we are against the compliance suites

`JasperFx.Events.ComplianceTests` 3.44.0-alpha.2 ships 135 suites; Fisher enrolls **132 of them, 3079 (3101 on net11.0) tests**, counting
the vector projection suite from `JasperFx.Events.ComplianceTests.DotNet` beside the four excused (`BackfillCompliance`,
`ProjectionRolloutCompliance`, `RebuildByIdentityCompliance`, `RebuildByIdentityFromTagCompliance`).
Fisher passes **3079 (3101 on net11.0) of them, across all
132 suites**. Every suite compiles; every one is also subclassed and running. The five that did not
pass on the 2.65.0 pin were the upstream ones described at the top of this file, and 2.66.0 closed
all five.

**3.22.0 added `ProjectionLagHealthCheckCompliance`, 6 tests** (jasperfx#1359), which Fisher enrolls with the
registration `AddFisherAsyncDaemonHealthCheck` builds. See "JasperFx 3.22.0" at the top of this file.

**3.21.1 added four facts to `DcbTagQueryAndConsistencyCompliance`** (jasperfx#1349 / #1350): two for tag type
discovery and two for tag reads through a query session. See "JasperFx 3.21.1" at the top of this file.

**3.20.0 added `EventTagReadCompliance` (10), `TagValueListingCompliance` (20), `SingleStreamRebuildCompliance`
(12) and `DocumentIndexUsageCompliance` (10), five facts to `DcbTagQueryAndConsistencyCompliance`, and cost five
members** (jasperfx#1316–#1319, #1322). See
"JasperFx 3.20.0" at the top of this file.

**3.19.0 added `EventRangeCountCompliance`, 12 tests, and cost one `IEventDatabase` member**
(jasperfx#1312). See "JasperFx 3.19.0" at the top of this file.

**2.102.0 added `PendingEventAgeCompliance`, 12 tests, and cost one `IEventDatabase` member**
(jasperfx#1150). See "The JasperFx 2.102.0 bump" at the top of this file.

**2.98.0 added six tests to `EventProjectionRegistrationCompliance` and cost nothing.** They pin
`SubscriptionDescriptor.PublishedTypes` (jasperfx#1102) through `TryCreateUsage`, and all six were green on
the bump alone: the descriptors are JasperFx's, and Fisher's own projection sources needed no change.

**2.68.0 added five tests to two existing suites and cost nothing** (fisher#241 took the bump for
`JasperFx.Events.Vectors`). `EventStoreExplorerCompliance` went from 14 to 18 with the four
database-scoped explorer reads — recent streams, stream metadata and stream events scoped to one
`IEventDatabase` agreeing with the store-global read, and a null database refused — and
`AsyncDaemonCompliance` from 2 to 3 with the registered shard names reachable from the non-generic
`IEventStore` (jasperfx#815). All five were green on the bump alone, and none of them is Fisher's
code: the scoped reads are interface defaults that forward to the store-global read when the store
reports `DatabaseCardinality.Single` — the suite skips itself otherwise — and the shard names are a
default over the closed generic's `AllShards()`. Worth knowing before assuming the four scoped facts
say anything about database-per-tenant: they do not run against it.

**What that does and does not claim, because the difference is load-bearing** (fisher#124). The suite
pins **API portability, not behavioural equivalence**: code written against one store compiles and
runs against another. It does not pin that the three *behave* the same, and the migration guide's
"Behaviour that differs" list is exactly what it does not pin — the exclusive methods locking the
whole file rather than one stream (they failed rather than waited until fisher#689), Marten's strictly-greater revision guard rather than Polecat's equality one, a stricter
`QueryForNonStaleData`, ordinal string comparison, applied inner-side join predicates. Read as
equivalence, "passes all 40 suites" invites using Fisher as a test double for a Marten or Polecat
application, which the divergence list argues against.

**The bump crossed three releases and the whole compliance delta is one test.** 2.54.0 and 2.55.0
changed no suite file; 2.56.0 added `usage_describes_the_registered_projections` to
`EventStoreExplorerCompliance`, taking it from 6 to 7 and the event half from 250 to 251. No suite
was added, no seam member was needed — `ComplianceStoreConfig` and `IComplianceStoreRegistrar` are
byte-identical across the three, and the suite registers its `VoyageSnapshot` through the
`config.Snapshot<T>(SnapshotLifecycle.Inline)` that was already there.

**That one test is fisher#120's regression guard, and it is worth knowing why it is shared rather
than Fisher's** (jasperfx#700). `TryCreateUsage` had exactly one shared test and it asserted on
`usage.Events` alone, so a store could fill that list, leave every other slot on `EventStoreUsage`
empty, and pass the whole suite — which is what Fisher did for several releases, describing none of
its twenty registered projections to `projections list`, `projections rebuild` or CritterWatch.
Nothing about the omission was dialect-specific, so there was no store-level decision anywhere to
prompt somebody to look. It is registered **Inline** on purpose: an implementation describing the
daemon's shards rather than the registrations would look correct and still answer nothing for an
inline-only store, which is exactly the shape that went unreported.

**2.49.0 added no suite file and still required production work**, which is the first bump of that
shape: `DocumentLoadAndStoreCompliance` gained three tests for `LoadAsync<T>(object)` (jasperfx#665 /
fisher#89) and `DocumentComplianceConfig` gained `ValueTypes`. Diffing the suite *list* would have
reported a clean bump — diff the contents.

The library is now two halves. The **event sourcing** half is 43 enrolled suites and 466 tests, and the
upstream backlog it emptied in 2.45.0 refilled in 2.64.0 — see "Wave 13" below. The
**document** half arrived in 2.47.0 (jasperfx#647) and is now seven suites, 69 tests, over the
store-agnostic document contract Fisher implements for fisher#68. Every suite added since 2.49.0 has
landed in that half rather than the event one. It exists because the document side had no shared
definition at all — Fisher's document parity with Polecat was established by the one-time
hand-comparison that filed #22–#50, and enrolling replaces it with something standing.

The ten suites added since 2.39.5 divided cleanly into "already true" and "had to be built", and the
ratio is worth noticing — eight of the ten cost nothing, because they arrived after Fisher had already
been built to the sibling's shape:

| New suite | Arrived | What it cost |
|---|---|---|
| `StringStreamIdentityCompliance` | 2.40.0 | Nothing. 19 tests green on the bump alone — `StreamIdentity.AsString` was already built to the shape the suite expects. |
| `SnapshotLifecycleCompliance` | 2.40.0 | Nothing. 6 tests green on the bump alone; inline and async snapshots already agreed. |
| `MultiStreamProjectionCompliance` | 2.40.0 | One file. `MultiStreamProjection<TDoc, TId>` closes JasperFx's shared base over Fisher's session pair, and all 10 tests passed first run — slicing, `Identities`, `FanOut`, inline and async. The document-storage work that let a projection key on a string paid for this. |
| `FlatTableProjectionCompliance` | 2.41.0 | A real feature: `Projections/Flattened/`, ~700 lines. See CLAUDE.md. |
| `StrongTypedIdentityCompliance` | 2.42.0 | A real feature, fisher#14: `Storage/StrongTypedId.cs` and `StrongTypedIdentification`. No new seam was needed — `IIdentification<TDoc,TId>` had already reserved the three members for it. |
| `EventDataMaskingCompliance` | 2.43.0 | Three seam members, no production change. 10 tests green on the bump. |
| `StreamCompactingCompliance` | 2.43.0 | Nothing at all. 12 tests green on the bump; the member was already on the shared operations surface. The twelfth arrived with jasperfx#796 in 2.66.1, which is also the fix for fisher#203. |
| `RebuildAndCatchUpCompliance` | 2.44.0 | Nothing at all. 11 tests green on the bump; the whole rebuild surface is on `IProjectionDaemon`. |
| `DeadLetterCompliance` | 2.44.0 | Nothing at all. 6 tests green on the bump; `ContinuousErrors` and `QueryDeadLetterEventsAsync` were already there for the daemon. |
| `ConjoinedEventTenancyCompliance` | 2.45.0 | One seam member, no production change. 8 tests green on the bump — and the first suite to test a Fisher feature nothing cross-store had covered. |
| `SubscriptionCompliance` | 2.45.0 | One registrar member and a small partial, no production change. 6 tests green on the bump; fisher#21 had already built it to the shape. |

| `DocumentQueryCompliance` | 2.47.0 | Nothing beyond the contract binding below. 17 tests green on the first run. **Deliberately not a LINQ conformance suite** — it pins the minimum translatable set `Query<T>()` promises, and upstream's position that LINQ is out of shared-compliance scope permanently is unchanged. |
| `DocumentDeleteCompliance` | 2.47.0 | Nothing. 10 tests, first run. |
| `DocumentLoadAndStoreCompliance` | 2.47.0 | Nothing. 8 tests, first run. |
| `DocumentSessionCompliance` | 2.47.0 | Nothing. 7 tests, first run. |

The four document suites shared one cost between them rather than each paying: four interface
declarations, one partial class on the query provider, and one constraint widening — Fisher's
by-identity document read surface was `where T : class` where the contract is `where T : notnull`.
Widening it removed an inconsistency rather than creating one, since `Store`, `Delete`, `DeleteWhere`
and `Query<T>` were already `notnull`. See "The store-agnostic document contract" in CLAUDE.md.

### Wave 13 — the first suites to run anywhere (fisher#184)

**2.64.0 added eight event sourcing suites, deepened `SubscriptionCompliance`, and widened four more —
and not one of them had ever been executed against a real event store.** The JasperFx repository
enrols only the document suites, so the whole wave arrived compile-checked and design-reasoned.
Fisher enrolling them is first-contact runtime validation, and that changes what a failure means: a
red fact here is as likely to be an over-tight assertion as a store bug, so every one was classified
rather than assumed. Nineteen were red on the first run, in six groups.

**Five were genuine Fisher bugs, all fixed here.** Each had the same shape — a correct-looking
implementation nothing local had reason to question:

- **`AlwaysEnforceConsistency` did nothing** (jasperfx#762). `AppendPlanner.CollectActionableStreams`
  kept only streams with at least one event, so a stream fetched for writing, flagged, and then left
  alone was dropped from the unit of work along with its version guard. The flag is on the shared
  `IEventStream`, Fisher forwarded it to the `StreamAction` faithfully, and nothing else ever read
  it. Invisible to any ordinary append test, because appending one event brings the ordinary guard
  back — the empty case is the whole subject of the flag.
- **Appending to an archived stream landed** rather than being rejected. Every one of Fisher's own
  archiving tests checks the flag and the reads; none of them tried to write afterwards.
  `JasperFx.Events.ArchivedStreamException` is the refusal, raised from the planner — and deliberately
  *not* for a `StartStream`, where an archived id is still an id in use and the collision is the more
  useful answer.
- **`FisherProjectionStorage.ArchiveStream` was an empty method**, with a comment reasoning about the
  wrong question: it said archiving leaves the snapshot alone and a projection wanting its document
  removed says so with `ShouldDelete` — both true, and neither what the seam asks for. It means
  *archive the stream*, and both siblings queue their archive operation there.
- **`FetchLatest` by natural key threw on a miss** where the contract is null, which made the
  key-shaped spelling the one member of the family that could not answer "does this aggregate
  exist?". `FetchForWriting` still throws, and jasperfx#764 deliberately leaves that miss out of
  shared scope because the three stores genuinely disagree about it.
- **Renaming a natural key left the old row behind**, so the superseded identifier resolved forever
  and its slot in the lookup's primary key could never be claimed by another stream. Both siblings
  reframed the same behaviour as a defect (polecat#435 / marten#5041); Fisher was the third.

**Two were upstream bugs**, filed and fixed in `jasperfx` — see "Red" at the top of this file for
what they are and why they are still red here.

**Three suites are enrolled and gated off** for a LINQ surface Fisher does not have, listed with the
header above. **One is not enrolled**: `UpcastingCompliance`, which is the next node's work.

**The rest were green on the bump**, which is the part worth stating plainly, since it is the larger
number: `ProjectionScenarioCompliance` (20) and `ProjectionCoordinatorCompliance` (6) both passed
first run. The second is the one to notice — it exists *because of* fisher#138, where Fisher
registered only an `IHostedService` over a class implementing nothing else and both documented routes
to the running daemon failed while all 37 suites passed. Its pause/resume fact targets exactly the
`StartAsync` bug that had, and it is green, which is the shared confirmation fisher#138's local tests
could not be.

Two features were built to enrol rather than to gate: `Fisher.Batching.FetchStreamStatePlan` and
`FetchStreamPlan` (parity with polecat#370), two small classes that make `StreamQueryPlanCompliance`'s
13 facts real; and the registrar's `UseMessageOutbox` plus the `RecordingMessageOutbox` partial, which
is what lets `ProjectionSideEffectCompliance` assert a *nonzero* publish count rather than facts that
are all vacuously true of a store that dropped every message.

**Four local test files gave facts up to the shared suites**, each noted at the site rather than
deleted silently: `projection_scenarios.cs` entirely (4 facts), four of `projection_coordinator.cs`'s
seven, two of `natural_keys.cs`'s twelve and two of `subscriptions.cs`'s eight. What stayed in each
case is what is Fisher's alone — the `ResetAllDataAsync` daemon handling, `FetchForWritingByNaturalKey`
and `UnknownNaturalKeyException` (which jasperfx#764 excludes on purpose), the subscription wrapper's
naming.

**Green on all one hundred thirty-two is not the same as feature-complete.** The suites cover what is portable
across stores; "Deliberate gaps" below is still the honest list of what Fisher does not do.

### Green — 132 suites, 3079 (3101 on net11.0) tests

Event sourcing — 100 suites, 1960 (1965 on net11.0) tests:

| Suite | Tests |
|---|---|
| `EventQueryCompliance` | 53 |
| `DcbTagQueryAndConsistencyCompliance` | 44 |
| `DcbAppendConditionCompliance` | 38 |
| `DcbTagAttributeCompliance` | 12 |
| `DcbTagRuleCompliance` | 10 |
| `DcbIdentityFromTagCompliance` | 6 |
| `ProjectionScenarioCompliance` | 20 |
| `IdentityRebuildCompliance` | 18 |
| `MultiStreamParkedIdentityCompliance` | 44 |
| `ParkedIdentityCompliance` | 31 |
| `EventRangeMarkCompliance` | 12 |
| `EventRewriteCompliance` | 8 |
| `StringStreamIdentityCompliance` | 21 |
| `EventStoreExplorerCompliance` | 18 |
| `NaturalKeyCompliance` | 29 |
| `NaturalKeyRegistrationCompliance` | 15 |
| `MappedNaturalKeyCompliance` | 7 |
| `AggregateStreamStatsCompliance` | 13 |
| `StreamArchivingCompliance` | 36 |
| `StreamTombstoningCompliance` | 9 |
| `ProjectionFloorCompliance` | 9 |
| `ProjectionStepThroughCompliance` | 4 |
| `StreamStateQueryCompliance` | 15 |
| `EventDataQueryCompliance` | 15 |
| `AggregateWriteCacheCompliance` | 146 |
| `StrongTypedIdentityCompliance` | 23 |
| `FetchForWritingCompliance` | 33 |
| `StreamQueryPlanCompliance` | 13 |
| `FetchLatestCompliance` | 62 |
| `PendingEventAgeCompliance` | 12 |
| `EventRangeCountCompliance` | 12 |
| `ProjectionLagHealthCheckCompliance` | 16 |
| `DcbStreamIdentityTagCompliance` | 13 |
| `SingleTagProjectionCompliance` | 20 |
| `TagValueListingCompliance` | 20 |
| `EventTagReadCompliance` | 10 |
| `SingleStreamRebuildCompliance` | 12 |
| `AlwaysEnforceConsistencyCompliance` | 11 |
| `ConjoinedEventTenancyCompliance` | 26 |
| `EventDataMaskingCompliance` | 21 |
| `RebuildAndCatchUpCompliance` | 11 |
| `StreamCompactingCompliance` | 25 |
| `StreamReadCompliance` | 11 |
| `SubscriptionCompliance` | 12 |
| `FlatTableProjectionCompliance` | 10 |
| `MultiStreamProjectionCompliance` | 17 |
| `EventMetadataCompliance` | 23 |
| `ProjectionStatusCompliance` | 9 |
| `ProjectionSideEffectCompliance` | 12 |
| `SelfAggregatingEvolveCompliance` | 8 |
| `DatabasePerTenantExplorerCompliance` | 7 |
| `LiveAggregationCompliance` | 7 |
| `ShardedTenancyExplorerCompliance` | 7 |
| `UpcastingCompliance` | 7 |
| `AssignTagWhereCompliance` | 6 |
| `BinaryEventSerializationCompliance` | 6 |
| `DcbHasTagLinqCompliance` | 6 |
| `DeadLetterCompliance` | 6 |
| `ProjectionCoordinatorCompliance` | 16 |
| `SnapshotLifecycleCompliance` | 15 |
| `StringIdentitySingleStreamCompliance` | 6 |
| `AggregateToLinqOperatorCompliance` | 5 |
| `AggregateToManyCompliance` | 5 |
| `RebuildConcurrencyCapCompliance` | 5 |
| `ActivityCorrelationCompliance` | 4 |
| `AsyncDaemonCompliance` | 7 |
| `CompositeProjectionCompliance` | 3 |
| `CompositeKeepUnchangedMembersCompliance` | 2 |
| `EventProjectionEnrichmentCompliance` | 3 |
| `EventProjectionRegistrationCompliance` | 9 |
| `AutoDiscoveredAggregateCompliance` | 2 |
| `DcbDateOnlyTagCompliance` | 6 |
| `AggregationConventionCompliance` | 30 |
| `AsyncFetchForWritingCompliance` | 41 |
| `AsyncFetchLatestCompliance` | 71 |
| `DaemonErrorHandlingCompliance` | 3 |
| `DcbConjoinedTenancyCompliance` | 13 |
| `DcbTagLifecycleCompliance` | 42 |
| `EventAppendCompliance` | 13 (18 on net11.0) |
| `EventFailureCategoryCompliance` | 6 |
| `EventSkippingCompliance` | 6 |
| `EventTypeMappingCompliance` | 5 |
| `ExtendedProgressionCompliance` | 21 |
| `HighWaterAdvanceCompliance` | 7 |
| `LiveFetchForWritingCompliance` | 33 |
| `LiveFetchLatestCompliance` | 62 |
| `MultiDatabaseDaemonCompliance` | 3 |
| `MultiDatabaseTenancyCompliance` | 23 |
| `ProjectionValidationCompliance` | 7 |
| `ReadYourWritesCompliance` | 9 |
| `StreamIdentityGuardCompliance` | 18 |
| `StringKeyedAsyncFetchForWritingCompliance` | 41 |
| `StringKeyedAsyncFetchLatestCompliance` | 71 |
| `StringKeyedFetchForWritingCompliance` | 33 |
| `StringKeyedFetchLatestCompliance` | 62 |
| `StringKeyedLiveFetchForWritingCompliance` | 33 |
| `StringKeyedLiveFetchLatestCompliance` | 62 |
| `TenantPartitionedEventsCompliance` | 11 |
| `TransientBatchBuildCompliance` | 9 |
| `VectorProjectionCompliance` | 10 |

Documents — 32 suites, 1119 (1136 on net11.0) tests, through `FisherDocumentComplianceFixture`:

| Suite | Tests |
|---|---|
| `DocumentStoreDiagnosticsCompliance` | 94 |
| `SoftDeleteCompliance` | 17 |
| `DocumentMetadataCompliance` | 16 |
| `DocumentQueryCompliance` | 17 |
| `DocumentConjoinedTenancyCompliance` | 24 |
| `DocumentSearchCompliance` | 15 |
| `DocumentLoadAndStoreCompliance` | 15 |
| `DocumentCommitListenerCompliance` | 10 |
| `DocumentDeleteCompliance` | 10 |
| `NumericRevisionCompliance` | 19 |
| `PendingStreamActionsCompliance` | 9 |
| `DocumentSessionCompliance` | 7 |
| `DocumentSessionEventsCompliance` | 5 |
| `GuidOptimisticConcurrencyCompliance` | 28 |
| `DocumentIndexUsageCompliance` | 10 |
| `DateOnlyIdDocumentCompliance` | 7 |
| `BinaryDocumentCompliance` | 25 |
| `DocumentForeignKeyCompliance` | 15 |
| `DocumentHierarchyCompliance` | 22 |
| `DocumentIdentityAssignmentCompliance` | 6 |
| `DocumentWriteContractCompliance` | 15 |
| `LinqAggregateCompliance` | 42 |
| `LinqChildCollectionCompliance` | 107 |
| `LinqDateCompliance` | 13 |
| `LinqGroupByCompliance` | 30 |
| `LinqJoinCompliance` | 31 (33 on net11.0) |
| `LinqOrderingAndPagingCompliance` | 115 |
| `LinqSelectCompliance` | 107 |
| `LinqStringCompliance` | 19 |
| `LinqWhereCompliance` | 174 (187 on net11.0) |
| `PatchingCompliance` | 77 (79 on net11.0) |
| `StrongTypedDocumentIdCompliance` | 18 |

### Nothing in the fixture throws any more

`FisherComplianceFixture` implements every member and none of them throws. `LoadDocumentAsync` for a
strongly typed id was the last one, and fisher#14 closed it — it now closes the two-parameter
`LoadAsync<T, TId>` over the wrapper's runtime type by reflection, because the suite hands the id over
as `object` and its runtime type is the only thing naming `TId`.

The discipline still stands for the next seam member that arrives ahead of the feature: a member
Fisher cannot honour throws naming its milestone, so enrolling prematurely fails loudly rather than
passing on a stub.

`CreateBatch` went live with DCB tags, adapting Fisher's own `IBatchedQuery`. `EventStore` hands back
the `DocumentStore`. `StartDaemonAsync` builds one daemon per fixture and keeps it, so disposal can
stop it — a second daemon over the same file would mean two writers contending for one lock.

`QueryTableAsync` arrived with 2.41.0 and is the seam's only raw data access — a table name in, every
row out, deliberately predicate-free. Fisher's does the schema fold and converts a lowercase-canonical
Guid string back to a `Guid`, because SQL Server has `uniqueidentifier` and PostgreSQL has `uuid` while
SQLite has neither, so on Fisher *something* has to convert. See CLAUDE.md for why that is the honest
answer rather than a fudge.

`EventOperations.Unsupported.cs` is **gone**, and that is the milestone the file existed to mark. It
collected every `IEventStoreOperations` member Fisher threw on, one file on purpose so that its
shrinking was a visible progress measure; fisher#9 and fisher#10 took the last two (`OverwriteEvent`,
`CompletelyReplaceEvent`) out to `EventOperations.Rewriting.cs`, and the 2.43.0 pass found the file
holding nothing but an unreferenced `const string`. **Nothing on `IEventStoreOperations` throws any
more.** If a future JasperFx release widens the interface past what Fisher implements, bring the file
back rather than scattering throws through the partials.

### The rebuild concurrency cap

`StoreOptions.MaxPoolSize` is a Fisher-specific knob and the one place this milestone diverges from
the siblings. Marten and Polecat derive the cap from a real connection-pool ceiling — Npgsql's and
SqlClient's `Max Pool Size` keyword. `Microsoft.Data.Sqlite` has no such keyword; its
`SqliteConnectionStringBuilder` exposes only a boolean `Pooling`. So the ceiling is a store option and
nothing folds it into the connection string.

Its default of 8 is chosen for the cap it produces rather than as a pooling recommendation:
`max(1, 8 / 8)` is 1, and one is the honest answer for SQLite, where writers serialize at the file
level and concurrent rebuild cells contend for the same write lock instead of parallelising. The
shared suite only ever sets the ceiling explicitly, so `Events/rebuild_concurrency_cap.cs` is what
pins the default.

### The `IEventStore` surface

`DocumentStore` implements JasperFx's `IEventStore` explicitly, in `DocumentStore.EventStore.cs`, so
none of it lands on the store's own public API. Most of the interface is default-implemented by
JasperFx and left alone. Fisher overrides the two explorer reads it can answer out of `fi_streams`
(`GetRecentStreamsAsync`, `GetStreamMetadataAsync`) and supplies `TryCreateUsage`; the required
one required member it cannot honour — `OpenReadOnlyEventStore`
([fisher#15](https://github.com/JasperFx/fisher/issues/15)) — throws naming its milestone rather
than returning an empty result a monitoring tool would render as "no data". The 2.43.0 pass found
that member's doc comment stale: it blamed a missing paged event query layer, and fisher#9 had
already built one. `EventQuery` is a flat bag of exact-match filters plus paging, so what is actually
left is the filter-to-SQL mapping, `limit`/`offset` and a `count(*)`. That is now the only
throw of its kind left anywhere in Fisher. `BuildProjectionDaemonAsync` and `CompactStreamAsync`
(fisher#10) were both on that list and are both real.

Two SQLite-specific things the shared suite does **not** cover, pinned by
`src/Fisher.Tests/Events/event_store_explorer.cs` instead:

- **`GetStreamMetadataAsync` normalises Guid casing.** `fi_streams.id` holds the lowercase canonical
  form and SQLite's default collation is case-sensitive, so an uppercase Guid string matches nothing.
  The compliance suite only ever passes `Guid.ToString()`, which is already lowercase, so it would
  pass either way. `stream_metadata_is_found_regardless_of_guid_casing` fails without the parse.
- **Recent-stream ordering is a string sort** over ISO-8601 TEXT, correct only while
  `SqliteTimestamp.Format` stays fixed-width, UTC and millisecond-precision.

## The async daemon

Landed across five increments, each built, tested and committed before the next began:

| Increment | What | Commit |
|---|---|---|
| 1 | `IEventDatabase` on `FisherDatabase` — progress reads/writes, highest sequence, timestamp floor, non-stale wait | `1a0e15e` |
| 2 | `FisherHighWaterDetector` | `f5d5cb8` |
| 3 | `FisherEventLoader` + `FisherProjectionBatch` | `dc42709` |
| 4 | `IEventStore<IDocumentSession, IQuerySession>` on `DocumentStore` + `FisherProjectionDaemon` | `Daemon steps 4-5` |
| 5 | `SnapshotLifecycle.Async`, the fixture's daemon pair, enrollment | `Daemon steps 4-5` |

### The scale is not what the test count suggests

Two compliance tests, but they demand the whole daemon: start it, catch up, persist a snapshot, and
rebuild. The machinery is JasperFx's — coordinator, subscription agents, shard tracker, throttled and
resilient loaders, roughly 10,500 lines. **What a store supplies is the storage seam**, which is the
five types above; `FisherProjectionDaemon` itself is a dozen lines closing
`JasperFxAsyncDaemon<,,>` over Fisher's session pair, exactly as Polecat's is.

### `DocumentStore.Daemon.cs` ignores the `IEventDatabase` it is handed

Every member of the generic interface takes an `IEventDatabase` and every one of them works against
`Database` instead. That is not laziness: Marten and Polecat resolve a connection string off that
parameter because they can be database-per-tenant, and a SQLite store is one file. If Fisher ever
grows separate-database tenancy, these are the methods that have to start reading it.

### Teardown's missing-table check has to be in C#

A rebuild clears the projection's documents before replaying, and the table may not exist —
Fisher creates document tables on demand. The trap is that SQLite resolves a table name when it
**prepares** the statement, so `delete from t where exists (select 1 from sqlite_master ...)` fails
before the guard ever runs. The names come back from `sqlite_master` first and the delete is skipped
in C#. `rebuilding_when_the_projection_table_does_not_exist` pins it, and was verified by removing
the check — it fails with `no such table`.

Teardown runs both halves in one transaction. Deleting the progression and then failing before
clearing the documents would leave a projection replaying from zero on top of rows it already wrote,
which is the exact double-application a rebuild exists to avoid.

### The daemon warns about WAL rather than refusing to start

WAL is what lets the daemon read while a session writes; without it SQLite blocks readers for the
duration of a write, so the daemon and every application session serialize against each other. It is
on by default through `SqlitePragmaSettings.Default`, but a consumer replacing
`StoreOptions.PragmaSettings` can turn it off, and the result presents as a slow projection rather
than a misconfiguration. `BuildProjectionDaemonAsync` logs a warning; refusing to start would be the
stronger position and is not what is there.

### Async is genuinely async, and there is a test that says so

`Snapshot<T>(SnapshotLifecycle.Async)` used to throw. If lifting that had registered the projection
as Inline instead, `AsyncDaemonCompliance` would still pass — the document would already be there
when the daemon was asked for it. `an_async_snapshot_is_not_written_by_the_commit_that_appended_the_events`
asserts its *absence* before the daemon runs, which is what tells the two apart.

### The finding that shaped increment 2

**Committed `seq_id`s are contiguous on SQLite, so there is no high-water gap problem at all.** Both
halves verified against 3.51 rather than assumed:

- **Writers are serialized.** One writer per file plus `BEGIN IMMEDIATE` means a transaction's
  sequences fully commit before the next writer allocates any — no interleaving, so no hole.
- **A rollback does not consume the sequence.** SQLite keeps the `AUTOINCREMENT` counter in
  `sqlite_sequence`, an ordinary table that rolls back with the transaction. After a rolled-back
  two-row insert, the next insert reuses the number the failed one had.

Marten and Polecat must distinguish the highest sequence *issued* from the highest safe to *read*,
because a PostgreSQL sequence or SQL Server IDENTITY hands out numbers outside the transaction — a
writer can hold 7 uncommitted while 8 commits ahead of it, so reading to 8 would skip 7 forever.
Their safe-zone polling, stale-gap skipping and `SafeStartMark` machinery exists for that.

So the mark simply **is** `max(seq_id)`, and `DetectInSafeZone` has no separate answer to give.
**Do not reintroduce gap-skipping on the assumption Fisher must need it too** — it would guard a
state that cannot occur. The class comment says so as well.

`a_rolled_back_append_leaves_no_gap_in_the_sequence` is written at raw SQL deliberately: failing a
Fisher append instead proves nothing, because if the failure came before any row was inserted no
sequence was consumed and the assertion holds either way. It inserts a row, **asserts that row took
sequence 4**, rolls back, then requires the next real append to reuse 4.

### The batch must stay atomic

`FisherProjectionBatch` commits the projection's document writes **and** the progression row in one
transaction. Splitting them lets a crash between them either replay events already applied or skip
events never applied — the projection ends up permanently wrong in one direction or the other, with
nothing to signal it.

Sessions are collected rather than merged, and each flushes its *own* operations into the shared
transaction (`FisherSession.FlushOperationsAsync`), because an operation is configured against a
session as its storage context and that is what carries tenancy. Running one session's operations
through another would quietly mis-scope them.

### The loader diverges from the stream reads on purpose

Fisher's stream reads skip an unresolvable `dotnet_type` unconditionally, so a deployment can still
read events it does not know about. **The daemon must not** — silently skipping would leave the
projection permanently wrong with no signal. It honours `SkipUnknownEvents`, and otherwise throws
Fisher's own `UnknownEventTypeException`, which implements JasperFx's `IEventFailureContext` so the
daemon can classify the shard failure and name the offending sequence without knowing Fisher's
exception types. JasperFx owns only `ApplyEventException`; read-side failures belong to the store, as
in both siblings.

### The hazard that stays live

**`AUTOINCREMENT` on `fi_events.seq_id` is load-bearing, not decorative.** A bare
`INTEGER PRIMARY KEY` aliases the rowid, which SQLite **reuses** after a delete. A reused sequence
would sit below the high-water mark and be invisible to every async projection. It is also half of
why the contiguity argument above holds.

### Known gaps in what is built

Deliberate, and each throws by name rather than failing quietly. Each is tracked as an issue rather
than only as a note here:

**Nothing in the daemon throws any more.** What is left is one open question rather than a gap:

- **A message bus** — [fisher#8](https://github.com/JasperFx/fisher/issues/8). The side-effect seam
  is built, but the default outbox drops every message and Fisher ships no delivery mechanism.
  Whether that stays Fisher's answer (as it is Marten's and Polecat's) is the question on the issue.

[fisher#3](https://github.com/JasperFx/fisher/issues/3) (event-emitting projections),
[fisher#4](https://github.com/JasperFx/fisher/issues/4) (side effects) and
[fisher#5](https://github.com/JasperFx/fisher/issues/5) (dead letters) are all **closed** — see below.

### Event-emitting async projections

JasperFx drives three synchronous members on the batch. **All three do the same thing: record the
`StreamAction` and let `ExecuteAsync` plan it inside the transaction.** They can, because the action
JasperFx hands over already carries every raised event, and the single-stream-start path passes the
same action instance to each call — reference identity dedupes them.

Marten queues three different storage operations instead. That is right for Postgres and wrong here,
for two SQLite reasons: the version has to come from a read under the write lock (the slice
pre-assigns client-side from its own event count, which only matches when the projection has seen the
whole stream), and routing through `FisherQuickAppendEventsOperation` is the only thing that supplies
the `seq_id` a tag row is keyed by. Queueing Weasel's bare per-event operations would have made
raised events silently untaggable.

**Polecat no-ops these three members rather than throwing**, so an event-raising projection there
drops its events with no signal at all. Worth reporting upstream; do not copy it.

### Projection side effects

`IMessageOutbox` vends an `IMessageBatch` per unit of work, and both commit paths bracket their
transaction with its two hooks. Type names match Polecat's exactly — messaging is not dialect-specific,
so projection code ports between the stores unchanged.

**The thing worth knowing is what the tests pin, because the obvious test does not.** Recording the
hook order proves nothing: `before` then `after` is the order even if both run before the commit. The
invariant is what the rest of the database can see when each fires, so each hook probes the committed
state over a *separate* connection — invisible at `BeforeCommit`, visible at `AfterCommit`. The
hook-order test passed with `AfterCommitAsync` deliberately moved to before the commit; the probe
does not. Both commit paths have their own.

A related trap already avoided: `AfterCommitAsync` runs *outside* the resilience pipeline in the
projection batch. A retried `SQLITE_BUSY` re-executes the whole delegate, so a post-commit publish
inside it would fire twice for a transaction that had already committed.

The same property caught the batch's *input* too, and that one was silent —
[fisher#12](https://github.com/JasperFx/fisher/issues/12). `FlushOperationsAsync` drained each
session's queue as it executed, inside the retried delegate, so an attempt that failed after the
flush left the retry with nothing to write while the progression row still committed: a projection
advanced past events whose documents were never written, with no exception, no shard failure and no
dead letter. Fixed by taking the operations once before the pipeline and executing that snapshot
inside it. `a_retried_projection_batch_still_writes_its_documents` injects the failure through the
outbox's `BeforeCommitAsync`, because the injection point has to be after the flush and inside the
delegate — a competing writer fails the `BEGIN IMMEDIATE`, which is before it.

### Dead letters

`fi_dead_letters` carries `DeadLetterEvent`'s columns one for one, so CritterWatch reads Fisher's the
same way it reads Marten's. `SkipApplyErrors` now works: a poison event is quarantined and its shard
carries on, which `a_skipped_poison_event_is_quarantined_and_the_shard_carries_on` covers end to end
rather than only at the storage layer.

Three decisions worth not undoing:

- **No foreign key to `fi_events`** — deliberately the opposite of the tag tables. A dead letter has
  to survive the event being archived, compacted or cleaned away, or a cascade erases the evidence
  somebody came looking for.
- **The write is on its own connection**, outside the failing batch's transaction, which is about to
  roll back. Writing it inside would roll the record back with the failure it records.
- **It is an upsert.** The daemon retries the write in the background against a pre-assigned id.

That "no foreign key" choice is also why the cleaner has to delete them: nothing else ever would.

### Two bugs found while building the above

**[fisher#6](https://github.com/JasperFx/fisher/issues/6)** — `DeleteAllEventDataAsync` failed with
`FOREIGN KEY constraint failed` whenever DCB tag rows existed: tag tables have a real FK to
`fi_events(seq_id)` and were not being cleared. The suite never caught it because every fixture gets
a fresh database, so the clean always ran before any tag row existed. Fixed by deleting in a fixed
order, tags first.

**[fisher#7](https://github.com/JasperFx/fisher/issues/7)** — `WaitForNonStaleProjectionDataAsync`
translated only its `Task.Delay` cancellation into a `TimeoutException`. Its two reads take the same
token, so a timeout elapsing mid-query escaped as `OperationCanceledException` — the same condition
reported as two different exception types depending on timing alone. It surfaced as a roughly
1-in-8 flake on net9.0 under the full suite's load and would not reproduce in isolation, which is
exactly what the "run the suite more than once" convention exists to catch. The regression test uses
an already-elapsed timeout so the cancellation *must* come out of a read.

Both fixes were verified by reverting them: each new test fails without its fix.

## Flat-table projections — the one new feature 2.41.0 demanded

`FlatTableProjectionCompliance` is the only one of the four new suites Fisher could not pass by being
enrolled. It needs a real flat-table projection base, and it says so plainly: the shared partial
carries the table name, the projection name and every mapping, and each consumer supplies a small
partial with the constructor and the primary key column, because no single `base(...)` call satisfies
Marten, Polecat and Fisher. Fisher's half is three lines, in
`Compliance/ComplianceFlatTableProjection.Fisher.cs`.

`src/Fisher/Projections/Flattened/` is a port of Polecat's — the mapping API and the column-map shapes
are its. Four things are not, and each is a decision rather than a translation:

1. **One `insert … on conflict … do update` where Polecat emits a `MERGE`.** SQLite has had upsert
   syntax since 3.24, so matched and not-matched are two clauses of one statement, and a parameter
   appearing in both is bound once by name. **An unqualified column on the right of the update
   assignment is the pre-update row** — that is what makes `"a" = "a" + @p1` an increment, where
   `excluded."a"` would be what the insert branch would have written. Polecat spells it `target.[a]`.
2. **The table is created by the migration, not lazily on first write.** Registering the projection
   puts a `FlatTableFeatureSchema` into the store's feature set. Polecat issues a CREATE TABLE from
   inside its first apply, which works but routes around `AutoCreateSchemaObjects` — a store set to
   `AutoCreate.None` would still get DDL. `auto_create_none_leaves_the_table_alone` pins Fisher's.
3. **The physical name folds the store's logical schema in, resolved in `DocumentStore`'s
   constructor.** SQLite has no schemas, so the prefix *is* the isolation boundary between two logical
   stores in one file, and a flat table that kept its bare name would be silently shared by both. The
   projection's constructor cannot see the store and is usually registered in the same lambda that sets
   `DatabaseSchemaName`, in either order — so the fold waits until the options are final. The `fi_`
   family prefix is deliberately *not* applied: it marks a table Fisher owns the shape of, and a flat
   table's shape is the projection's. The rename needs `FlatTable : Table`, because
   `SchemaObjectBase.Identifier` has a protected setter and Weasel's `MoveToSchema` only changes the
   qualifier.
4. **Rebuild teardown is told the table name directly**, through `IPublishesTables`. `PublishedTypes()`
   is empty — a flat table's rows are not documents — so the mapped-type sweep in
   `TeardownExistingProjectionStateAsync` cannot see it, and without this a rebuild replays onto the
   rows the previous run left. The compliance suite catches exactly that, with a row whose events it
   archives so the replay cannot recreate it.

The Guid trap shows up here too, in the one place a flat table meets it: the primary key holds a stream
id, so it goes down through the lowercase-canonical conversion. Bound any other way, the second event
on a stream inserts a second row instead of updating the first —
`the_stream_id_key_is_stored_as_lowercase_canonical_text` is what would fail.

`MultiStreamProjection<TDoc, TId>`, by contrast, is one file that closes JasperFx's shared base over
Fisher's session pair, and all ten of its compliance tests passed on the first run — grouping,
`Identities`, `FanOut`, inline and async. The reason it was that cheap is that the document-storage
work already let a projection key on something other than the stream identity.

## Soft delete

The first item of "finish document storage", and the first feature since document storage landed that
no compliance suite asks for — the shared suites are event-store suites, so this one is pinned
entirely by `src/Fisher.Tests/Documents/soft_deleted_documents.cs` (18 tests). Three of them were
verified by reverting the thing they cover; see below.

Opting in has three spellings, all read once when the mapping is created: `[SoftDeleted]`,
implementing `JasperFx.Metadata.ISoftDeleted`, and `Schema.For<T>().SoftDeleted()`. The surface that
follows is Polecat's and Marten's — `HardDelete`, `DeleteWhere`, `HardDeleteWhere`,
`UndoDeleteWhere`, and `MaybeDeleted()` / `IsDeleted()` / `DeletedSince()` / `DeletedBefore()` on a
query — so soft-delete code ports between the stores unchanged. CLAUDE.md has the design; what is
worth carrying separately:

- **The one place this diverges from Polecat on purpose** is the `is_deleted = 0` guard on
  `DeleteWhere`. Polecat guards its by-id delete and not its criteria-based one, so re-deleting via a
  predicate moves `deleted_at` forward there. Fisher guards both, which makes "when was this deleted"
  mean the first deletion rather than the most recent call.
  `deleting_an_already_deleted_document_leaves_its_deletion_time_alone` plants an old timestamp
  before the second delete, because two deletes in the same millisecond would agree with or without
  the guard.
- **Undeleting is not a separate feature.** Storing a soft-deleted document brings it back, and that
  falls out of the upsert rather than being arranged: Weasel's soft-delete binders write the live
  values, and `do update set` assigns every column from `excluded.*`.
- **`ISoftDeleted`'s own members are populated on read**, but only where a read can see a deleted row
  at all. This was written up as a gap and closed by
  [fisher#11](https://github.com/JasperFx/fisher/issues/11): the interface now maps `Deleted` /
  `DeletedAt` onto the two columns, as it does `guid_version` and `last_modified` for `IVersioned`.
  Every ordinary load filters deleted rows out, so `Deleted` is observably true only through a query
  carrying `MaybeDeleted()` or `IsDeleted()`. The hazard fisher#11 named turned out to be real and is
  now pinned rather than avoided: Weasel's `DocumentSoftDeletedAtBinder` reads its column with
  `GetFieldValue<DateTimeOffset>`, which is the one place Fisher leans on Microsoft.Data.Sqlite's
  coercion instead of converting explicitly, and `metadata_column_coercions` is what fails by name if
  a provider upgrade changes it.
- **`DeletedSince` / `DeletedBefore` need none of fisher#1's `strftime` machinery.** `deleted_at` is
  `SqliteTimestamp`'s fixed-width UTC format, so text order is instant order — the same reason
  `fi_events.timestamp` sorts as text. A document's own `DateTimeOffset` member is whatever
  System.Text.Json wrote, which is why that one is the case that needed wrapping.
- The three reverts that were run: dropping the load SQL's `and is_deleted = 0` fails
  `a_deleted_document_is_invisible_to_load_and_load_many`; dropping the query layer's default filter
  fails three query tests; dropping the delete guard fails the deletion-time test above.

## Duplicated fields — fisher#2, closed, as generated columns

`Schema.For<T>().Duplicate(x => x.Name)` gives the member a column of its own and an index over it.
**The divergence from both siblings is that the column is a SQLite `VIRTUAL` generated column rather
than a written one**, which was the open question ROADMAP raised and is the reason the feature is
small: nothing writes it, so the write path, the positional `?` contract and the unit of work are all
untouched. It also cannot drift from `data`, and it needs no backfill — `duplicating_a_member_of_a_type_that_already_has_rows_needs_no_backfill`
adds the registration to a store whose rows predate it and reads the column straight back.

The tests worth knowing about, because two of them assert something SQLite decides rather than
something Fisher writes:

- **`the_planner_uses_the_index_for_a_duplicated_member` runs `EXPLAIN QUERY PLAN` over Fisher's own
  translation of the predicate.** Asserting on SQL text would only prove Fisher emitted a column
  name; this proves the planner reaches the index. `an_unduplicated_member_still_scans` is the
  contrast that keeps it honest.
- **`a_duplicated_timestamp_holds_the_normalised_form_and_orders_by_instant` is the fisher#1
  payoff.** The generated expression is the member's own `TypedLocator`, so a duplicated timestamp
  is `strftime(…)` — the column holds fixed-width UTC, sorts as text, and the index serves a range
  query. That was the specific cost fisher#1 introduced, and it is now indexable.

### The trap that nearly made this not work

**`pragma_table_info` does not list generated columns — only `pragma_table_xinfo` does.** Weasel's
delta detection uses the former, so a duplicated column reads as missing on every migration and the
patch re-adds it. Fisher runs a migration on the first write of each document type per process, so
the second one fails outright with `duplicate column name`. This is the normal path, not a corner.

Fisher carried a `DocumentTable.ConfigureQueryCommand` override for this, querying `table_xinfo`
instead. **It is gone**: [weasel#426](https://github.com/JasperFx/weasel/issues/426) shipped in
Weasel.Sqlite **9.24.0**, and the override was removed on the 9.25.0 bump.

Removing it was overdue rather than optional, which is the part worth keeping. The override and the
reader that consumes it are one contract, and 9.25.0 added a fifth statement (triggers) to the
metadata query while Fisher's copy still emitted four. That surfaced as
`ArgumentOutOfRangeException` from `readForeignKeysAsync` — a result-set misalignment naming neither
Fisher nor generated columns. A workaround kept past its fix does not sit harmless; it drifts from the
thing it was copied from, silently.

### `Schema.For<T>()` returns an expression now

`DocumentMappingExpression<T>`, not `DocumentMapping`, because `Duplicate(x => x.Name)` cannot infer
its document type from a lambda and the receiver has to carry it — the same reason Marten has one.
`.Mapping` is the way back to the mapping, and `SoftDeleted()`, `UseOptimisticConcurrency()`,
`MultiTenanted()` and `DocumentAlias()` are on the expression so ordinary configuration does not need
it. Existing call sites took `.Mapping`; there were seven.

## The LINQ layer

Ported from Polecat, which owns `Polecat.Linq.SqlGeneration` itself rather than taking it from
`Weasel.SqlServer` — so Fisher carrying its own is the mirror, and no upstream Weasel change is
needed. `Weasel.Sqlite` has no `SqlGeneration` namespace at all.

Committed:

1. **`Fisher.Linq.SqlGeneration`** — the where-fragment set. `Statement` is the one genuinely
   dialect-specific file; see below.
2. **`Fisher.Linq.Members`** — member locators over `json_extract`.
3. **`Fisher.Linq.Parsing`** — `WhereClauseParser`, `LinqQueryParser` and the method-call parsers.
4. **The provider** — `FisherQueryable<T>`, `FisherQueryProvider`, the async terminal operators, and
   `session.Query<T>()`.

**`session.Query<T>()` works.** Supported: `Where`, `OrderBy`/`OrderByDescending`/`ThenBy`/
`ThenByDescending`, `Take`, `Skip`, and the async terminals `ToListAsync`, `FirstAsync`/
`FirstOrDefaultAsync`, `SingleAsync`/`SingleOrDefaultAsync`, `CountAsync`/`LongCountAsync`,
`AnyAsync`. Anything else throws `BadLinqExpressionException` naming the operator.

`Joins`, `CursorPaging`, `SoftDeletes`, `GroupBySelectBuilder` and `SelectProjectionAnalyzer` remain
out of scope — they serve features Fisher does not have. So do `Select` projections and `GroupBy`;
`Statement` has no DISTINCT / GROUP BY / HAVING because nothing exercises them yet.

### The provider reuses the closed-shape storage rather than hand-writing SQL

`FisherQueryProvider.Build<T>` takes the column list from `ISelectClause.SelectFields()` and the
materializer from `ISelectClause.BuildSelector()`, both off the **query-only** storage flavour — the
seam CLAUDE.md notes was left in place for exactly this. That is what stops the query path's read
layout drifting away from `LoadAsync`'s. Predicates also go through `storage.FilterDocuments`, which
is a no-op today but is where a conjoined table's tenant filter lands; going around it is how a query
path silently stops honouring tenancy the moment tenancy arrives.

Two things worth knowing:

- **The provider is cached per session and uses the session's own connection**, which is why a query
  inside a unit of work sees writes that session already committed.
- **Counting a paged query wraps it as a subquery.** `Take(2).CountAsync()` must count the page, not
  the table. The subquery is modelled as a nested `Statement` rather than pre-rendered SQL so its
  parameters reach the same command builder. `counting_a_paged_query_counts_the_page` fails without
  it — verified by removing the wrap.
- **Synchronous enumeration throws.** There is no non-blocking way to serve `IEnumerator<T>` over an
  async read, and blocking inside `GetEnumerator` is how a library deadlocks a caller. Marten and
  Polecat refuse here too.

### Why the port is smaller than its source

`json_extract` does not behave like SQL Server's `JSON_VALUE`. Verified against SQLite 3.51 before
anything was built on it: it returns a JSON number as INTEGER, a float as REAL, a string as TEXT and
`true`/`false` as INTEGER 1/0. So `json_extract(data,'$.age') > 30` compares numerically with no
cast, and Polecat's whole `CAST`/`RETURNING` apparatus — `SqlTypeMap`, `BuildTypedLocator`,
`SupportsReturning`, the native-json-type switch — has no analogue. `TypedLocator` and `RawLocator`
are the same string.

### Paging is where the dialects actually diverge

`TOP(n)` and `OFFSET n ROWS FETCH NEXT m ROWS ONLY` collapse to `limit m offset n`. T-SQL needs an
ORDER BY before OFFSET and emits `ORDER BY (SELECT NULL)` as filler; SQLite does not, and inventing
one would impose a sort the caller never asked for. An offset with no limit must say `limit -1`
first — a bare `offset 2` is a parse error, verified.

### Dates — fisher#1, closed, and it did not need duplicated fields

Earlier handoffs said lifting this needed a normalised sortable duplicated column. It did not.
`TimestampMember.TypedLocator` is `strftime('%Y-%m-%dT%H:%M:%f', json_extract(...))`, which hands the
stored text to SQLite's own date parser: the trailing offset is folded into UTC and the result is
fixed-width to the millisecond, so it sorts as text. That is the same move Polecat makes with
`CAST(... AS datetimeoffset)` and Marten with `timestamptz`, spelled the way SQLite spells it.

Three decisions in it worth not relitigating:

- **Equality goes through the same normalisation as ordering**, not the exact serializer rendering it
  used before. Two spellings of one instant must not be equal for `>=` and unequal for `==`. The cost
  is that `==` discriminates only to the millisecond — `%f` has no sub-millisecond form — but
  `timestamptz` is microsecond precision, so the siblings truncate a `DateTimeOffset` too. This is
  closer to their behaviour, not further from it.
- **`DateOnly` and `TimeOnly` did not need it and did not get it.** A `DateOnly` is fixed-width
  `yyyy-MM-dd` with no offset and no fraction; a `TimeOnly`'s optional fraction is a strict suffix, so
  trimming shortens the string without changing which of two values compares smaller. They stay on
  `DateMember` and the bare locator.
- **A `DateTime` with `Kind.Unspecified` is not shifted.** STJ writes it with no offset and SQLite
  reads an offsetless string as already UTC, so converting the literal would move it off the values it
  is meant to match.

`querying_documents` pins it end to end with four documents whose *text* order and *instant* order
disagree at every position — that list is the test, and a locator that compared raw text would pass an
assertion built on the wrong one.

**`AllowsRangeComparison` survives**, because building this turned up a second unsortable member: a
string-stored enum. Under `EnumStorage.AsString` the stored value is the member's name, so
`x.Grade > Grade.Pass` and `OrderBy(x => x.Grade)` sorted alphabetically rather than by the enum's
declared order — quietly wrong, no signal. Both now refuse and name `EnumStorage` in the message.
Fisher's default is `AsInteger`, which orders correctly and is unaffected.

The per-row cost this introduced — `strftime` over `json_extract`, which no index could serve — is
what fisher#2 has now closed, and the prediction held: a **generated column** was the better shape
than a written one. `Duplicate(x => x.When)` declares a `VIRTUAL` column whose expression is this very
locator, so the duplication costs index space but not row space and cannot drift from `data`. See
"Duplicated fields" above.

This concerns documents only. The `fi_events` / `fi_streams` timestamp columns are
`SqliteTimestamp`'s fixed-width UTC format precisely so they *do* sort as text.

### String predicates use `instr`, not `LIKE`

The central decision in `Parsing/Methods`. Polecat translates `Contains`/`StartsWith`/`EndsWith` to
`LIKE` patterns; on SQLite that would be wrong twice, both verified against 3.51:

- **`LIKE` is case-insensitive for ASCII by default, while `=` is case-sensitive.** A LIKE-based
  `Contains("frodo")` matches `"Frodo"` on the very same data where `== "frodo"` does not — a query
  surface that contradicts itself, and not what .NET's ordinal `string.Contains` means.
- **`_` and `%` are `LIKE` wildcards**, so a literal needle containing either needs escaping.
  Polecat's `[_]` bracket escaping is T-SQL-only; SQLite needs an `ESCAPE` clause. This is the same
  trap CLAUDE.md records for the document cleaner. `instr` takes its needle literally.

So `Contains` is `instr(loc, ?) > 0`, `StartsWith` is `instr(loc, ?) = 1`, and `EndsWith` is
`substr(loc, -n) = ?` where `n` is the needle's length computed at translation time — the needle is a
constant, so this binds one parameter rather than two. An explicit `StringComparison` of
`OrdinalIgnoreCase` folds both sides with `lower()`. Empty-needle behaviour matches .NET: `instr`
returns 1 for an empty needle so `StartsWith("")` is true, and `EndsWith("")` is special-cased to
`1=1` because `substr(x, 0)` returns the whole string.

`x.Name.Length` uses SQLite's `length`, not SQL Server's `LEN` — `LEN` ignores trailing spaces and
`length` does not, which is what `string.Length` means.

### `Contains` over a collection has two bindings

`array.Contains(x)` binds to `MemoryExtensions.Contains(ReadOnlySpan<T>, T)` on modern .NET, not
`Enumerable.Contains` — so `EnumerableContains` matches on the *shape* of the call (a source plus a
document member) rather than on the declaring type. The span operand also cannot be evaluated by
compiling a lambda, because `ReadOnlySpan<T>` is a ref struct and cannot be returned as `object`;
`StripSpanConversion` unwraps back to the underlying array first. Three tests caught this.

### DCB tags

All 32 tag tests pass. The shape, and the parts that are SQLite-specific:

- **One `fi_event_tag_<suffix>` table per registered tag type**, composite primary key leading with
  `value` because a tag query filters on it. That key is also what makes tagging idempotent: both the
  append path and `AssignTagWhere` write `on conflict do nothing` rather than reading first.
- **Tags are written after the batch and inside its transaction.** A tag row is keyed by the `seq_id`
  SQLite assigns on insert, which Fisher only learns from the append's trailing sequence read-back —
  so there is nothing to write until the appends postprocess. Committing separately would leave an
  event visible but untagged, which a tag query cannot tell apart from never-tagged.
- **Queries use `seq_id in (select …)` subselects, not joins.** Joining several tag tables multiplies
  rows when one event carries two matching tags, and the caller expects each event once.
- **Ordering is by `seq_id`** — a tag query spans streams, so version is not a global order.
- **Guid tag values bind as lowercase canonical text.** The raw Guid writes a BLOB and
  Microsoft.Data.Sqlite's string form is uppercase; under the case-sensitive default collation either
  writes a row that can never be read back.

`AssignTagWhere` is a **client of the LINQ `WhereClauseParser`**, exactly as Marten builds it. The
only new piece was `EventMemberFactory`, an `IMemberResolver` resolving `IEvent` members to
`fi_events` columns instead of `json_extract` paths — which is why `IMemberResolver` is an interface.
All six of its compliance tests passed on the first run with no translator written for them.

One asymmetry worth knowing: **`IEvent.Timestamp` allows range comparison where a document's
`DateTimeOffset` member does not.** Same CLR type, different storage — `fi_events.timestamp` is
`SqliteTimestamp`'s fixed-width UTC format, chosen so a string comparison *is* an instant comparison.

### The DCB consistency check

`FetchForWritingByTags` records the highest sequence it saw; `SaveChangesAsync` re-runs the query
**inside its write transaction, before anything is written**, and throws `DcbConcurrencyException` if
anything matching has landed since. Both halves matter: checking after the write would be checking
against our own appends, and checking outside the transaction would prove nothing because
`BEGIN IMMEDIATE` is what holds the write lock.

A boundary over an *empty* result still enforces consistency — `LastSeenSequence` is 0, and any
matching event appearing later has a sequence above it. That is what makes a boundary usable as a
"this must not exist yet" assertion.

### A boundary aggregate needs no identity

An aggregate reached only through a tag boundary is keyed to no stream, so `[BoundaryAggregate]`
(`JasperFx.Events.Aggregation`) is an explicit opt-out of single-stream identity and
`AggregateIdentity.ResolveIdType` answers `typeof(string)` for one — the vestigial `TId` the source
generator already keys a marked type's evolver on. Before #135 Fisher required the `Id` anyway.

**Fisher was the first Critter Stack store to honour it.** #135 filed this as a Fisher-only divergence
because Polecat's DCB page documents the marker as the cross-stack answer — but Polecat's source never
mentioned it, and an identity-less boundary aggregate threw there too, out of `DocumentMapping`'s
constructor. Confirmed by running it against the Polecat tree, and filed as polecat#521, which shipped
in Polecat 5.21.0 a day later. So the marker now behaves the same on both; what Fisher aligned with was
the attribute's documented contract rather than a sibling.

**That gap is invisible from the empty-boundary path**, which is what made it late-breaking rather
than obvious: `FetchForWritingByTags` folds only when the query finds events, so the "this must not
exist yet" assertion above worked either way and the throw arrived on first real use. The shared suite
does not catch it either — every DCB aggregate in it happens to carry an identity, which is filed as
jasperfx#718. An unmarked
identity-less aggregate is still refused, and the message now names the boundary case rather than
sending its author after an `Id` their model has no use for.

### Batched queries exist for parity, not for speed

`IBatchedQuery` matches the siblings' shape — declared reads, tasks that do not complete until
`Execute`. **It buys Fisher essentially nothing in throughput, and that is understood rather than
unfinished.** In Marten and Polecat a batch collapses several network round trips; SQLite is
embedded, so there are none to collapse. It is carried so DCB code ports between Critter Stack stores
unchanged, and so Fisher can enroll in the shared batched-query tests with a real implementation
rather than a test-only shim.

The alternative was considered and rejected: `DcbTagQueryAndConsistencyCompliance` is a single class
with no supported-flag opt-out, so declining batching would have cost all 26 of its tests, not the 4
that touch a batch.

Implemented without statement coalescing on purpose. The one property that does hold is that the
reads run back to back on one connection with nothing interleaved, so a set of boundaries is
established against a coherent view.

### Conversions that fail silently

Every one of these returns *no rows* rather than an error, which is why they are pinned by tests that
run generated locators against genuinely stored documents:

- A bool binds as INTEGER 1/0, not the `"true"`/`"false"` strings `JSON_VALUE`'s nvarchar needs.
- A Guid binds as lowercase canonical text. The raw `Guid` writes a 16-byte BLOB; an uppercase string
  misses under the case-sensitive default collation.
- The JSON path uses the **serializer's** naming policy — `Name` is `$.name` under Fisher's camelCase
  default. An explicit `[JsonPropertyName]` wins verbatim.
- AsString enums are cased by the naming policy, since the serializer wires
  `JsonStringEnumConverter(PropertyNamingPolicy)`.

## Deliberate gaps, so you don't mistake them for bugs

Each of these is a decision with a reason, not an oversight:

> ⚠️ **This section is not the whole gap list, and the README no longer claims it is.** Everything
> below is a *decision*; there is a separate set of Marten features that are simply **absent** —
> a session logging seam, `MatchesSql`, `Stats(out QueryStatistics)`,
> `ToAsyncEnumerable()`, and child-collection LINQ only partly. They were missing from this section for
> a structural reason worth knowing: **Fisher's parity baseline was drawn against Polecat**
> (`polecat-gaps.md`), so a feature Marten has and Polecat does not never entered the tracking at all.
> The Marten-facing list lives in `docs/migration-guide.md` under "Marten features Fisher does not
> have" and is the one to keep current. Compiled queries are the one member of that set that *has* been
> decided, on a measurement — [fisher#195](https://github.com/JasperFx/fisher/issues/195).

- **Exclusive appends lock the file** (fisher#689, 2.0). `AppendExclusive`, `FetchForExclusiveWriting` and
  `WriteExclusivelyToAggregate` hold `BEGIN IMMEDIATE` from the fetch to the commit, so a competing writer waits as
  on the siblings. SQLite has no row lock, so it is the whole file's lock: every other writer waits while a caller
  holds the session. They were the optimistic methods until then.
- **Hi-Lo gaps are expected, not a bug.** A process that stops mid-allocation abandons the rest of
  its `MaxLo` range, and `SetFloor` rounds up to a whole page. Both match Marten and Polecat.
- **The LINQ surface refuses rather than falling back to client-side evaluation**, which is the
  invariant, not the size of the surface — that has grown a long way past filtering, ordering and
  paging (`Select` and `Distinct` in #23, `GroupBy` and `HAVING` in #24, joins in #25, the aggregates
  in #22 and #54, both pagings in #27, chained joins in #55, `Include` in #204). What is still refused
  is refused *by name*, with the alternative: everything listed under the join and projection sections
  above, and the combinations `Include` cannot answer — a projected, grouped or joined row is not a
  document, and neither is a count.
- **No ordering or range comparison on a string-stored enum.** See the LINQ section — the stored form
  is the member's name, so it sorts alphabetically rather than by declared order. Timestamps used to
  be on this list and no longer are (fisher#1).
- **No message bus.** The side-effect seam is real and both commit paths bracket their transaction,
  but the default `NulloMessageOutbox` drops every message, so nothing in the box delivers one —
  [fisher#8](https://github.com/JasperFx/fisher/issues/8). That is the sibling behaviour, not a stub.
- **Event rewriting does not reach anything derived from the events.** All of it is built —
  `OverwriteEvent` / `CompletelyReplaceEvent`, masking (fisher#9) and stream compacting (fisher#10) —
  and all of it shares one hazard, which is a documented property rather than a gap: the daemon's
  high-water mark is a sequence and a rewrite does not move it, so an async projection that has
  already passed the event keeps what it derived from the old body until it is rebuilt. Marten is the
  same. This is why masking is a data-at-rest operation rather than a correction, and why compacting
  is one-way.
- **A composite projection's stages cannot read each other's writes**, which is the one thing about
  composites that reads like a gap and is not. Composite projections themselves shipped (#19): several
  projections as ordered stages under one shard, rebuilt together in one pass. What a stage boundary
  does *not* buy is a later stage seeing an earlier one's rows through `LoadAsync` — the whole composite
  commits as one batch, so nothing an earlier stage queued is in the database yet. JasperFx's mechanism
  for sharing across stages is the aggregate cache, which aggregation projections participate in and a
  bare `IProjection` does not. Composites are also always asynchronous, deliberately: a stage boundary
  only means something inside a daemon batch.
- **Nothing on `IEventStoreOperations` is partial any more.** Natural keys were the last of it (#40);
  bulk insert and strong-typed ids came off this line earlier (#36, #53, #14).
- **`dotnet_type` is the one metadata column with nowhere to go.** Every other one is projectable onto
  a document member (fisher#11, widened by fisher#29); Weasel's `DocumentDotNetTypeBinder` takes no
  member where every other binder does, so `DocumentMetadata` omits it rather than offering a mapping
  that would silently do nothing. That is an upstream gap, not a Fisher decision — and
  `MetadataForAsync` reads the column regardless, so the value is reachable even though no member can
  hold it.
- **Tenants can be deprovisioned but never deleted**, which is the one deliberate limit left in the
  tenancy story rather than a stage it stops at. **`Advanced.DeleteAllTenantDataAsync` is not a
  softening of that** (fisher#173): wiping a tenant's *rows* destroys nothing a file restore would be
  needed to recover, and under database-per-tenant it clears the tenant's file and keeps it. Removing
  the file stays the operator's act. Both styles ship: conjoined (one file sliced by a
  tenant id column, pinned cross-store by `ConjoinedEventTenancyCompliance`), database-per-tenant
  (#47), and tenants that appear, suspend and resume at runtime (#58) — with the daemon routed per
  database, which is what fisher#57 made those `IEventDatabase` parameters carry. Deleting a tenant
  here would mean deleting a *file*: the cheapest deprovisioning of any Critter Stack store and the
  most irreversible, and Fisher cannot know whether that file is backed up. So the API suspends or
  forgets and an operator removes the file themselves. `DisabledTenantException` is distinct from
  `UnknownTenantException` because "switched off" and "never heard of it" are different operational
  situations. **The tenant registry (#213) did not soften it either** — see below.

## The tenant registry, and what adopting Weasel's lift cost

fisher#213 added the fourth tenant source: `MultiTenantedDatabasesInRegistry(...)`, Marten's
master-table tenancy over the runtime **Weasel 9.31.0 lifted out of Marten and Polecat** (weasel#567).
Three things are worth knowing before touching it.

**The lift was adopted, not reimplemented, and the seam fit with nothing adapted.**
`MasterTableTenancyBase<TDatabase, TDataSource>` requires `TDataSource : DbDataSource` and
`Weasel.Sqlite.SqliteDataSource` is one, so the control-table contract, the cache, provisioning-once,
the seed list and the whole `IDynamicTenantSource<string>` lifecycle come from Weasel. What Fisher
wrote is an `IMasterTenantTableDialect` and one adapter — and the store-agnostic admin surface
(`IDynamicTenantSource<string>`, `IMasterTableMultiTenancy`), which Fisher had no equivalent of, comes
free with it.

**The base is closed over `TenantRegistration`, not `FisherDatabase`.** That is the decision the whole
node turns on. The base's own remarks say all it does with a `TDatabase` is cache it, hand it back and
dispose it — so closing it over the *row* makes its cache the synchronous snapshot
`ITenantSource.TryFind` needs, and the source plugs into `DynamicTenancy` unchanged: the first-use
migration, the daemon's tenant poller, `ForgetTenantAsync`, the cleaner, the CLI database source and
`DisabledTenantException` all keep working. Closing it over `FisherDatabase` would have put a second
database cache beside `DynamicTenancy`'s — two data sources and two pools per tenant — and forced
`DatabaseFor` to resolve asynchronously, which is Marten's `GetAwaiter().GetResult()` and the one
thing this node must not copy.

**The deletion stance needed no guard, and that is the pleasant finding.** The lifted base's
`DeleteDatabaseRecordAsync` already says the tenant's own database is left completely alone, so
Fisher's rule and Weasel's agree: suspend flips a flag, forget deletes the *row*, the `.db` file stays
where an operator can archive it. `tenant_registry.the_source_offers_no_way_to_delete_a_tenants_database`
pins the absence by reflection, because "we do not delete" is exactly the rule a later convenience
method breaks silently.

**What the registry did make sharp is `ITenantSource.OnTenantRevoked`**, and it is a behaviour change
to the *existing* sources rather than only to the new one. `DynamicTenancy` caches a `FisherDatabase`
per tenant, so suspending a tenant the store had already resolved used to do nothing — the old
`runtime_tenants` test said so in a comment and opened a fresh store to observe the refusal. Tolerable
for a directory convention edited by hand; wrong for a control table, whose point is runtime effect.
The member is default-implemented so `ITenantSource` stays implementable outside this repo, and it is
a callback rather than a re-check on `DatabaseFor` because `TryFind` is on the session-open hot path.
- **No hot-cold daemon coordination**, and `AddAsyncDaemon(DaemonMode.HotCold)` refuses rather than
  quietly running Solo. Failover means several nodes competing for a leadership lease through the
  database, and a Fisher store is a file SQLite does not make safe to share across nodes.

## Traps that have already cost real time

The full list is in CLAUDE.md. The two most expensive, both of which produced *silently wrong*
behaviour rather than an error:

1. **A `Guid` bound as a TEXT parameter is written UPPERCASE** by Microsoft.Data.Sqlite, while
   `SqliteStorageDialect<T>.ToDatabaseValue` writes lowercase. SQLite's default collation is
   case-sensitive, so mixing them writes rows that can never be read back — every document load
   returned null, and only for Guid-identified types. `SqliteGuidIdentification` exists solely for
   this. The failure mode is nasty: delete tests and "unknown id returns null" tests pass throughout,
   because they assert absence.
2. **`SqliteConnection.ClearAllPools()` is process-wide** and xUnit runs collections in parallel, so
   one test's cleanup disposes connections another test is using. Presents as a rare flake
   (`ObjectDisposedException: SQLitePCL.sqlite3`). `TemporaryDatabase` clears only its own pool.

## Conventions worth not relearning

- Test files and classes are `snake_case`. Pass `TestContext.Current.CancellationToken`.
- MTP extension packages stay on the **1.x** line — xunit.v3 3.2.2 is built against
  Microsoft.Testing.Platform 1.x and 2.x dies at startup.
- CI runs the test executable directly; `dotnet test` cannot emit TRX under MTP.
- Conventional `Apply`/`Create` dispatch is emitted by JasperFx's **source generator**, keyed on
  `(aggregate, id type)`, with no runtime fallback. An aggregate with no `Id` gets no dispatcher.
- Run the full suite on both TFMs before committing, and more than once — two of the bugs above only
  appeared intermittently or on one TFM.
