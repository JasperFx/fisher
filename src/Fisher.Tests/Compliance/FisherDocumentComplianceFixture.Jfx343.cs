namespace Fisher.Tests.Compliance;

/*
 * The capability flags JasperFx 3.43 added to the document compliance fixture (jasperfx#1562, items 3 and 7). A flag
 * left false says why, in the comment beside it. Items 1 and 2 add facts behind flags Fisher already declares
 * (SupportsDocumentHierarchies, SupportsIdentityMapSessions, SupportsTenantScopedReads, SupportsDirtyTrackedSessions).
 */
public partial class FisherDocumentComplianceFixture
{
    // ------------------------------------------------------------------ item 3: list-partitioned conjoined documents

    // SupportsListPartitionedConjoinedDocuments stays false: SQLite has no table partitions, so there is nothing to
    // replay DocumentComplianceConfig.ListPartitionConjoinedDocuments onto.

    // ------------------------------------------------------------------ item 7: LINQ

    /// <summary>
    ///     A <c>GroupBy</c> whose <c>Select</c> projects into an anonymous type translates, as <c>grouping_queries</c>
    ///     already shows.
    /// </summary>
    public override bool SupportsAnonymousTypeGroupByProjections => true;

    // SupportsUnguardedReadsOfAnUnmatchedJoinSide stays false: Fisher runs a join's result selector in memory over the
    // materialized pair (FisherQueryProvider.JoinListAsync), so a member read through the missing side throws a
    // NullReferenceException as LINQ to Objects does. Its three facts failed that way when the flag was tried.

    /// <summary>Two <c>Where()</c>s chained on the inner source of a join both apply.</summary>
    public override bool SupportsChainedWheresOnAJoinedSource => true;
}
