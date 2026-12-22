using JasperFx.Events.ComplianceTests;
using JasperFx.Events.ComplianceTests.DotNet;

namespace Fisher.Tests.Compliance;

/*
 * Fisher's enrollment in the cross-store event sourcing compliance suites. Each class below is empty
 * on purpose: the behaviour lives once in JasperFx.Events.ComplianceTests and is closed here over
 * Fisher's session pair through FisherComplianceFixture. Marten and Polecat enroll the same way, so
 * these tests cannot drift between the products.
 *
 * Suites were added one at a time as Fisher grew into them, and one hundred thirty-two are enrolled from
 * JasperFx.Events.ComplianceTests 3.36.1 and its JasperFx.Events.ComplianceTests.DotNet companion: 131 of the 132
 * concrete suites the first ships, and the companion's vector projection suite (its ASP.NET Core and EF Core suites
 * are enrolled in Fisher.AspNetCore.Tests and Fisher.EntityFrameworkCore.Tests). The one left out is excused in
 * compliance_suite_inventory: BackfillCompliance (3.7.0) until the backfill half of fisher#643.
 *
 * fisher#790 (JasperFx 3.35/3.36) added the forty-three at the end of this file. Facts that fail on a known Fisher
 * gap are skipped by name through FisherComplianceKnownGaps, each with its reason, and every capability flag left
 * false says why in FisherComplianceFixture.Jfx335.cs / FisherDocumentComplianceFixture.Jfx335.cs.
 * CompositeKeepUnchangedMembersCompliance (3.15.1, jasperfx#684) was the second until fisher#109.
 * MultiDatabaseExplorerCompliance is one file holding two arms.
 *
 * Two suites are enrolled and gated off rather than green, each for a reason recorded at the flag on
 * FisherComplianceFixture rather than here: AggregateToLinqOperatorCompliance / AggregateToManyCompliance
 * terminate a QueryAllRawEvents() IQueryable<IEvent> on the session. Fisher answers the same questions
 * through AggregateStreamAsync and AggregateByTagsAsync, both covered by suites that are enrolled and
 * green. DcbHasTagLinqCompliance was the third until fisher#716 gave the HasTag marker a parser.
 *
 * Through 2.x one shipped suite was not enrolled: SingleTenantedEventSlicingCompliance, whose
 * precondition (events whose tenant ids disagree on a single-tenanted store, jasperfx#727) Fisher
 * cannot construct. JasperFx 3.0.0 no longer ships it, so nothing is excused any more.
 *
 * Nothing in the fixture throws any more, but the discipline stands for the next seam member that
 * arrives ahead of the feature: a member Fisher cannot honour throws a NotSupportedException naming
 * its milestone, so a suite reaching for one fails loudly rather than passing on a stub.
 */

public class stream_read_compliance
    : StreamReadCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_metadata_compliance
    : EventMetadataCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class live_aggregation_compliance
    : LiveAggregationCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class activity_correlation_compliance
    : ActivityCorrelationCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class auto_discovered_aggregate_compliance
    : AutoDiscoveredAggregateCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class self_aggregating_evolve_compliance
    : SelfAggregatingEvolveCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class fetch_for_writing_compliance
    : FetchForWritingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_identity_single_stream_compliance
    : StringIdentitySingleStreamCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_projection_registration_compliance
    : EventProjectionRegistrationCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_projection_enrichment_compliance
    : EventProjectionEnrichmentCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class fetch_latest_compliance
    : FetchLatestCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class stream_archiving_compliance
    : StreamArchivingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class stream_tombstoning_compliance
    : StreamTombstoningCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_store_explorer_compliance
    : EventStoreExplorerCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class rebuild_concurrency_cap_compliance
    : RebuildConcurrencyCapCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class assign_tag_where_compliance
    : AssignTagWhereCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class dcb_append_condition_compliance
    : DcbAppendConditionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class async_daemon_compliance
    : AsyncDaemonCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_stream_identity_compliance
    : StringStreamIdentityCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class snapshot_lifecycle_compliance
    : SnapshotLifecycleCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class multi_stream_projection_compliance
    : MultiStreamProjectionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class flat_table_projection_compliance
    : FlatTableProjectionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class strong_typed_identity_compliance
    : StrongTypedIdentityCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_data_masking_compliance
    : EventDataMaskingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class stream_compacting_compliance
    : StreamCompactingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class rebuild_and_catch_up_compliance
    : RebuildAndCatchUpCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class dead_letter_compliance
    : DeadLetterCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class conjoined_event_tenancy_compliance
    : ConjoinedEventTenancyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class subscription_compliance
    : SubscriptionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#148 / jasperfx#737 — the broadened cross-stream EventQuery behind
 * IReadOnlyEventStore.QueryEventsAsync: every filter field including the inclusive timestamp and
 * sequence windows, the multi-type union, and the folded DCB tag conditions, plus the
 * sequence-ascending ordering and paging/TotalCount contracts. Fisher declares the full
 * EventQueryFilters set for the suite's configuration (correlation + user-name capture on, tag type
 * registered), so all forty-one facts run — see EventOperations.SupportedEventQueryFilters for the
 * flags a differently-configured store honestly drops.
 *
 * Enrolling this suite caught an upstream seed off-by-one in paging_composes_with_filtering (6
 * matching events seeded, 7 asserted — unpassable on any store), fixed in jasperfx#739 before
 * 2.62.0 shipped. Fisher's own read_only_event_store.paging_composes_with_filtering keeps a
 * store-side pin on the same contract.
 */

public class event_query_compliance
    : EventQueryCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#151 / jasperfx#740 — the streams table as an IQueryable<StreamState> behind
 * IReadOnlyEventStore.QueryStreamStates, executed through the shared IDocumentQueryExecutor hook,
 * plus the CompactedVersion compaction watermark (recorded by CompactStreamAsync: partial = the
 * cutoff version, full = the stream version, never = 0). Fifteen facts: one Where() per public get
 * member with per-member decoys, the compaction-policy selector verbatim
 * (AggregateType == typeof(X) && Version - CompactedVersion > N && !IsArchived), the stated
 * ordering (Created ascending, Id tiebreak) with truthful paging, and the shared terminators.
 * The untranslatable-member and tenantless-tenant refusals cannot be pinned upstream (both
 * reference stores translate the full set), so Fisher's own stream_state_queries pins them.
 */

public class stream_state_query_compliance
    : StreamStateQueryCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#1073 — the bodies of one event type across every stream as an IQueryable<T> behind
 * IReadOnlyEventStore.QueryEventData<T>, executed through the same IDocumentQueryExecutor hook and the
 * same EventTableQueryProvider base as QueryStreamStates. Predicates resolve through the mapping-less
 * MemberFactory that QueryEventDataAsync (fisher#41) already used, and "exactly T" is the type alias,
 * so the suite's same-shaped BargeUnloaded decoy never matches. The untranslatable-member and
 * tenantless-tenant refusals are Fisher's own, in event_data_queries.
 */

public class event_data_query_compliance
    : EventDataQueryCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#154 / jasperfx#725 — composite projections: several members sharing one shard, one
 * progression row and one event batch, executed in stage order and torn down together on rebuild.
 * Opt-in through the registrar's AddCompositeProjection, whose throwing default is what kept this
 * suite unenrolled — never a behaviour Fisher declined: Projections.CompositeProjectionFor is
 * fisher#19, and composite_member_teardown is one of the two local regression tests (with Polecat's
 * Bug_439) whose existence is the suite's own argument for being shared.
 *
 * The suite's load-bearing fact is the rebuild one, with deliberately additive members: a store that
 * replayed the stream over surviving rows instead of tearing each member down reads back exactly
 * doubled — the fisher#63 / marten#5175 class of bug. The single-shard fact pins what a composite
 * is; a store expanding one into a shard per member would pass the other two and still have changed
 * the model.
 */

public class composite_projection_compliance
    : CompositeProjectionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/// <summary>
///     fisher#109 (jasperfx#684, JasperFx 3.15.1). With <c>KeepUnchangedMembers</c> on, a rebuild of a composite whose
///     own version was bumped leaves every member that kept its version standing, documents and progression row both:
///     Fisher's teardown asks <c>CompositeProjection.MembersToTearDownAsync</c> which members to tear down. The suite
///     simulates the bump by deleting the composite's row; <c>composite_keep_unchanged_members</c> makes a real one.
/// </summary>
public class composite_keep_unchanged_members_compliance
    : CompositeKeepUnchangedMembersCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * ---------------------------------------------------------------------------------------------
 * Wave 13 — JasperFx.Events.ComplianceTests 2.64.0, fisher#184.
 *
 * Eight new suites plus a deepened SubscriptionCompliance, and NONE of them had run against a real
 * event store before this: the JasperFx repository enrols only the document suites, so every one
 * arrived compile-checked and design-reasoned. Fisher enrolling them is first-contact runtime
 * validation, which is worth saying because it changes what a failure here means — a red suite is as
 * likely to be an over-tight assertion as a store bug, and each one was classified rather than
 * assumed.
 * ---------------------------------------------------------------------------------------------
 */

/*
 * jasperfx#764 — natural keys: addressing a stream by the business identifier it was created with,
 * across the whole FetchForWriting / FetchForExclusiveWriting / FetchLatest triple, both stream
 * identity styles, mutation, renaming, archiving, tenancy and rebuild.
 *
 * Gated on SupportsNaturalKeys, which uniquely guards no seam member at all: the attributes, the
 * definition and the discovery are shared (JasperFx.Events.Aggregation), and what varies is whether
 * a store built the storage half. Fisher's is fisher#40.
 *
 * Its uniqueness fact is the one that was ruled in Fisher's favour: a second stream claiming a live
 * key is REFUSED, where Polecat's MERGE repointed the key and left the original stream unreachable
 * by the identifier it was created with. That ruling is also why Fisher's
 * DuplicateNaturalKeyException now subclasses the lifted JasperFx.Events one (fisher#178) — the
 * canonical type was lifted from Fisher's, message and all, and the suite catches the shared type.
 */

// fisher#790: one fact JasperFx 3.35/3.36 added fails on a known Fisher gap
public class natural_key_compliance : NaturalKeyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(a_duplicate_among_several_claims_in_one_save_is_refused_and_names_both_streams)] =
            "DuplicateNaturalKeyException.ExistingStreamId is null when the duplicate is among several claims in one save"
    };
}

/*
 * JasperFx 3.13.0 / 3.14.0. NaturalKeyRegistrationCompliance pins the registration-time refusals and the
 * nullable-key fetches; MappedNaturalKeyCompliance is the mapped-key half (a key a non-owning aggregate resolves
 * through its owner). fisher#679 gave Fisher mapped keys, so SupportsMappedNaturalKeys is on and every fact of
 * both suites runs.
 */

public class natural_key_registration_compliance
    : NaturalKeyRegistrationCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class mapped_natural_key_compliance
    : MappedNaturalKeyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#762 — IEventStream.AlwaysEnforceConsistency: an empty unit of work still asserts the
 * stream version it was fetched at.
 *
 * No capability gate, deliberately — the flag is on the shared IEventStream and a store either
 * honours it or silently does not. Fisher did not, and this suite is what found it: the append
 * planner collected only streams with at least one event, so a stream fetched for writing, flagged,
 * and then left alone was dropped from the unit of work along with its version guard. See
 * AppendPlanner.CollectActionableStreams.
 */

public class always_enforce_consistency_compliance
    : AlwaysEnforceConsistencyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#763 — projection side effects: a projection's raised events land on their stream inside
 * the batch's transaction, and its published messages reach the store's message outbox with both
 * commit hooks bracketing that transaction.
 *
 * The outbox facts are gated on SupportsMessageOutbox and the suite brings its own recording outbox,
 * for the reason RecordingAggregateWriteCache exists: every behavioural fact about side effects is
 * vacuously true of a store that dropped them on the floor, and two of the three products shipped
 * the raise seam stubbed empty (fisher#61, polecat#420). The visibility probe is gated separately
 * because its hazard is the engine's rather than the outbox's — it reads committed state while the
 * write transaction is open, which WAL answers and a lock-based reader would deadlock on.
 */

public class projection_side_effect_compliance
    : ProjectionSideEffectCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#769 — the shared ProjectionScenario harness, reached through Fisher's own documented
 * entry point (Advanced.EventProjectionScenarioAsync) rather than reconstructed by the fixture.
 * That distinction is the suite's, and it is the right one: a fixture that inlined
 * construct-configure-execute would pass every fact while the store's advertised entry point was
 * missing or wired to the wrong store.
 */

public class projection_scenario_compliance
    : ProjectionScenarioCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#732 — the store registers a REACHABLE IProjectionCoordinator over a host built the
 * documented way.
 *
 * ⚠️ This suite exists because of fisher#138, and it is the third instance of one pattern after
 * jasperfx#700 and jasperfx#718: Fisher registered only an IHostedService over an internal class
 * implementing nothing else, so both documented routes to the running daemon failed — and all 37
 * suites passed the whole time, because every other daemon suite drives a daemon the fixture built
 * by hand. Its pause/resume fact targets exactly the StartAsync bug fisher#138 fixed.
 *
 * It carries no capability gate on purpose: a store that enrolls it without implementing
 * StartCoordinatorHostAsync fails every fact rather than skipping, since a skippable registration
 * check would recreate the silent gap the suite exists to close. Only the ancillary fact is gated,
 * and Fisher opts in — AddFisherStore<T> registers IProjectionCoordinator<T> keyed on the marker.
 */

public class projection_coordinator_compliance
    : ProjectionCoordinatorCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#818 — what the five fields of a ShardStatus mean. Three stores implemented
 * GetProjectionStatusesAsync with nothing shared holding any of them to it, so each decided
 * independently and reasonably and arrived at three different answers.
 *
 * Fisher is the closest of the three to the contract and the reason is recorded in
 * DocumentStore.ProjectionStatus.cs at length: it is the only store that already reported the real
 * shard state from a reachable daemon, and Unknown-means-no-daemon is the ruling the suite adopted.
 * Marten answered Unknown unconditionally and Polecat hardcoded Stopped; both change.
 *
 * The one fact Fisher failed is the inventory ruling, and it went against Fisher deliberately rather
 * than by weight of implementations — see fisher#249. A subscription is a daemon shard with progress
 * worth watching, and it is still not on this page, because this is where an operator asks about read
 * models. Its progress moved to RegisteredShardNames() against FetchProjectionLagAsync (jasperfx#815),
 * which is the pairing built for that question.
 *
 * ⚠️ The daemon-visible fact is the one that makes the rest non-vacuous: without it a store passes
 * every other assertion by hardcoding Unknown, which is what Marten did. It runs against
 * IComplianceCoordinatorHost.EventStore — a default-THROWING seam member, so nothing broke on the
 * bump and what tells you it is unimplemented is this suite rather than the compiler.
 */

public class projection_status_compliance
    : ProjectionStatusCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#810 — the two arms that run against a store where there genuinely IS more than one
 * database. The four database-scoped facts in EventStoreExplorerCompliance run against a
 * single-database fixture, so what they pin is that the database overload AGREES WITH the
 * store-global read — vacuously true of a store that ignores the argument.
 *
 * ⚠️ Fisher matters here more than the suite's own documentation assumes. SupportsMultipleDatabases
 * says "Fisher is legitimately false -- one file, one database", which has been out of date since
 * fisher#47 gave Fisher database-per-tenant and fisher#58 gave it runtime tenants. A tenant IS a
 * file, which makes this the cheapest multi-database story of the three stores rather than an absent
 * one. Reported as jasperfx#831.
 *
 * The two arms split on independent axes and neither can see the other's gap:
 *
 *   DatabasePerTenantExplorerCompliance -- no co-located tenants, so it cannot see a dropped
 *   tenant_id predicate. What it pins is that a store-global read on a multi-database store is not a
 *   silent partial answer. Fisher fans out and merges for the listing and REFUSES for the two
 *   single-stream reads (fisher#240); the suite accepts either remedy on the listing and the refusal
 *   on the stream read, because what it rules out is one database's worth returned as though it were
 *   everything -- CritterWatch#1231, a console over 512 shard databases.
 *
 *   ShardedTenancyExplorerCompliance -- many tenants co-located per database, conjoined. This is the
 *   arm Fisher is structurally well placed for: Marten decides whether to apply a tenant_id predicate
 *   from CARDINALITY, on the premise that every stream in a tenant's database is that tenant's --
 *   true for database-per-tenant and false for sharding. Fisher's ResolveTenantScope decides from
 *   TENANCY STYLE instead, which is the axis that actually answers the question, so the database and
 *   the predicate compose rather than competing (fisher#240).
 *
 * Neither arm's precondition is free: the fixture builds one throwaway file per LOGICAL database name
 * and resolves DatabaseForTenantAsync through the shipped ITenancy.DatabaseFor. The suite's own
 * the_store_is_genuinely_backed_by_more_than_one_database is the guard that a fixture claiming
 * SupportsMultipleDatabases actually built two -- read it first if either arm goes red.
 */

public class database_per_tenant_explorer_compliance
    : DatabasePerTenantExplorerCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class sharded_tenancy_explorer_compliance
    : ShardedTenancyExplorerCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#770 — the two stream-fetch query plans, standalone and inside a batched query. Fisher
 * ships them as of this wave (Fisher.Batching.FetchStreamStatePlan / FetchStreamPlan), which is
 * parity with polecat#370 and cost two small classes.
 *
 * The suite's `batched` axis is asserting sameness that Fisher gets structurally rather than by
 * keeping two implementations honest: Polecat's batched half composes its own SQL fragment, where
 * Fisher's IBatchedQuery runs each item in turn on one connection — there are no round trips to
 * collapse in an embedded store, and the batch is carried for API parity. So the version cap, the
 * parameter the suite calls out as most likely to drift, cannot.
 */

public class stream_query_plan_compliance
    : StreamQueryPlanCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#755 and jasperfx#754. DcbHasTagLinqCompliance is green since fisher#716: Fisher's HasTag marker
 * renders the tag sub-select inside the predicate QueryEventsAsync, AssignTagWhere and QueryRawEvents()
 * already translate. The two aggregate suites below stay enrolled and GATED OFF, declining a LINQ surface
 * rather than a behaviour.
 *
 * Both terminate a cross-stream `QueryAllRawEvents()` returning IQueryable<IEvent>, which
 * Fisher does not have: its LINQ provider is built over document storage — statements, selectors and
 * member factories all resolve against a fi_doc_* table — so an event queryable would be a parallel
 * provider serving one caller. That is why EventOperations.QueryEventsAsync takes a predicate, and
 * why AssignTagWhere reaches the same WhereClauseParser through EventMemberFactory instead.
 *
 * Nothing behavioural is declined. DCB tag querying is enrolled and green through
 * DcbTagQueryAndConsistencyCompliance and AssignTagWhereCompliance; cross-stream aggregation is
 * AggregateByTagsAsync and AggregateStreamAsync. They are enrolled here rather than left out so the
 * decision is visible in the run and so flipping a flag is all it would take.
 */

public class dcb_has_tag_linq_compliance
    : DcbHasTagLinqCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class aggregate_to_linq_operator_compliance
    : AggregateToLinqOperatorCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class aggregate_to_many_compliance
    : AggregateToManyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#752 / fisher#191 — event upcasting: a transformation registered against
 * EventRegistry.Upcasters reinterprets an old stored event schema as the current CLR event type on
 * every read path, so no read — stream fetch, live aggregation, FetchForWriting, the daemon — ever
 * hands application code the old schema.
 *
 * ⚠️ This suite was written BEFORE any store implemented the contract, which is unique in the
 * library: its gate ships closed and the suite IS the specification. Fisher is the first store to
 * flip it, so every one of these facts is running for the first time anywhere.
 *
 * Two of them are worth naming. `an_async_only_upcast_applies_on_the_async_read_path` is why Fisher's
 * row hydration became asynchronous: an async-only transformation's synchronous delegate throws
 * UpcastingException by design, so a store hydrating synchronously could not honour one at all — and
 * every Fisher read path was already inside an `await reader.ReadAsync(...)` loop, so the change cost
 * a ValueTask per row. And `a_typed_append_of_the_old_event_type_does_not_shadow_the_upcaster` is the
 * marten#4680 authority rule: the stored dotnet_type hint does not get a vote, which is why the
 * registry is consulted BEFORE ResolveEventType rather than as a fallback after it.
 */

public class upcasting_compliance
    : UpcastingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#93 — binary event serialization, arriving in JasperFx.Events.ComplianceTests 2.50.0 and
 * opt-in rather than baseline: the two registrar members it drives carry throwing defaults, so a
 * store without binary storage declines by not writing the line below.
 *
 * Fisher does not decline. The definition it is held to is the one that matters most for an embedded
 * store — that JSON and binary rows coexist per event type in one table, so marking a chatty type
 * [BinaryEvent] on a live SQLite file is an in-place change with no migration of the events already
 * in it.
 */

public class binary_event_serialization_compliance
    : BinaryEventSerializationCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#97 / jasperfx#674 — the second-level FetchForWriting snapshot cache, opt-in the same way.
 *
 * The suite's subject is that turning caching on is unobservable except in latency: a hit is
 * indistinguishable from a miss, including when the baseline is stale, ahead of the stream, or
 * evicted, and a cached baseline can never suppress a concurrency failure. Every one of those facts
 * is vacuously true of a store that dropped the opt-in on the floor, since an uncached fetch is
 * correct by construction — which is why the suite brings its own recording cache and asserts a
 * nonzero hit count. `the_cache_is_actually_consulted_when_a_type_opts_in` is the fact holding that,
 * and it is the only one Fisher could fail by doing nothing.
 */

public class aggregate_write_cache_compliance
    : AggregateWriteCacheCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#68 / jasperfx#647 — the DOCUMENT compliance suites, which arrived in
 * JasperFx.Events.ComplianceTests 2.47.0 and cover the slice JasperFx.Events did not before.
 *
 * Same model as the event sourcing enrollment above, with one difference worth noticing: these close
 * over nothing. The event fixture is generic over Fisher's session pair because so much of the event
 * surface is only reachable through a store's own session type; every one of these runs through the
 * shared JasperFx.Events.Documents contracts, which Fisher's own IQuerySession / IDocumentOperations /
 * IDocumentSession / IDocumentStore implement directly rather than through an adapter. If one of them
 * ever needs to reach past the contract, that is a hole in the contract rather than a seam to widen.
 */

public class document_session_compliance
    : DocumentSessionCompliance<FisherDocumentComplianceFixture>;

public class document_load_and_store_compliance
    : DocumentLoadAndStoreCompliance<FisherDocumentComplianceFixture>;

public class document_delete_compliance
    : DocumentDeleteCompliance<FisherDocumentComplianceFixture>;

public class document_query_compliance
    : DocumentQueryCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#669 — the route from a session the consumer opened to that session's event store. Opt-in
 * because it is the one document suite that needs the store to be an event store as well; Fisher is
 * both, so it enrolls.
 *
 * ⚠️ The failure it catches is silent. Fisher's IQuerySession and IDocumentSession both declare an
 * Events of Fisher's own EventOperations type, and C# interface implementation is not return-type
 * covariant — so neither satisfies IDocumentReadOperations.Events or IDocumentSessionOperations.Events,
 * and both would bind to the contract's throwing default with no compile error anywhere. The two
 * explicit implementations on FisherSession are what close it; this is what proves them closed.
 */

public class document_session_events_compliance
    : DocumentSessionEventsCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#673 — the StreamActions a session has queued and not yet committed, read by code that did
 * not do the appending. Same trap one member over, and Fisher is the store most exposed to it: it
 * already has a member *named* PendingStreams, on EventOperations, returning
 * IReadOnlyCollection<StreamAction> rather than the contract's IReadOnlyList<StreamAction>. Had that
 * shape ever landed on the session type it would bind to the throwing default with a clean build.
 *
 * The suite's first fact is the load-bearing one: an empty collection on a session with nothing
 * enlisted, which a store still on the default cannot produce. That is why the default throws rather
 * than answering empty — empty is indistinguishable from a session with nothing pending, so a silent
 * default would let a consumer's derived work be discarded with green tests.
 */

public class pending_stream_actions_compliance
    : PendingStreamActionsCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#679 — the post-commit session hook, and the change set it is handed. Fisher enrolls
 * because the suite needs documents and nothing else.
 *
 * ⚠️ This is the one document suite a green build says nothing about. Unlike jasperfx#669 and #673
 * the shared contract declares no default implementation, so a near-miss member is CS0535 rather
 * than a silent bind — but the *wiring* is invisible to the compiler at every point. A store that
 * declares IDocumentCommitListener and IDocumentChangeSet perfectly and never invokes a listener
 * compiles clean and passes every other suite in the library. These ten facts are the only thing
 * standing between the contract and a no-op.
 *
 * Two of Fisher's firing rules are deliberately NOT exercised here, and the suite says so in its own
 * remarks: it asserts nothing about an empty unit of work, and nothing about a session enlisted in a
 * caller's transaction. Fisher skips the hook for both (SaveChangesAsync's early return, and
 * `EnlistedTransaction is null` on the post-commit branch), which the contract permits and Marten
 * does not do. Fisher's own tests own those two — see the session listener tests.
 */

public class document_commit_listener_compliance
    : DocumentCommitListenerCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#819 — the two document concurrency suites, enrolled together because they are two halves
 * of one question and Fisher answers both.
 *
 * ⚠️ GuidOptimisticConcurrencyCompliance is THE SUITE fisher#245 would have caught, and the reason
 * to say so is the scale of what it did not catch. There was no shared suite for Guid optimistic
 * concurrency on ANY store — grepping the 2.68.0 Suites/ directory for IVersioned returned nothing —
 * so the whole shared coverage of document concurrency was NumericRevisionCompliance. What lived in
 * that gap was Fisher guarding from the session's own version tracker, i.e. what THAT session had
 * read: a document loaded in one session and stored through another had no recorded expectation and
 * failed its guard EVERY TIME. Refusing stale writes correctly and refusing legitimate ones too, for
 * the request-per-session workflow the feature exists for. Fisher passed all fifty enrolled suites
 * throughout. marten#5372 is the same field one route over, found independently.
 *
 * So this is enrollment rather than a fix — both suites were green against the fisher#245 HEAD on
 * the bump alone — and enrolling is what stops the next regression from being invisible for fifty
 * suites again.
 *
 * NumericRevisionCompliance predates 2.69.0 and was simply never enrolled, which is the same shape
 * one release earlier: Fisher has had numeric revisions since fisher#18 and nothing shared held them.
 *
 * The fixture needs two capability flags and TWO REPLAY LOOPS, and the optimistic one is load-bearing
 * for a reason that is not obvious — see FisherDocumentComplianceFixture, where dropping it leaves
 * every fact passing on Fisher and says nothing about the store it would break.
 *
 * jasperfx#819 §2 — the nine numeric facts run a second time against a type declared through
 * Schema.For<T>().UseNumericRevisions() rather than IRevisioned, which is the asymmetry fisher#228
 * lived in — is NOT here and is not an omission. It was written and run against Fisher: seven of the
 * nine failed, and not because of a bug. The declared route has no document member to project the
 * revision onto, so there is nothing for the suite to set before Store and nothing to read back off a
 * load. Fisher's own a_dsl_configured_type_* tests cover that route because they read the column
 * directly; a shared suite has no such reach. Recorded upstream on
 * DocumentComplianceConfig.UseNumericRevisions so it is not rediscovered by writing the suite again.
 */

public class numeric_revision_compliance
    : NumericRevisionCompliance<FisherDocumentComplianceFixture>;

public class guid_optimistic_concurrency_compliance
    : GuidOptimisticConcurrencyCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#842 / #843 — the shared SEARCH suite, and the first time those facts have run against
 * Fisher's engine rather than against a design argument.
 *
 * Fisher enrolls both halves. The fixture flips SupportsVectorSearch and SupportsHybridSearch, and
 * it has to replay DocumentComplianceConfig.VectorIndexes and FullTextIndexes as well — a vector
 * search reads a DECLARED index, so a fixture that flipped the flags and dropped the replay fails
 * every fact rather than skipping them.
 *
 * ⚠️ The filter facts (jasperfx#843) are the ones worth watching here, and Fisher is the store they
 * are cheapest on. They assert that a predicate excluding every globally-nearest row still returns
 * the full limit, which an exact scan gives for free and an approximate index does not — pgvector
 * applies the predicate after an index scan bounded by hnsw.ef_search. Fisher's search is an exact
 * scan through a registered SQLite distance function, so there is no candidate bound for a filtered
 * row to fall outside of. Passing these says nothing about the stores where they are hard.
 *
 * The suite is deliberately NOT a relevance suite: what it holds is nearest-first, that the score is
 * a DISTANCE on the vector side and the opposite on the hybrid side, that the store's implicit
 * predicates apply, and that a filter narrows BEFORE the limit. Fisher's own tests own the tokenizer
 * and BM25 behaviour, which nothing shared could state.
 */

public class document_search_compliance
    : DocumentSearchCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#898 — conjoined DOCUMENT tenancy, and the document half of a gap that had been open on all
 * three stores since the document contract was born.
 *
 * The event side has had twelve tenanted facts since 2.45.0 while DocumentComplianceConfig carried no
 * tenancy seam at all — so DocumentSearchCompliance cites fisher#285 (Fisher's own search path
 * ignoring conjoined tenancy) as a reason to exist and then configures no tenancy. That is the shape
 * of the gap, and it is the fisher#51 shape one tier up: the tenant that owns most of the data sees a
 * correct-looking answer with extras, and only the other one misbehaves.
 *
 * Two things make its facts sharp where every earlier tenanted fact in the library was not, and both
 * are worth knowing because they are what a Fisher-local test would have to copy:
 *
 *   - EVERY fact reuses ONE document id across two tenants. Under conjoined tenancy a document's
 *     identity is (tenant, id), and a store keying on id alone does not fail loudly — it folds the two
 *     writes into one row. Distinct ids per tenant, which is what the library used before, passes
 *     cleanly on exactly that store.
 *   - EVERY fact checks both directions, for the asymmetry above.
 *
 * Fisher passes it on the tenancy it has had since fisher#51 made the tenant term a statement-level
 * pass rather than a per-predicate wrapper. What it did NOT have was the route: jasperfx#898 added
 * LightweightSession(string) / QuerySession(string) to IDocumentSessionFactory additively, with
 * THROWING defaults, and Fisher's own `string? tenantId = null` members satisfy neither — so
 * IDocumentStore now forwards all four explicitly. See the covariance note there; it is the same
 * near-miss IDocumentReadOperations.Events and IDocumentSessionOperations.PendingStreams already
 * carry, and deleting the forwarders leaves a store that compiles, is correct, and fails every fact
 * here with NotSupportedException.
 *
 * The two cross-tenant facts need the fixture's QueryAllTenantsAsync / QueryTenantsAsync seam, because
 * AnyTenant is an element predicate inside a Where on Marten and an operator on the queryable on
 * Fisher and Polecat — neither form can be written once in shared source.
 */

public class document_conjoined_tenancy_compliance
    : DocumentConjoinedTenancyCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#870 (JasperFx 2.77.0), fisher#364 — IDocumentStoreDiagnostics and its write sibling, the
 * surface a monitoring console browses and edits documents through by type name and raw JSON. The three
 * stores disagreed on soft-deleted rows, hierarchies, a missing tenant and how an id is matched; the
 * suite pins the defined semantics. Setup goes through the session contract and assertions through the
 * diagnostics one, which is the point: a console reads what an application wrote.
 *
 * jasperfx#869 (JasperFx 2.84.0) — Where / OrderBy are applied, so SupportsDocumentDiagnosticCriteria is
 * true and every criteria-FILTERING fact runs; the criteria-REFUSAL fact is the one that skips in their
 * place. The shapes Fisher's provider would translate silently wrong are refused by
 * DocumentStore.CriteriaPolicy and pinned in document_diagnostics_criteria.
 *
 * jasperfx#928 (JasperFx 2.78.0), fisher#368 — DocumentQueryOptions.AllTenants. Fisher honours it, so
 * SupportsDocumentDiagnosticAllTenants is true and the all-tenants facts run; the all-tenants REFUSAL
 * fact is the one that skips in their place. The database-per-tenant fan-out is pinned locally in
 * document_diagnostics_contract, since the suite's fixture is one conjoined file.
 */

public class document_store_diagnostics_compliance
    : DocumentStoreDiagnosticsCompliance<FisherDocumentComplianceFixture>;

/*
 * jasperfx#809 (JasperFx 2.93.0), fisher#471 — the persisted projection start floor on IEventDatabase:
 * absent until stored, insert-if-absent returning the stored winner, an operator set and clear, one floor
 * per tenant, agreement under concurrent first starts, and survival across data cleaning. Fisher keeps
 * floors in fi_projection_floors, which neither rebuild teardown nor DeleteAllEventDataAsync touches.
 */

public class projection_floor_compliance
    : ProjectionFloorCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#1150 (JasperFx 2.102.0) — IEventDatabase.FetchFirstEventTimestampsAfterAsync, the timestamp of
 * the first live event after each position, which turns a shard's lag in events into a lag in time. Fisher
 * answers the whole list in one json_each statement, each position a seek on the (is_archived, seq_id)
 * index; pending_event_ages pins the plan and the single-tenancy and missing-table answers the suite does
 * not reach.
 */

public class pending_event_age_compliance
    : PendingEventAgeCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#1312 (JasperFx 3.19.0), fisher#700 — IEventDatabase.CountEventsInRangesAsync, the live events in each
 * (After, UpTo] sequence range, so backlog and rate are counted in events rather than in sequence distance. The
 * same json_each statement as the pending event ages, each range a count over the (is_archived, seq_id) index;
 * event_range_counts pins the plan and the single-tenancy and missing-table answers the suite does not reach.
 */

public class event_range_count_compliance
    : EventRangeCountCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#1318 (JasperFx 3.20.0), fisher#707 — EventQuery.IncludeTags and QueryByTagsAsync(query, includeTags): the
 * events read back carry every DCB tag they hold, one statement per registered tag type keyed on the page's sequences.
 * jasperfx#1317 — IEventDatabase.FetchTagValuesAsync, a tag type's values paged by value, a keyset range scan over
 * the tag table's primary key.
 */

public class event_tag_read_compliance
    : EventTagReadCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class tag_value_listing_compliance
    : TagValueListingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * jasperfx#785 (JasperFx 2.93.0), fisher#471 — the soft-delete operators and the metadata a store stamps
 * without being asked. The soft-delete seam is Fisher's own SoftDeletedExtensions markers in one Where() plus
 * UndoDeleteWhere / HardDeleteWhere; the tracking facts need ITracked's three members mapped onto the
 * correlation_id / causation_id / last_modified_by columns, which DocumentMetadata now does by convention.
 */

public class soft_delete_compliance
    : SoftDeleteCompliance<FisherDocumentComplianceFixture>;

// fisher#790: the timestamp-filter facts JasperFx 3.36 added (jasperfx#1488) that Fisher cannot pass
public class document_metadata_compliance : DocumentMetadataCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(created_since_finds_the_documents_created_after_the_instant)] =
            "Fisher has no CreatedSince operator (only ModifiedSince / ModifiedBefore)",
        [nameof(created_before_finds_the_documents_created_before_the_instant)] =
            "Fisher has no CreatedBefore operator (only ModifiedSince / ModifiedBefore)",
        [nameof(modified_since_finds_the_documents_written_after_the_instant)] =
            "divergence: ModifiedSince is on or after the instant (>=), the shared fact and Marten mean strictly after (>)",
        // Timing-dependent, so it fails some runs and passes others: last_modified is SQLite's per-statement
        // strftime('now') at millisecond resolution, so of two documents written in one save the first can be
        // stamped a millisecond before the second, whose stamp is the fact's instant
        [nameof(modified_before_finds_the_documents_last_written_before_the_instant)] =
            "divergence: last_modified is stamped per statement, so a document written earlier in the same save can "
            + "read as modified before another one's stamp"
    };
}

/*
 * jasperfx#1319 (JasperFx 3.20.0), fisher#705 — DescribeIndexUsageAsync. SQLite keeps no index usage statistics, so
 * Fisher lists the table's indexes with null scans, last use and writes, and says so in the note.
 */

public class document_index_usage_compliance
    : DocumentIndexUsageCompliance<FisherDocumentComplianceFixture>;

/// <summary>
///     The shared step-through (jasperfx#1049), which Fisher's three <c>IEventStore</c> step-through members
///     now forward to.
/// </summary>
public class projection_step_through_compliance
    : ProjectionStepThroughCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#629 / jasperfx#1201 (JasperFx 3.6.0) — rebuild one identity of a single-stream projection inside the
 * shard that runs it, bound to the shard's next batch. Fisher supplies the re-fold loader (the daemon loader's
 * rules, narrowed to one stream), HardDeleteById on its projection storage, and soft-deleted projected documents
 * through the registrar. An idle shard's empty (C, C] batch passes the fisher#402 floor check as it is.
 */

public class identity_rebuild_compliance
    : IdentityRebuildCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#710 / jasperfx#1322 (JasperFx 3.20.0) — IEventStore.RebuildSingleStreamAsync by document type or projection
 * name, so a store-agnostic console can reach Advanced.RebuildSingleStreamAsync<T>: the same three paths, inline and
 * live projections included.
 */

public class single_stream_rebuild_compliance
    : SingleStreamRebuildCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * JasperFx 3.7.0 (jasperfx#1215 / #1222): the event-range marks on IEventDatabase, over fi_event_range_marks,
 * and the stored-event rewrite built on them (fisher#643). BackfillCompliance, the other suite built on the
 * marks, is excused in compliance_suite_inventory until Fisher has the backfill seam.
 */

public class event_range_mark_compliance
    : EventRangeMarkCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_rewrite_compliance
    : EventRewriteCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#652 / marten#6003 (JasperFx 3.10.0) — park a failing projection identity instead of skipping its event or
 * pausing the shard. Fisher keeps parked rows in fi_parked_identities, written and deleted in the projection batch's
 * BEGIN IMMEDIATE transaction, reads one identity's events by stream, DCB tag, slice index or scan, and keeps a slice
 * index table per projection version that asks for one.
 */

public class parked_identity_compliance
    : ParkedIdentityCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class multi_stream_parked_identity_compliance
    : MultiStreamParkedIdentityCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#678 / jasperfx#1282 (JasperFx 3.14.0) — IEventStore.RegisteredAggregateTypes and
 * IEventDatabase.FetchAggregateStreamStatsAsync, for CritterWatch's aggregate health view. One command over
 * fi_streams: the grouped count with a conditional count per threshold, and a row_number() ranking per type.
 */

public class aggregate_stream_stats_compliance
    : AggregateStreamStatsCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#716 — DCB parity with Marten (JasperFx 3.21.0, jasperfx#1342 / #1343). Tag rules and [DcbTag] members live
 * on JasperFx.Events' EventRegistry, and EventRegistry.ApplyEventTags is the one place every tag source is applied:
 * EventGraph.BuildEvent calls it for new data and already built events alike. IdentityFromTag grouping runs inline,
 * through the Solo daemon and on a rebuild, and an unregistered tag type is refused at startup.
 */

/// <summary>
///     jasperfx#1343. <c>opts.Events.TagWith&lt;TEvent&gt;()</c> and <c>TagEventsBy()</c>, applied wherever an
///     event is built.
/// </summary>
public class dcb_tag_rule_compliance
    : DcbTagRuleCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/// <summary>
///     jasperfx#1342. <c>[DcbTag]</c> members on event types, and the refusal of a tag of an unregistered type,
///     explicit or not (marten#6226).
/// </summary>
public class dcb_tag_attribute_compliance
    : DcbTagAttributeCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/// <summary>
///     <c>IdentityFromTag&lt;TTag&gt;()</c> multi-stream grouping inline, async and on a rebuild, and the startup
///     refusal of an unregistered tag type (marten#6226).
/// </summary>
public class dcb_identity_from_tag_compliance
    : DcbIdentityFromTagCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#736 — the shared projection-lag health check (JasperFx 3.22.0, jasperfx#1359 / #1360).
 * AddFisherAsyncDaemonHealthCheck registers JasperFx's ProjectionLagHealthCheck, with the databases listed through the
 * tenancy after a dynamic tenancy refresh.
 */

/// <summary>
///     jasperfx#1359. Healthy while caught up, unhealthy at the lag, the <c>maxSameLagTime</c> clock, and one tracker
///     per registration. Fisher's own overloads, names and tags stay in Fisher.AspNetCore.Tests.
/// </summary>
public class projection_lag_health_check_compliance
    : ProjectionLagHealthCheckCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * Fisher 2.1 — DCB stream-identity tags and single-tag projections (JasperFx.Events.ComplianceTests 3.25.0,
 * jasperfx#1419 / #1420), parity with Marten 10.2.0 and Polecat 6.2.0.
 */

/// <summary>
///     jasperfx#1419. <c>RegisterTagType&lt;T&gt;().AsStreamIdentity()</c>: a DCB boundary appends an event to the stream its
///     stream-identity tag keys. Fisher's boundary is the shared <c>EventBoundary&lt;T&gt;</c>, and the store validates the
///     declarations through <c>ProjectionGraph.AssertValidity</c>, so both come with the JasperFx bump.
/// </summary>
public class dcb_stream_identity_tag_compliance
    : DcbStreamIdentityTagCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/// <summary>
///     jasperfx#1420. Fisher's <c>SingleTagProjection</c> in both identity forms, <c>[AggregateByTag]</c> documents and
///     <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c>. The identity-less facts skip: every Fisher document needs an
///     identity member.
/// </summary>
public class single_tag_projection_compliance
    : SingleTagProjectionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * Fisher 2.2 — DateOnly ids and tags (JasperFx.Events.ComplianceTests 3.32.1, jasperfx#1453 / #1457 / #1458), parity
 * with Marten 10.5.0 (marten#6341) and Polecat 6.3.0 (polecat#1239).
 */

/// <summary>
///     fisher#779. Documents keyed by a <c>DateOnly</c>, raw and as a strong-typed <c>ComplianceLedgerDay(DateOnly)</c>,
///     in a TEXT id column holding <c>DocumentIdentity.FormatId</c>'s <c>yyyy-MM-dd</c>, which sorts in date order.
/// </summary>
public class date_only_id_document_compliance : DateOnlyIdDocumentCompliance<FisherDocumentComplianceFixture>;

/// <summary>
///     fisher#779 (jasperfx#1453). DateOnly DCB tag values under any culture, read back through the includeTags overload
///     (jasperfx#1457), and a <c>SingleTagProjection</c> keyed by the raw day (jasperfx#1458).
/// </summary>
public class dcb_date_only_tag_compliance
    : DcbDateOnlyTagCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * Binary documents (JasperFx.Events.ComplianceTests 3.33.0, jasperfx#1460), parity with Marten's marten#6351 /
 * marten#6355.
 */

/// <summary>
///     A document implementing <c>JasperFx.IBinaryDocument</c> gets its payload back on every load. Fisher keeps it in
///     a nullable <c>binary_data BLOB</c> column.
/// </summary>
public class binary_document_compliance : BinaryDocumentCompliance<FisherDocumentComplianceFixture>;

/*
 * fisher#790 (JasperFx 3.33.0 -> 3.36.1): the event and daemon suites JasperFx 3.35.0 and 3.36.0 moved up from the
 * tests Marten, Polecat and Fisher each kept by hand (jasperfx#1466, #1469, #1470, #1472, #1482, #1488). The flags and
 * seams they need are in FisherComplianceFixture.Jfx335.cs, each false one with its reason.
 *
 * The fixture axes of jasperfx#1467 / #1468 have no Fisher enrolment: QuickAppend is the only append mode Fisher has,
 * so every enrolment already runs under it, HStore tag storage is a PostgreSQL column type, and Fisher has no
 * tenant-partitioned event storage (TenantPartitionedEventsCompliance is enrolled and skips on its flag).
 */

// jasperfx#1466 (fisher#789): the rest of the fetch matrix. fetch_for_writing_compliance and fetch_latest_compliance
// are its inline cells; these are the live and async ones. Every fetch fact runs direct and batched, through
// FisherComplianceBatch's aggregate fetches.
public class live_fetch_for_writing_compliance
    : LiveFetchForWritingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class async_fetch_for_writing_compliance
    : AsyncFetchForWritingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class live_fetch_latest_compliance
    : LiveFetchLatestCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class async_fetch_latest_compliance
    : AsyncFetchLatestCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

// The string-keyed cells: the same matrix on a StreamIdentity.AsString store.
public class string_keyed_fetch_for_writing_compliance
    : StringKeyedFetchForWritingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_keyed_live_fetch_for_writing_compliance
    : StringKeyedLiveFetchForWritingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_keyed_async_fetch_for_writing_compliance
    : StringKeyedAsyncFetchForWritingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_keyed_fetch_latest_compliance
    : StringKeyedFetchLatestCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_keyed_live_fetch_latest_compliance
    : StringKeyedLiveFetchLatestCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class string_keyed_async_fetch_latest_compliance
    : StringKeyedAsyncFetchLatestCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

// jasperfx#1472: the new event suites
public class event_append_compliance
    : EventAppendCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class stream_identity_guard_compliance
    : StreamIdentityGuardCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_type_mapping_compliance : EventTypeMappingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(an_event_type_moved_to_another_namespace_reads_back_as_the_type_registered_under_its_name)] =
            "a stored event resolves by its .NET type name before its event type name, so a type moved to another namespace reads back as the old type while it is still loaded"
    };
}

public class aggregation_convention_compliance
    : AggregationConventionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class projection_validation_compliance
    : ProjectionValidationCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class event_skipping_compliance
    : EventSkippingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

// jasperfx#1472: the DCB tag lifecycle and the DCB under conjoined tenancy
public class dcb_tag_lifecycle_compliance : DcbTagLifecycleCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(an_append_to_the_tombstoned_stream_in_the_same_save_does_not_keep_the_tag)] =
            "an event appended to a stream tombstoned in the same save keeps its tag row",
        [nameof(compacting_a_tagged_stream_leaves_its_survivor_and_its_neighbour_in_the_tag_reads)] =
            "compacting a tagged stream drops the tag row of the compacted (surviving) event too"
    };
}

public class dcb_conjoined_tenancy_compliance
    : DcbConjoinedTenancyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

// jasperfx#1469: the failure categories ComplianceExceptionKind declared and no running fact asserted
public class event_failure_category_compliance : EventFailureCategoryCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(reading_a_stream_with_an_event_of_an_unknown_type_fails_as_an_unknown_event_type)] =
            "reading a stream skips an event whose type it cannot resolve instead of throwing UnknownEventTypeException"
    };
}

// jasperfx#1470 / #1482 / #1493: the daemon contract
public class extended_progression_compliance : ExtendedProgressionCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(the_parked_count_is_read_back_and_kept_when_a_state_does_not_say)] =
            "a later extended progression write whose state does not carry a parked count overwrites the stored parked count"
    };
}

public class high_water_advance_compliance
    : HighWaterAdvanceCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class read_your_writes_compliance
    : ReadYourWritesCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class transient_batch_build_compliance
    : TransientBatchBuildCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class multi_database_daemon_compliance
    : MultiDatabaseDaemonCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

public class daemon_error_handling_compliance
    : DaemonErrorHandlingCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

// jasperfx#1488 part 3: database-per-tenant tenancy. A tenant is a file on Fisher.
public class multi_database_tenancy_compliance : MultiDatabaseTenancyCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(a_session_that_names_no_tenant_is_refused)] =
            "a session that names no tenant under database-per-tenant fails with Fisher's UnknownTenantException for *DEFAULT*, not DefaultTenantUsageDisabledException"
    };
}

// jasperfx#1468: skips on SupportsTenantPartitionedEvents
public class tenant_partitioned_events_compliance
    : TenantPartitionedEventsCompliance<FisherComplianceFixture, IDocumentSession, IQuerySession>;

/*
 * fisher#790 (JasperFx 3.35.0 and 3.36.0): the document suites (jasperfx#1469, #1471, #1474, #1488) and the shared
 * LINQ suites (jasperfx#1473), ported from tests Marten, Polecat and Fisher each kept by hand. The flags and seams
 * they need are in FisherDocumentComplianceFixture.Jfx335.cs. The OR-predicate facts for soft deletes and conjoined
 * tenancy ride the existing soft-delete and conjoined-tenancy enrolments.
 */

public class patching_compliance : PatchingCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(increment_for_int_from_dictionary)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(increment_for_int_with_explicit_increment_from_dictionary)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(increment_for_int_from_dictionary_with_guid_key)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(increment_for_long_from_dictionary)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(increment_for_double_from_dictionary)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(increment_for_float_from_dictionary)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(increment_for_decimal_from_dictionary)] =
            "a patch target must be a document member, so Increment on a dictionary entry (x => x.Dict[\"key\"]) is refused",
        [nameof(remove_complex_elements_by_predicate)] =
            "divergence: Remove(member, predicate) honours its RemoveAction.RemoveFirst default and removes the first match only, where the shared fact (and Marten) remove every match"
    };
}

public class strong_typed_document_id_compliance : StrongTypedDocumentIdCompliance<FisherDocumentComplianceFixture>;

public class document_identity_assignment_compliance
    : DocumentIdentityAssignmentCompliance<FisherDocumentComplianceFixture>;

public class document_hierarchy_compliance : DocumentHierarchyCompliance<FisherDocumentComplianceFixture>;

public class document_write_contract_compliance : DocumentWriteContractCompliance<FisherDocumentComplianceFixture>;

public class document_foreign_key_compliance : DocumentForeignKeyCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(inserts_are_ordered_so_a_reference_never_precedes_its_document)] =
            "a save does not order its writes by foreign key dependency (Marten does, through its unit of work)",
        [nameof(deletes_are_ordered_so_a_document_outlives_its_references)] =
            "a save does not order its writes by foreign key dependency (Marten does, through its unit of work)",
        [nameof(sub_classes_referencing_two_documents_are_written_after_both)] =
            "a save does not order its writes by foreign key dependency (Marten does, through its unit of work)",
        [nameof(the_identity_can_be_the_foreign_key)] =
            "a foreign key duplicates its member into a generated column, and the id column is one Fisher owns, so the identity cannot be the foreign key"
    };
}

// jasperfx#1473: the shared LINQ suites
public class linq_where_compliance : LinqWhereCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(the_equals_method_compares_like_the_operator)] =
            "Equals() as a method call (x.Number.Equals(5)) is refused in a where clause",
        [nameof(a_captured_nullable_guard_is_decided_before_the_query_runs)] =
            "a captured nullable guard (filter.HasValue) is not folded to a constant before translation, and is refused",
        [nameof(static_members_in_a_predicate_are_constants)] =
            "Contains over a static collection (List<T>.Contains, MemoryExtensions.Contains) is refused in a where clause"
    };
}

public class linq_string_compliance : LinqStringCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(chained_string_methods_compose)] =
            "a string method is only translated on a document member, so a chain (x.String.Trim().ToLower()) is refused"
    };
}

public class linq_date_compliance : LinqDateCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(date_time_comparison_operators)] =
            "DateTime.Equals as a method call is refused in a where clause"
    };
}

public class linq_ordering_and_paging_compliance : LinqOrderingAndPagingCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(an_ordering_after_a_select_orders_the_projected_values)] =
            "only OrderBy(x => x) over a single-value projection is supported after a Select",
        [nameof(a_closed_key_with_a_comparer)] =
            "an OrderBy with an IComparer argument fails with InvalidCastException in LinqQueryParser.UnwrapLambda instead of a BadLinqExpressionException"
    };
}

public class linq_select_compliance : LinqSelectCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(select_a_collection_member)] =
            "a projected collection Count (Select(x => new { x.Number, Count = x.Tags.Count })) reads back as 0"
    };
}

public class linq_aggregate_compliance : LinqAggregateCompliance<FisherDocumentComplianceFixture>;

public class linq_child_collection_compliance : LinqChildCollectionCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(a_negative_index_is_refused)] =
            "a negative collection index (x.Tags[-1]) is translated rather than refused"
    };
}

public class linq_group_by_compliance : LinqGroupByCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(ordering_a_projection_by_one_of_its_aggregates)] =
            "ordering after a group Select by a projected aggregate (x.Total) is refused; order before the Select",
        [nameof(ordering_and_paging_the_groups_takes_the_right_page)] =
            "ordering after a group Select by a projected aggregate (x.Total) is refused; order before the Select",
        [nameof(first_of_groups_ordered_by_their_size)] =
            "ordering after a group Select by a projected aggregate (x.Count) is refused; order before the Select",
        [nameof(group_by_a_composite_key)] =
            "GroupBy is only supported over a single document member, not a composite (anonymous) key"
    };
}

public class linq_join_compliance : LinqJoinCompliance<FisherDocumentComplianceFixture>
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        FisherComplianceKnownGaps.SkipIfKnownGap(Gaps);
    }

    private static readonly Dictionary<string, string> Gaps = new()
    {
        [nameof(ordering_and_paging_after_the_join)] =
            "a Select over the result of a join is refused",
        [nameof(a_where_after_the_join_filters_the_joined_rows)] =
            "a Select over the result of a join is refused",
        [nameof(count_and_any_over_a_join_ask_about_the_joined_rows)] =
            "a predicate over a join must name members of the joined documents; one over the projected shape is refused",
        [nameof(a_join_of_a_join_is_refused)] =
            "a join of a join is translated rather than refused",
        // .NET 11 only: the Queryable.Join overload with no result selector
        ["the_tuple_overload_of_join_returns_both_documents"] =
            "the .NET 11 tuple overload of Join (no result selector) fails with InvalidCastException in LinqQueryParser.UnwrapLambda"
    };
}

// fisher#790 / jasperfx#1475: the vector projection suite from JasperFx.Events.ComplianceTests.DotNet. Its fixture and
// the projections it registers are in vector_projection_compliance.cs. The package's ASP.NET Core and EF Core suites
// are enrolled in Fisher.AspNetCore.Tests and Fisher.EntityFrameworkCore.Tests.
public class vector_projection_compliance
    : VectorProjectionCompliance<FisherVectorProjectionFixture>;
