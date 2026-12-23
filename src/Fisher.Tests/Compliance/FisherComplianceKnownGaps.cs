namespace Fisher.Tests.Compliance;

/// <summary>
///     fisher#790: shared compliance facts that fail on Fisher today because of a known Fisher gap. The suites gate these
///     facts with a flag that also covers facts Fisher passes, so switching the flag off would hide those too. Instead
///     the enrolment names the failing facts and skips just those. Remove an entry when its issue is fixed. The same
///     shape as Marten's <c>MartenComplianceKnownGaps</c> and Polecat's <c>PolecatComplianceKnownGaps</c>.
/// </summary>
/// <remarks>
///     Call it BEFORE <c>base.InitializeAsync()</c>, never after. xUnit v3 does not dispose a test class whose
///     <c>InitializeAsync</c> throws, and a skip is a throw: skipped after the suite was initialized, the fixture's
///     SQLite file had already been created and was never deleted, which is the leaked
///     <c>fisher-compliance_linq-*.db</c> files the CI leak check reported for fisher#807. Skipped first, the fact
///     never builds a store, so there is nothing to clean up.
/// </remarks>
public static class FisherComplianceKnownGaps
{
    /// <summary>
    ///     Skips the running fact if its method name is a key of <paramref name="gaps" />; the value names the gap.
    /// </summary>
    public static void SkipIfKnownGap(IReadOnlyDictionary<string, string> gaps)
    {
        var method = TestContext.Current.TestMethod?.MethodName;
        if (method != null && gaps.TryGetValue(method, out var gap))
        {
            Assert.Skip($"Known Fisher gap, {gap}: skipped until it is fixed.");
        }
    }
}
