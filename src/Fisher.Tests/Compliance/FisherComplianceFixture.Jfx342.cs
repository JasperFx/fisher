namespace Fisher.Tests.Compliance;

/*
 * The capability flags JasperFx 3.42 added to the event store compliance fixture (marten#6412, items 4 to 6). A flag
 * left false says why, in the comment beside it.
 */
public partial class FisherComplianceFixture
{
    // ------------------------------------------------------------------ item 4: the TagValue DCB conflict scope

    // SupportsTagValueConflictScope stays false: Fisher has no conflict-scope setting (Marten's and Polecat's
    // DcbConflictScope), so there is nothing to map ComplianceStoreConfig.DcbConflictScope onto and no TagValue axis
    // fixture is enrolled. Fisher's one boundary check is the one the default-scope DCB facts already run.

    // ------------------------------------------------------------------ item 5: archived stream partitioning

    // SupportsArchivedStreamPartitioning stays false: SQLite has no table partitions, and Fisher has no
    // UseArchivedStreamPartitioning. An archived stream's events stay in fi_events with is_archived set, so the three
    // partitioned facts and the ArchivedStreamPartitioningAxis enrolments have nothing in Fisher to test.

    // ------------------------------------------------------------------ item 6: a document load in a tag-query batch

    /// <summary>
    ///     <c>IComplianceBatch.Load&lt;T&gt;(object id)</c> forwards to <c>IBatchedQuery.Load&lt;T&gt;</c> (Guid, string,
    ///     int, long and DateOnly ids), so a query session batch loads a document beside its tag reads.
    /// </summary>
    public override bool SupportsBatchedDocumentLoads => true;
}
