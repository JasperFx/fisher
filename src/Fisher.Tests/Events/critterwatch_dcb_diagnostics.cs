using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events;

public record CourseTag(Guid Value);

public record SeatNumber(int Value);

public record CourseCapacityChanged(int Seats);

public record StudentEnrolled(string Name);

/// <summary>
///     fisher#706, #707 and jasperfx#1317, what the shared suites leave to the store: the shape of the failure path's
///     reads, that only a moved condition is reported, a boundary moved without a new event, an integer tag's value
///     order, and that a read which did not ask for tags is left alone.
/// </summary>
public class critterwatch_dcb_diagnostics : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("critterwatch-dcb");
    private readonly CourseTag _course = new(Guid.NewGuid());
    private readonly HarborTag _student = new(Guid.NewGuid());
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.AddEventType<CourseCapacityChanged>();
            options.Events.AddEventType<StudentEnrolled>();
            options.Events.RegisterTagType<CourseTag>("course");
            options.Events.RegisterTagType<HarborTag>("student");
            options.Events.RegisterTagType<SeatNumber>("seat");
        });
        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<long> AppendAsync(object data, params object[] tags)
    {
        await using var session = _store.LightweightSession();
        var built = session.Events.BuildEvent(data);
        foreach (var tag in tags) built.WithTag(tag);
        session.Events.StartStream(Guid.NewGuid(), built);
        await session.SaveChangesAsync(Token);

        return built.Sequence;
    }

    private EventTagQuery Boundary => new EventTagQuery().Or<CourseTag>(_course).Or<HarborTag>(_student);

    [Fact]
    public async Task only_the_condition_that_moved_is_reported_and_the_message_names_it()
    {
        await AppendAsync(new StudentEnrolled("Ada"), _course, _student);

        await using var session = _store.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<HarborLog>(Boundary, Token);

        var moved = await AppendAsync(new CourseCapacityChanged(30), _course);

        var mine = session.Events.BuildEvent(new StudentEnrolled("Grace"));
        mine.WithTag(_student);
        boundary.AppendOne(mine);

        var ex = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync(Token));

        ex.ConflictingSequence.ShouldBe(moved);
        var typeName = _store.Options.EventGraph.EventMappingFor(typeof(CourseCapacityChanged)).EventTypeName;
        ex.ConflictingEventType.ShouldBe(typeName);
        ex.ConflictingTags.ShouldBe([new EventTag(typeof(CourseTag), _course)]);
        ex.Message.ShouldContain(typeName);
        ex.Message.ShouldContain($"sequence {moved}");
        ex.Message.ShouldContain(_course.Value.ToString());
        ex.Message.ShouldNotContain(_student.Value.ToString());
    }

    [Fact]
    public async Task a_boundary_moved_by_a_tombstone_has_no_conflicting_event()
    {
        var streamId = Guid.NewGuid();
        await using (var seed = _store.LightweightSession())
        {
            var built = seed.Events.BuildEvent(new StudentEnrolled("Ada"));
            built.WithTag(_course);
            seed.Events.StartStream(streamId, built);
            await seed.SaveChangesAsync(Token);
        }

        await using var session = _store.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<HarborLog>(Boundary, Token);

        await using (var other = _store.LightweightSession())
        {
            other.Events.TombstoneStream(streamId);
            await other.SaveChangesAsync(Token);
        }

        var mine = session.Events.BuildEvent(new StudentEnrolled("Grace"));
        mine.WithTag(_student);
        boundary.AppendOne(mine);

        var ex = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync(Token));

        ex.ConflictingSequence.ShouldBeNull();
        ex.ConflictingTags.ShouldBeEmpty();
        ex.Message.ShouldStartWith("DCB consistency violation: new events matching the tag query");
    }

    [Fact]
    public async Task a_read_that_does_not_ask_for_tags_leaves_them_null()
    {
        await AppendAsync(new StudentEnrolled("Ada"), _course, _student);

        await using var session = _store.QuerySession();
        var events = await session.Events.QueryByTagsAsync(new EventTagQuery().Or<CourseTag>(_course), Token);

        events.Single().Tags.ShouldBeNull();
    }

    [Fact]
    public async Task tags_read_back_include_the_ones_that_did_not_select_the_event()
    {
        await AppendAsync(new StudentEnrolled("Ada"), _course, _student, new SeatNumber(7));
        await AppendAsync(new StudentEnrolled("Untagged"));

        await using var session = _store.QuerySession();
        var events = await session.Events.QueryByTagsAsync(new EventTagQuery().Or<CourseTag>(_course), true, Token);

        events.Single().Tags!.ShouldBe(
            [new EventTag(typeof(CourseTag), _course), new EventTag(typeof(HarborTag), _student),
             new EventTag(typeof(SeatNumber), new SeatNumber(7))], ignoreOrder: true);

        var page = await session.Events.QueryEventsAsync(new EventQuery { IncludeTags = true }, Token);
        page.Events.Single(x => x.Data is StudentEnrolled { Name: "Untagged" }).Tags.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_integer_tag_lists_its_values_in_numeric_order()
    {
        foreach (var seat in new[] { 10, 9, 100, 9 })
        {
            await AppendAsync(new StudentEnrolled("Seat " + seat), new SeatNumber(seat));
        }

        var database = (IEventDatabase)_store.Database;

        var first = await database.FetchTagValuesAsync(new TagValueQuery("seat") { PageSize = 2 }, Token);
        first.Values.Select(x => x.Value).ShouldBe(["9", "10"]);
        first.Values[0].EventCount.ShouldBe(2);
        first.NextAfter.ShouldBe("10");

        var second = await database.FetchTagValuesAsync(
            new TagValueQuery("SeatNumber") { PageSize = 2, After = first.NextAfter }, Token);
        second.Values.Select(x => x.Value).ShouldBe(["100"]);
        second.NextAfter.ShouldBeNull();

        var prefixed = await database.FetchTagValuesAsync(new TagValueQuery("seat") { Prefix = "1" }, Token);
        prefixed.Values.Select(x => x.Value).ShouldBe(["10", "100"]);
    }
}
