using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

public class ClosedConditionTarget
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public int? Maybe { get; set; }
    public DateTime Date { get; set; }
}

/// <summary>
///     fisher#804, the shapes taken from it: <c>Equals()</c> as a method call, and a condition that names no row (a
///     captured nullable's <c>HasValue</c>, a captured flag, a static collection's <c>Contains</c> of a constant),
///     decided before the query runs. The shared <c>LinqWhereCompliance</c> / <c>LinqDateCompliance</c> facts cover the
///     common shapes; these pin the edges a store-specific translation could get wrong.
/// </summary>
public class equals_calls_and_closed_conditions : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("closed-conditions");
    private DocumentStore _store = null!;

    private static readonly DateTime Start = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);

    private static readonly List<ClosedConditionTarget> Targets =
    [
        new() { Id = Guid.NewGuid(), Number = 1, Maybe = 1, Date = Start.AddDays(1) },
        new() { Id = Guid.NewGuid(), Number = 2, Maybe = null, Date = Start.AddDays(2) },
        new() { Id = Guid.NewGuid(), Number = 3, Maybe = 3, Date = Start.AddDays(3) }
    ];

    private static readonly int[] KnownNumbers = [2, 3];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<ClosedConditionTarget>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();
        foreach (var target in Targets) session.Store(target);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<int[]> NumbersWhere(System.Linq.Expressions.Expression<Func<ClosedConditionTarget, bool>> predicate)
    {
        await using var session = _store.QuerySession();
        var numbers = await session.Query<ClosedConditionTarget>().Where(predicate).OrderBy(x => x.Number)
            .Select(x => x.Number).ToListAsync(Token);

        // LINQ to Objects is the oracle
        numbers.ShouldBe(Targets.AsQueryable().Where(predicate).OrderBy(x => x.Number).Select(x => x.Number).ToList());
        return numbers.ToArray();
    }

    /// <summary>
    ///     The call is the operator, null semantics included: since fisher#803 LINQ follows SQL's null semantics, so
    ///     <c>!(x.Maybe == 3)</c> leaves out the row whose <c>Maybe</c> is null, and <c>!x.Maybe.Equals(3)</c> does too.
    /// </summary>
    [Fact]
    public async Task equals_on_a_nullable_member_follows_the_operator()
    {
        int? three = 3;
        (await NumbersWhere(x => x.Maybe.Equals(three))).ShouldBe([3]);

        await using var session = _store.QuerySession();
        var byOperator = await session.Query<ClosedConditionTarget>().Where(x => !(x.Maybe == three))
            .OrderBy(x => x.Number).Select(x => x.Number).ToListAsync(Token);
        var byEquals = await session.Query<ClosedConditionTarget>().Where(x => !x.Maybe.Equals(three))
            .OrderBy(x => x.Number).Select(x => x.Number).ToListAsync(Token);

        byEquals.ShouldBe(byOperator);
        byEquals.ShouldBe([1]);
    }

    [Fact]
    public async Task equals_on_a_date_and_a_guid()
    {
        var pivot = Start.AddDays(2);
        (await NumbersWhere(x => x.Date.Equals(pivot))).ShouldBe([2]);

        var id = Targets[0].Id;
        (await NumbersWhere(x => x.Id.Equals(id))).ShouldBe([1]);
    }

    [Fact]
    public async Task equals_over_an_object_of_another_type_is_still_refused()
    {
        await using var session = _store.QuerySession();

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<ClosedConditionTarget>()
            .Where(x => x.Number.Equals((object)"3")).ToListAsync(Token));
    }

    [Fact]
    public async Task a_captured_flag_and_a_static_contains_are_decided_before_the_query()
    {
        var everything = true;
        (await NumbersWhere(x => everything || x.Number == 1)).ShouldBe([1, 2, 3]);
        (await NumbersWhere(x => !everything && x.Number == 1)).ShouldBe([]);
        (await NumbersWhere(x => KnownNumbers.Contains(1) || x.Number > 2)).ShouldBe([3]);
        (await NumbersWhere(x => KnownNumbers.Contains(2) && x.Number < 3)).ShouldBe([1, 2]);
    }

    [Fact]
    public async Task a_static_collection_containing_a_member_is_still_an_in_list()
    {
        (await NumbersWhere(x => KnownNumbers.Contains(x.Number))).ShouldBe([2, 3]);
        (await NumbersWhere(x => !KnownNumbers.Contains(x.Number))).ShouldBe([1]);
    }
}
