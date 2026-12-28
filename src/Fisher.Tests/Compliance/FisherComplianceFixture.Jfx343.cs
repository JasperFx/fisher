namespace Fisher.Tests.Compliance;

/*
 * The capability flags JasperFx 3.43 added to the event store compliance fixture (jasperfx#1562, items 4 and 5). Both
 * default false, and both stay false on Fisher; the reason is beside each. Items 6, 8 and 9 add facts behind flags
 * Fisher already declares (or none), and marten#6507 changed facts without a flag.
 */
public partial class FisherComplianceFixture
{
    // ------------------------------------------------------------------ item 4: master-table tenancy

    // SupportsMasterTableTenancy stays false: Fisher has master-table tenancy (MultiTenantedDatabasesInRegistry over
    // MasterTableTenancyOptions<SqliteDataSource>), but BuildStoreAsync does not replay
    // ComplianceStoreConfig.TenantDatabasesThroughAMasterTable onto it yet, so no MasterTableTenancyAxis fixture is
    // enrolled. The axis is optional (jasperfx#1562); tenant_registry covers the registry itself.

    // ------------------------------------------------------------------ item 5: live natural keys

    // SupportsLiveNaturalKeys stays false: the fixture's LiveAggregation<TDoc>() registers nothing
    // (SupportsLiveAggregationRegistration is false, Fisher derives live aggregators from the type), so there is no
    // live-only registration for a natural key lookup to hang off. The CurrentVersion assertions jasperfx#1562 added to
    // NaturalKeyCompliance run unflagged under SupportsNaturalKeys.
}
