using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

/// <summary>
///     <c>GroupBy</c>, the <c>Select</c> over a group, and <c>HAVING</c> — fisher#24.
/// </summary>
/// <remarks>
///     The trap this feature was expected to have does not exist. SQLite permits a bare
///     non-aggregated column in a <c>GROUP BY</c> select and picks an arbitrary row for it, where
///     T-SQL rejects the query — so a query that errors on Polecat would silently return arbitrary
///     data here, and the plan was to validate it in the parser. It turns out to be unreachable: the
///     <c>Select</c>'s parameter is the <em>grouping</em>, so there is no ungrouped member in scope to
///     select. The type system does the validation for free.
/// </remarks>
public class grouping_queries : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("grouping");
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
        session.Store(new Catch { Species = "Trout", Weight = 3, Fee = 12.50m, LandedAt = At(1) });
        session.Store(new Catch { Species = "Trout", Weight = 7, Fee = 30.00m, LandedAt = At(3), Water = "River" });
        session.Store(new Catch { Species = "Trout", Weight = 5, Fee = 2.50m, LandedAt = At(5), Water = "River" });
        session.Store(new Catch { Species = "Pike", Weight = 11, Fee = 4.25m, LandedAt = At(2) });
        session.Store(new Catch { Species = "Pike", Weight = 9, Fee = 5.75m, LandedAt = At(6), Water = "River" });
        session.Store(new Catch { Species = "Chub", Weight = 2, Fee = 1.25m, LandedAt = At(4) });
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

    // ---- the shapes ----

    /// <summary>
    ///     A grouped projection goes through the same conversions everything else does, so a key that
    ///     is a timestamp comes back as one.
    /// </summary>
    [Fact]
    public async Task a_group_key_that_is_not_a_string()
    {
        await using var session = Session();

        var rows = await session.Query<Catch>()
            .GroupBy(x => x.LandedAt)
            .OrderBy(g => g.Key)
            .Select(g => new { When = g.Key, Count = g.Count() })
            .ToListAsync(Token);

        rows.Count.ShouldBe(6);
        rows[0].When.ShouldBe(At(1));
    }

    [Fact]
    public async Task a_constructor_over_a_group()
    {
        await using var session = Session();

        (await session.Query<Catch>().GroupBy(x => x.Species)
            .OrderBy(g => g.Key).Select(g => new Tally(g.Key, g.Count())).ToListAsync(Token))
            .Select(x => x.Species).ShouldBe(["Chub", "Pike", "Trout"]);
    }

    // ---- composition ----

    /// <summary>
    ///     Ordering a grouped query by an aggregate is the reason the feature is usually reached for.
    /// </summary>
    [Fact]
    public async Task ordering_by_an_aggregate()
    {
        await using var session = Session();

        (await session.Query<Catch>().GroupBy(x => x.Species)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.Key).ToListAsync(Token)).ShouldBe(["Trout", "Pike", "Chub"]);
    }

    [Fact]
    public async Task grouping_composes_with_paging_and_the_terminals()
    {
        await using var session = Session();

        (await session.Query<Catch>().GroupBy(x => x.Species)
            .OrderBy(g => g.Key).Take(2).Select(g => g.Key).ToListAsync(Token))
            .ShouldBe(["Chub", "Pike"]);

        (await session.Query<Catch>().GroupBy(x => x.Species).Select(g => g.Key)
            .CountAsync(Token)).ShouldBe(3);

        (await session.Query<Catch>().GroupBy(x => x.Species)
            .Where(g => g.Count() > 5).Select(g => g.Key).AnyAsync(Token)).ShouldBeFalse();

        (await session.Query<Catch>().GroupBy(x => x.Species)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstAsync(Token)).ShouldBe("Trout");
    }

    // ---- refusals ----

    [Fact]
    public async Task a_group_by_without_a_select_is_refused_by_name()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().GroupBy(x => x.Species).CountAsync(Token));

        exception.Message.ShouldContain("needs a Select");
    }

    [Fact]
    public async Task the_element_selector_overload_is_refused_by_name()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().GroupBy(x => x.Species, x => x.Weight)
                .Select(g => g.Key).ToListAsync(Token));

        exception.Message.ShouldContain("single key selector");
    }

    [Fact]
    public async Task a_having_that_is_not_about_the_group_is_refused_by_name()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().GroupBy(x => x.Species)
                .Where(g => g.Key.Length > 100 && g.Count() > 0)
                .Select(g => g.Key).ToListAsync(Token));

        exception.Message.ShouldContain("is the group's key or an aggregate over it");
    }

    /// <summary>
    ///     The same two guards the query-level aggregates apply, because SQLite's <c>sum()</c> over a
    ///     non-number returns 0 rather than failing.
    /// </summary>
    [Fact]
    public async Task summing_a_non_numeric_member_over_a_group_is_refused()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<Catch>().GroupBy(x => x.Species)
                .Select(g => new { g.Key, Total = g.Sum(x => (int)x.Rating) })
                .ToListAsync(Token));

        exception.Message.ShouldContain("not a number");
    }

    /// <summary>
    ///     A NULL column — an absent JSON key, or an aggregate over a group that matched nothing —
    ///     unboxes to the projection's declared type. Without a default for a non-nullable value type
    ///     that is a NullReferenceException from inside generated code, naming nothing.
    /// </summary>
    [Fact]
    public async Task a_null_column_becomes_the_default_rather_than_throwing()
    {
        await using var session = Session();

        var rows = await session.Query<Catch>().GroupBy(x => x.Species)
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key, Missing = g.Sum(x => x.Absent) })
            .ToListAsync(Token);

        rows.Select(x => x.Missing).ShouldAllBe(x => x == 0);
    }

    // ---- fisher#804: a composite key ----

    private async Task<List<Catch>> AllAsync(IQuerySession session) => (await session.Query<Catch>().ToListAsync(Token)).ToList();

    [Fact]
    public async Task a_composite_key_projected_whole()
    {
        await using var session = Session();
        var all = await AllAsync(session);

        var rows = await session.Query<Catch>()
            .GroupBy(x => new { x.Species, x.Water })
            .Select(g => new { g.Key, Count = g.Count(), Heaviest = g.Max(x => x.Weight) })
            .ToListAsync(Token);

        rows.OrderBy(x => x.Key.Species).ThenBy(x => x.Key.Water).ShouldBe(all
            .GroupBy(x => new { x.Species, x.Water })
            .Select(g => new { g.Key, Count = g.Count(), Heaviest = g.Max(x => x.Weight) })
            .OrderBy(x => x.Key.Species).ThenBy(x => x.Key.Water));
    }

    [Fact]
    public async Task a_having_and_an_ordering_on_a_member_of_a_composite_key()
    {
        await using var session = Session();

        var rows = await session.Query<Catch>()
            .GroupBy(x => new { x.Species, x.Water })
            .Where(g => g.Key.Water == "River")
            .OrderBy(g => g.Key.Species)
            .Select(g => new Tally(g.Key.Species, g.Count()))
            .ToListAsync(Token);

        rows.ShouldBe([new Tally("Pike", 1), new Tally("Trout", 2)]);
    }

    [Fact]
    public async Task a_value_tuple_key()
    {
        await using var session = Session();

        var rows = await session.Query<Catch>()
            .GroupBy(x => new ValueTuple<string, string>(x.Species, x.Water))
            .Select(g => new { Species = g.Key.Item1, Water = g.Key.Item2, Count = g.Count() })
            .OrderByDescending(x => x.Count).ThenBy(x => x.Species).ThenBy(x => x.Water)
            .ToListAsync(Token);

        rows.Select(x => $"{x.Species}/{x.Water}/{x.Count}")
            .ShouldBe(["Trout/River/2", "Chub/Lake/1", "Pike/Lake/1", "Pike/River/1", "Trout/Lake/1"]);
    }

    [Fact]
    public async Task a_decimal_member_of_a_composite_key_reads_back_exactly()
    {
        await using var session = Session();
        var all = await AllAsync(session);

        var rows = await session.Query<Catch>()
            .GroupBy(x => new { x.Species, x.Fee })
            .Select(g => new { g.Key.Species, g.Key.Fee, Count = g.Count() })
            .ToListAsync(Token);

        rows.Select(x => (x.Species, x.Fee, x.Count)).OrderBy(x => x.Fee)
            .ShouldBe(all.Select(x => (x.Species, x.Fee, 1)).OrderBy(x => x.Fee));
    }

    [Fact]
    public async Task a_computed_member_of_a_composite_key_is_refused()
    {
        await using var session = Session();

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Catch>()
            .GroupBy(x => new { x.Species, Heavy = x.Weight > 4 })
            .Select(g => new { g.Key.Species, Count = g.Count() })
            .ToListAsync(Token));
    }

    [Fact]
    public async Task ordering_by_a_whole_composite_key_is_refused()
    {
        await using var session = Session();

        var exception = await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Catch>()
            .GroupBy(x => new { x.Species, x.Water })
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key.Species, Count = g.Count() })
            .ToListAsync(Token));

        exception.Message.ShouldContain("g.Key");
    }

    public class Catch
    {
        public Guid Id { get; set; }
        public string Species { get; set; } = "";
        public int Weight { get; set; }
        public decimal Fee { get; set; }
        public DateTimeOffset LandedAt { get; set; }
        public Rating Rating { get; set; }
        public string Water { get; set; } = "Lake";

        /// <summary>
        ///     Never serialized, so <c>json_extract</c> yields SQL NULL for it — which is the shape an
        ///     absent key has, and the one that unboxes badly.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public int Absent { get; set; }
    }

    public enum Rating
    {
        Poor,
        Good
    }

    public record Tally(string Species, int Count);
}
