using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

/// <summary>
///     <c>Select</c> projections, <c>Distinct</c> and <c>DistinctBy</c> — fisher#23.
/// </summary>
/// <remarks>
///     The point of the feature is that a projection reads columns rather than documents, so the
///     tests that matter are the ones about <em>which</em> columns: that only the members reached in
///     the lambda become columns, that a member reached twice becomes one, and that the values come
///     back through the same conversions a document read uses.
/// </remarks>
public class projecting_queries : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("projections");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Catch>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(TestContext.Current.CancellationToken);

        await using var session = _store.LightweightSession();
        session.Store(new Catch { Species = "Trout", Angler = "Frodo", Weight = 3, Fee = 12.50m, Rating = Rating.Poor, LandedAt = At(1), Water = new Water { Name = "Brandywine" } });
        session.Store(new Catch { Species = "Pike", Angler = "Sam", Weight = 11, Fee = 4.25m, Rating = Rating.Good, LandedAt = At(2), Water = new Water { Name = "Brandywine" } });
        session.Store(new Catch { Species = "Trout", Angler = "Merry", Weight = 7, Fee = 30.00m, Rating = Rating.Excellent, LandedAt = At(3), Water = new Water { Name = "Withywindle" } });
        session.Store(new Catch { Species = "Chub", Angler = "Pippin", Weight = 2, Fee = 1.25m, Rating = Rating.Good, LandedAt = At(4), Water = new Water { Name = "Withywindle" } });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static DateTimeOffset At(int day) => new(2026, 8, day, 9, 0, 0, TimeSpan.Zero);

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private IQuerySession Session() => _store.LightweightSession();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- scalar projection ----

    // ---- shaped projections ----

    /// <summary>
    ///     fisher#800: a collection's <c>Count</c>, an array's <c>Length</c> and a dictionary's <c>Count</c> in a
    ///     projection are the stored entries. A Count used to resolve as a member called count inside the array and
    ///     read back as 0.
    /// </summary>
    [Fact]
    public async Task a_collections_count_and_an_arrays_length_are_projected()
    {
        await using var session = _store.LightweightSession();
        session.Store(new Catch
        {
            Species = "Grayling", Angler = "Bilbo", Flies = ["dun", "olive"], Lures = ["spoon"],
            Tally = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 }
        });
        await session.SaveChangesAsync(Token);

        var rows = await session.Query<Catch>().Where(x => x.Angler == "Bilbo" || x.Angler == "Frodo")
            .OrderBy(x => x.Angler)
            .Select(x => new { x.Angler, Flies = x.Flies.Count, Lures = x.Lures.Length, Tally = x.Tally.Count })
            .ToListAsync(Token);

        rows.ShouldBe([
            new { Angler = "Bilbo", Flies = 2, Lures = 1, Tally = 3 },
            new { Angler = "Frodo", Flies = 0, Lures = 0, Tally = 0 }
        ]);
    }

    /// <summary>
    ///     fisher#800: a negative index into a collection inside a projection is refused, as it is in a Where or an
    ///     OrderBy. It used to be translated.
    /// </summary>
    [Fact]
    public async Task a_negative_index_in_a_projection_is_refused()
    {
        var index = -1;
        await using var session = Session();

        await Should.ThrowAsync<BadLinqExpressionException>(
            () => session.Query<Catch>().Select(x => x.Flies[index]).ToListAsync(Token));
    }

    /// <summary>
    ///     fisher#800: an ordering with a comparer used to fail with an <see cref="InvalidCastException" />. A key that
    ///     reads nothing from the row ties every row whatever the comparer says, so it is dropped and the next key
    ///     decides; a key over the row is refused, because SQLite orders the stored values and would ignore it.
    /// </summary>
    [Fact]
    public async Task an_ordering_with_a_comparer_is_dropped_or_refused()
    {
        await using var session = Session();

        (await session.Query<Catch>().OrderBy(x => Closed, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Angler)
                .Select(x => x.Angler).ToListAsync(Token))
            .ShouldBe(["Frodo", "Merry", "Pippin", "Sam"]);

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Catch>()
            .OrderBy(x => x.Angler, StringComparer.OrdinalIgnoreCase).ToListAsync(Token));
        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Catch>()
            .OrderBy(x => x.Weight).ThenBy(x => x.Angler, StringComparer.OrdinalIgnoreCase).ToListAsync(Token));
    }

    /// <summary>
    ///     Only the member accesses become columns; everything around them runs in .NET, per row. That
    ///     is a deliberate boundary — see <c>SelectProjection</c> — and it means a projection can be any
    ///     C# expression without any of it needing to be translatable.
    /// </summary>
    [Fact]
    public async Task computation_around_the_members_runs_in_dotnet()
    {
        await using var session = Session();

        (await session.Query<Catch>().Where(x => x.Angler == "Sam")
            .Select(x => $"{x.Angler} caught a {x.Species}").ToListAsync(Token))
            .ShouldBe(["Sam caught a Pike"]);

        (await session.Query<Catch>().Where(x => x.Angler == "Sam")
            .Select(x => x.Weight * 2).ToListAsync(Token)).ShouldBe([22]);
    }

    /// <summary>
    ///     A member reached twice is one column, not two.
    /// </summary>
    [Fact]
    public async Task repeated_members_are_selected_once()
    {
        await using var session = Session();

        var rows = await session.Query<Catch>().Where(x => x.Angler == "Sam")
            .Select(x => new { Half = x.Weight / 2, Double = x.Weight * 2 }).ToListAsync(Token);

        rows[0].Half.ShouldBe(5);
        rows[0].Double.ShouldBe(22);

        // Asserted on the analyzer directly, because the result above is the same either way — two
        // columns holding the same value would compute the same answer while reading twice as much.
        var projection = Fisher.Linq.Parsing.SelectProjection.For(
            (System.Linq.Expressions.Expression<Func<Catch, object>>)(x => new { A = x.Weight, B = x.Weight }),
            new Fisher.Linq.Members.MemberFactory(_store.Options, _store.Options.Schema.MappingFor(typeof(Catch))));

        projection.Locators.Length.ShouldBe(1);
    }

    // ---- composition with everything else ----

    // ---- Distinct ----

    /// <summary>
    ///     Over whole documents DISTINCT would compare serialized JSON byte for byte. Refused, with
    ///     <c>DistinctBy</c> named as the operator that was meant.
    /// </summary>
    [Fact]
    public async Task distinct_without_a_projection_is_refused_by_name()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().Distinct().ToListAsync(Token));

        exception.Message.ShouldContain("DistinctBy");
    }

    // ---- DistinctBy ----

    [Fact]
    public async Task distinct_by_after_a_projection_is_refused_by_name()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().Select(x => x.Species).DistinctBy(x => x).ToListAsync(Token));

        exception.Message.ShouldContain("Distinct()");
    }

    // ---- refusals ----

    [Fact]
    public async Task two_selects_are_refused_by_name()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().Select(x => x.Angler).Select(x => x.Length).ToListAsync(Token));

        exception.Message.ShouldContain("one Select");
    }

    /// <summary>
    ///     <c>json_extract</c> yields SQL NULL for an absent key, and the compiled projection unboxes
    ///     each value to its declared type — so without a default for a non-nullable value type this is
    ///     a <see cref="NullReferenceException" /> from inside generated code, naming nothing.
    /// </summary>
    [Fact]
    public async Task a_null_column_becomes_the_default_rather_than_throwing()
    {
        await using var session = Session();

        (await session.Query<Catch>().Where(x => x.Angler == "Sam")
            .Select(x => x.Absent).ToListAsync(Token)).ShouldBe([0]);

        (await session.Query<Catch>().Where(x => x.Angler == "Sam")
            .Select(x => new { x.Angler, x.Absent }).ToListAsync(Token))[0].Absent.ShouldBe(0);
    }

    [Fact]
    public async Task a_projection_of_constants_only_is_refused()
    {
        await using var session = Session();

        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().Select(x => 1).ToListAsync(Token));
    }

    public enum Rating
    {
        Poor,
        Good,
        Excellent
    }

    public class Water
    {
        public string Name { get; set; } = "";
    }

    public class Catch
    {
        public Guid Id { get; set; }
        public string Species { get; set; } = "";
        public string Angler { get; set; } = "";
        public int Weight { get; set; }
        public decimal Fee { get; set; }
        public Rating Rating { get; set; }
        public DateTimeOffset LandedAt { get; set; }
        public Water Water { get; set; } = new();

        /// <summary>Never serialized, so <c>json_extract</c> yields SQL NULL for it.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public int Absent { get; set; }

        public List<string> Flies { get; set; } = [];
        public string[] Lures { get; set; } = [];
        public Dictionary<string, int> Tally { get; set; } = [];
    }

    private static readonly string Closed = "same for every row";

    public record Summary(string Angler, int Weight);

    public class Card
    {
        public string Who { get; set; } = "";
        public string What { get; set; } = "";
    }
}
