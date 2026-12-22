using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

public class Shipment
{
    public Guid Id { get; set; }
    public string Region { get; set; } = "";
    public string Carrier { get; set; } = "";
    public bool Late { get; set; }
    public int? Damaged { get; set; }
}

/// <summary>
///     fisher#490, from marten#5625. <c>g.Count(predicate)</c> and <c>g.LongCount()</c> used to reach
///     <c>Compile()</c> still naming the group, and surfaced an error about a variable the caller never
///     wrote.
/// </summary>
public class grouped_count_predicates : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("grouped-count");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Shipment>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();

        foreach (var (region, carrier, late, damaged) in new (string, string, bool, int?)[]
                 {
                     ("north", "fast", true, null),
                     ("north", "fast", false, 2),
                     ("north", "slow", true, null),
                     ("south", "slow", false, null)
                 })
        {
            session.Store(new Shipment
            {
                Id = Guid.NewGuid(), Region = region, Carrier = carrier, Late = late, Damaged = damaged
            });
        }

        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    /// <summary>
    ///     The value binds, and the select list's parameter lands ahead of the <c>WHERE</c>'s, which is
    ///     the order they have to reach the command in.
    /// </summary>
    [Fact]
    public async Task a_captured_value_binds_alongside_a_where()
    {
        var carrier = "fast";
        var excluded = "south";

        await using var session = _store.QuerySession();

        var query = session.Query<Shipment>().Where(x => x.Region != excluded).GroupBy(x => x.Region)
            .Select(g => new { g.Key, Fast = g.Count(x => x.Carrier == carrier) });

        session.ToSql(query).ShouldNotContain("fast");

        var row = (await query.ToListAsync(Token)).Single();

        row.Key.ShouldBe("north");
        row.Fast.ShouldBe(2);
    }

    [Fact]
    public async Task counting_the_groups_of_a_filtered_projection()
    {
        await using var session = _store.QuerySession();

        var groups = await session.Query<Shipment>().GroupBy(x => x.Region)
            .Select(g => new { g.Key, Late = g.Count(x => x.Late) })
            .CountAsync(Token);

        groups.ShouldBe(2);
    }

    [Fact]
    public async Task ordering_by_a_filtered_count_is_refused_rather_than_ignored()
    {
        await using var session = _store.QuerySession();

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Shipment>()
            .GroupBy(x => x.Region)
            .OrderBy(g => g.Count(x => x.Late))
            .Select(g => new { g.Key, Late = g.Count(x => x.Late) })
            .ToListAsync(Token));
    }

    [Fact]
    public async Task any_other_call_over_the_group_is_refused_by_name()
    {
        await using var session = _store.QuerySession();

        var first = await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Shipment>()
            .GroupBy(x => x.Region).Select(g => new { g.Key, One = g.First() }).ToListAsync(Token));
        first.Message.ShouldContain("'First'");

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Shipment>()
            .GroupBy(x => x.Region).Select(g => new { g.Key, Any = g.Any() }).ToListAsync(Token));

        var whole = await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<Shipment>()
            .GroupBy(x => x.Region).Select(g => new { g.Key, Group = g }).ToListAsync(Token));
        whole.Message.ShouldContain("The group itself");
    }
}
