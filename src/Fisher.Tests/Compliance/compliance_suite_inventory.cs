using Fisher.Tests.Compliance;
using JasperFx.Events.ComplianceTests;
using Shouldly;

// Deliberately NOT Fisher.Tests.Compliance, although it sits beside the fixtures it audits:
// scripts/check_scoreboard.py counts every test class in that namespace as an enrolled compliance suite,
// and this class is an audit of the enrollment, not a suite JasperFx ships. In that namespace it would
// read as one more enrolled suite, while it exists to prove that every shipped suite is enrolled or excused.
namespace Fisher.Tests;

/// <summary>
///     jasperfx#1123 / fisher#519 — a compliance suite can never be left out silently. Every leaf suite
///     JasperFx ships must have a concrete subclass closed over Fisher's fixture, or an excuse with a reason.
/// </summary>
public class compliance_suite_inventory
{
    private static readonly Dictionary<Type, string> EventExcuses = new()
    {
        [typeof(BackfillCompliance<,,>)] =
            "Fisher does not run projection backfills yet (fisher#643, the backfill half, deferred: Jeremy is "
            + "holding projection backfill; the rewrite half is done), as Marten (marten#5632) and Polecat (polecat#1055) do not. SupportsBackfills stays false "
            + "until then",
        [typeof(ProjectionRolloutCompliance<,,>)] =
            "New in JasperFx 3.40.0 (jasperfx#1504, StartWhenReleased). Fisher's side is fisher#816, deferred; until it "
            + "lands Fisher's projection graph keeps CanStoreRollouts false and refuses StartWhenReleased at startup, as "
            + "Marten (marten#6421) and Polecat (polecat#1285) do. SupportsProjectionRollouts stays false until then",
        [typeof(RebuildByIdentityCompliance<,,>)] =
            "New in JasperFx 3.44.0 (jasperfx#1321, JasperFx/jasperfx#1569): rebuilding a projection by identity is not "
            + "ported to Fisher for now. SupportsRebuildByIdentity stays false until it is",
        [typeof(RebuildByIdentityFromTagCompliance<,,>)] =
            "New in JasperFx 3.44.0 (jasperfx#1570, JasperFx/jasperfx#1569): rebuilding a projection by identity is not "
            + "ported to Fisher for now, from tag values either. SupportsRebuildByIdentityFromTags stays false until it is"
    };

    [Fact]
    public void every_event_suite_is_enrolled_or_excused()
        => ComplianceSuiteInventory.AssertEnrolled(typeof(compliance_suite_inventory).Assembly,
            new FisherComplianceFixture(), EventExcuses);

    [Fact]
    public void every_document_suite_is_enrolled_or_excused()
        => ComplianceSuiteInventory.AssertEnrolled(typeof(compliance_suite_inventory).Assembly,
            new FisherDocumentComplianceFixture());
}
