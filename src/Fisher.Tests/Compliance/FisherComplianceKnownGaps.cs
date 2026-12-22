namespace Fisher.Tests.Compliance;

/// <summary>
///     fisher#790: shared compliance facts that fail on Fisher today because of a known Fisher gap. The suites gate these
///     facts with a flag that also covers facts Fisher passes, so switching the flag off would hide those too. Instead
///     the enrolment names the failing facts and skips just those, after the suite is initialized so its disposal
///     stays symmetric. Remove an entry when its issue is fixed. The same shape as Marten's
///     <c>MartenComplianceKnownGaps</c> and Polecat's <c>PolecatComplianceKnownGaps</c>.
/// </summary>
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
