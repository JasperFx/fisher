using Fisher.AspNetCore.Daemon;
using Fisher.Linq;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Fisher.Tests.Compliance;

/*
 * fisher#814: the capability flags and seams JasperFx 3.39 added to the event store compliance fixture (jasperfx#1538
 * and #1545). A flag left false says why, in the comment beside it.
 */
public partial class FisherComplianceFixture
{
    // ------------------------------------------------------------------ jasperfx#1525: reading again after a fetch

    /// <summary><c>DocumentStore.IdentitySession()</c>.</summary>
    public override bool SupportsIdentitySessions => true;

    /// <inheritdoc />
    public override IDocumentSession OpenIdentitySession() => Store.IdentitySession();

    // SupportsIdentityMapForAggregates stays false: Fisher declares UseIdentityMapForAggregates but never reads it.

    // ------------------------------------------------------------------ jasperfx#1526: tag value types

    /// <summary>
    ///     The check is <c>EventRegistry</c>'s since 3.39, and <see cref="Fisher.Events.EventGraph" /> stores exactly the
    ///     shared list, so the facts run it on Fisher's own registry type.
    /// </summary>
    public override bool SupportsTagValueTypeValidation => true;

    /// <inheritdoc />
    public override EventRegistry CreateUnconfiguredEventRegistry() => new StoreOptions().EventGraph;

    // ------------------------------------------------------------------ jasperfx#1527: single-tag projections

    /// <summary>A <c>SingleTagProjection</c> as a composite member, through the composite builder.</summary>
    public override bool SupportsSingleTagProjectionsInComposites => true;

    /// <summary>Rebuilding one tag value of an async single-tag projection.</summary>
    public override bool SupportsSingleTagRebuildOfAsyncProjections => true;

    // ------------------------------------------------------------------ jasperfx#1528: compaction and async shards

    /// <summary>Compaction is refused while an async shard has not reached the stream's events.</summary>
    public override bool SupportsCompactionGuardForAsyncShards => true;

    // ------------------------------------------------------------------ jasperfx#1534: one query over every tenant

    /// <summary>
    ///     <c>Query&lt;T&gt;().AnyTenant()</c> and <c>TenantIsOneOf()</c> over a database-per-tenant store whose documents
    ///     are all conjoined (<see cref="ComplianceStoreConfig.AllDocumentsConjoined" />).
    /// </summary>
    public override bool SupportsQueryAcrossConjoinedTenants => true;

    /// <inheritdoc />
    public override async Task<IReadOnlyList<T>> QueryAllTenantsAcrossDatabasesAsync<T>(
        JasperFx.Events.Documents.IDocumentReadOperations session, CancellationToken token)
        => await session.Query<T>().AnyTenant().ToListAsync(token).ConfigureAwait(false);

    /// <inheritdoc />
    public override async Task<IReadOnlyList<T>> QueryTenantsAcrossDatabasesAsync<T>(
        JasperFx.Events.Documents.IDocumentReadOperations session, string[] tenantIds, CancellationToken token)
        => await session.Query<T>().TenantIsOneOf(tenantIds).ToListAsync(token).ConfigureAwait(false);

    // ------------------------------------------------------------------ jasperfx#1493: daemon logging

    /// <summary>The coordinator host adds the suite's <c>LoggerProvider</c> to the host's logging.</summary>
    public override bool SupportsCoordinatorHostLogging => true;

    // ------------------------------------------------------------------ jasperfx#1532: the lifted health checks

    /// <summary>
    ///     <c>AddFisherParkedIdentitiesHealthCheck()</c> adds the shared <see cref="ParkedIdentityHealthCheck" /> over
    ///     every database, with no running daemons.
    /// </summary>
    public override bool SupportsParkedIdentityHealthCheck => true;

    /// <summary>The registration <c>AddFisherParkedIdentitiesHealthCheck</c> itself adds, read back.</summary>
    public override HealthCheckRegistration ParkedIdentityHealthCheckRegistration()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddFisherParkedIdentitiesHealthCheck();

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single();
    }

    /// <summary>
    ///     <c>AddFisherHighWaterHealthCheck()</c> adds the shared <see cref="HighWaterMarkHealthCheck" />, through a
    ///     subclass that only adds the WAL hint to a stuck mark's description.
    /// </summary>
    public override bool SupportsHighWaterMarkHealthCheck => true;

    /// <summary>
    ///     Fisher's registration, judged by the sequence gap as the facts expect: with
    ///     <c>HighWaterLivenessInterval</c> above zero, as it is by default, Fisher's check reads the poll-cycle age
    ///     instead, which the facts leave to each store's own tests. Scoped as <see cref="DaemonMode.Solo" />, as the
    ///     in-memory reference fixture's is: the facts build and run the daemon by hand, so the store's own
    ///     <c>AsyncMode</c> says <c>Disabled</c>, and a store that hosts no daemon is never judged.
    /// </summary>
    public override HealthCheckRegistration HighWaterMarkHealthCheckRegistration(HighWaterMarkHealthSettings settings)
        => HighWaterHealthCheckExtensions.CreateRegistration<IDocumentStore>(HighWaterMarkHealthCheck.DefaultName,
            new HighWaterHealthCheckExtensions.HighWaterHealthCheckSettings(settings.StaleThreshold,
                settings.MinimumGap), judgeByPollCycle: false, judgeAsMode: DaemonMode.Solo);

    // ------------------------------------------------------------------ jasperfx#1524: ProjectLatestForCommit

    /// <summary><c>session.Events.ProjectLatestForCommit&lt;T&gt;</c> (fisher#685).</summary>
    public override bool SupportsProjectLatestForCommit => true;

    /// <inheritdoc />
    public override ValueTask<T?> ProjectLatestForCommitAsync<T>(IDocumentSession session, object streamId,
        CancellationToken token) where T : class
        => streamId switch
        {
            Guid id => session.Events.ProjectLatestForCommit<T>(id, token),
            string key => session.Events.ProjectLatestForCommit<T>(key, token),
            _ => throw new ArgumentOutOfRangeException(nameof(streamId), streamId,
                "Fisher streams are identified by a Guid or a string")
        };

    /// <inheritdoc />
    public override void EjectAllPendingChanges(IDocumentSession session) => session.EjectAllPendingChanges();

    // ------------------------------------------------------------------ jasperfx#1529: C# unions

    /// <summary>
    ///     A union is appended as its active case: <c>EventRegistry.BuildEvent</c> unwraps it (Fisher's override is gone
    ///     since jasperfx#1533). The facts exist on net11.0 only.
    /// </summary>
    public override bool SupportsUnionTypes => true;

    // ------------------------------------------------------------------ jasperfx#1530: the write cache on every path

    /// <summary>A live aggregate fetched for writing takes and writes back the cached aggregate.</summary>
    public override bool SupportsCachingLiveAggregatesForWriting => true;

    // ExcludesArchivedEventsFromLiveFetchesForWriting stays false, a divergence: Fisher keeps archived events in the
    // fold, so a stream archived after the caller read its version leaves no gap under that version.

    /// <summary><c>FetchForWriting(id, expectedVersion)</c> uses the cache too.</summary>
    public override bool SupportsCachingExpectedVersionFetchesForWriting => true;

    /// <summary><c>FetchForExclusiveWriting</c> uses the cache too.</summary>
    public override bool SupportsCachingExclusiveFetchesForWriting => true;

    /// <summary>The batch's aggregate fetches go through the session's, so they use the cache too.</summary>
    public override bool SupportsCachingBatchedFetchesForWriting => true;

    /// <summary><c>FetchManyForWriting</c> uses the cache too.</summary>
    public override bool SupportsCachingFetchManyForWriting => true;

    /// <summary>The entry is written back only once the unit of work commits.</summary>
    public override bool SupportsWriteCacheWriteBackOnCommit => true;

    /// <summary>A commit between two reads never folds an event twice (fisher#486).</summary>
    public override bool SupportsWriteCacheInterleaving => true;

    // ------------------------------------------------------------------ jasperfx#1531

    // SupportsHoldingASaveAtCommit stays false: SQLite serializes writers, so a save held at its commit holds the
    // file's write lock and the other writer the facts start cannot get in.
}
