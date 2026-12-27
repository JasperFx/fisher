using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Events;

public record SingleCourseTag(Guid Value);

public record SingleCourseJoined(string Name);

[BoundaryAggregate]
public class SingleCourseRoster
{
    public List<string> Names { get; } = [];

    public void Apply(SingleCourseJoined e) => Names.Add(e.Name);
}

/// <summary>
///     Parity check for marten#6485: with single event tenancy, sessions opened for two tenant ids read the same
///     events, so a DCB boundary fetched in one has to conflict with an append made through a boundary in the
///     other. Marten keyed its tag-version rows by the session's tenant, so the check covered less than the read
///     and both saves committed.
/// </summary>
public class marten_parity_6485_single_tenancy_dcb_tag_versions : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("marten-6485");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.TenancyStyle = TenancyStyle.Single;
            options.Events.AddEventType<SingleCourseJoined>();
            options.Events.RegisterTagType<SingleCourseTag>("single_course");
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task SeedAsync(SingleCourseTag course)
    {
        await using var seed = _store.LightweightSession();
        var e = seed.Events.BuildEvent(new SingleCourseJoined("Ann"));
        e.WithTag(course);
        seed.Events.Append(Guid.NewGuid(), e);
        await seed.SaveChangesAsync(Token);
    }

    private static void AppendThrough(IDocumentSession session, IEventBoundary<SingleCourseRoster> boundary,
        SingleCourseTag course, string name)
    {
        var e = session.Events.BuildEvent(new SingleCourseJoined(name));
        e.WithTag(course);
        boundary.AppendOne(e);
    }

    [Theory]
    [InlineData("red", "blue")]
    [InlineData("red", "red")]
    public async Task sessions_conflict_on_a_boundary_over_the_same_events(string firstTenant, string secondTenant)
    {
        var course = new SingleCourseTag(Guid.NewGuid());
        await SeedAsync(course);

        var query = new EventTagQuery().Or(course);

        await using var first = _store.LightweightSession(firstTenant);
        await using var second = _store.LightweightSession(secondTenant);

        var firstBoundary = await first.Events.FetchForWritingByTags<SingleCourseRoster>(query, Token);
        var secondBoundary = await second.Events.FetchForWritingByTags<SingleCourseRoster>(query, Token);

        // Single tenancy: both read the same events
        firstBoundary.Events.Count.ShouldBe(1);
        secondBoundary.Events.Count.ShouldBe(1);

        AppendThrough(first, firstBoundary, course, "Bob");
        await first.SaveChangesAsync(Token);

        AppendThrough(second, secondBoundary, course, "Cid");
        await Should.ThrowAsync<DcbConcurrencyException>(() => second.SaveChangesAsync(Token));
    }
}
