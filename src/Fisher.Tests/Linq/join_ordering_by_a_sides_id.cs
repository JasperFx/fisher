using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

public sealed class JoinOrderItem
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public Guid? ParentId { get; set; }
}

public sealed record JoinOrderRow(JoinOrderItem Item, string? ParentCode);

public sealed record JoinOrderChildRow(string Code, Guid? ChildId);

/// <summary>
///     marten#6318 (chrisbbe's marten#6324), checked on Fisher for 2.2: ordering joined rows by a side's Id referenced a
///     column that side's CTE did not select. Fisher's join SQL is built differently, and these pin that it orders by
///     either side's Id. A Guid id is lowercase canonical TEXT, so it orders as that text does, ordinally.
/// </summary>
public class join_ordering_by_a_sides_id : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("join_ordering_by_id");
    private DocumentStore _store = null!;
    private JoinOrderItem[] _items = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string textOrder(Guid id) => id.ToString();

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
        });

        var parent = new JoinOrderItem { Id = Guid.NewGuid(), Code = "17" };
        _items =
        [
            parent,
            new JoinOrderItem { Id = Guid.NewGuid(), Code = "1700", ParentId = parent.Id },
            new JoinOrderItem { Id = Guid.NewGuid(), Code = "17", ParentId = parent.Id },
            new JoinOrderItem { Id = Guid.NewGuid(), Code = "19" }
        ];

        await using var session = _store.LightweightSession();
        session.Store(_items);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task order_by_outer_id_after_left_join()
    {
        await using var query = _store.QuerySession();

        var rows = await query.Query<JoinOrderItem>()
            .LeftJoin(query.Query<JoinOrderItem>(), c => c.ParentId, p => (Guid?)p.Id,
                (c, p) => new JoinOrderRow(c, p == null ? null : p.Code))
            .OrderBy(r => r.Item.Id)
            .ToListAsync(Token);

        rows.Select(r => r.Item.Id).ShouldBe(_items.Select(x => x.Id).OrderBy(textOrder, StringComparer.Ordinal));
    }

    [Fact]
    public async Task then_by_outer_id_descending_with_paging_after_left_join()
    {
        await using var query = _store.QuerySession();

        var rows = await query.Query<JoinOrderItem>()
            .LeftJoin(query.Query<JoinOrderItem>(), c => c.ParentId, p => (Guid?)p.Id,
                (c, p) => new JoinOrderRow(c, p == null ? null : p.Code))
            .OrderBy(r => r.Item.Code).ThenByDescending(r => r.Item.Id)
            .Skip(1).Take(2)
            .ToListAsync(Token);

        var expected = _items.OrderBy(x => x.Code, StringComparer.Ordinal)
            .ThenByDescending(x => textOrder(x.Id), StringComparer.Ordinal)
            .Skip(1).Take(2).Select(x => x.Id);
        rows.Select(r => r.Item.Id).ShouldBe(expected);
    }

    /// <remarks>
    ///     An inner join here: Fisher runs a join's result selector over the materialized documents, so a left join's
    ///     selector has to guard the missing side, and a conditional is refused as an ordering key, by name.
    /// </remarks>
    [Fact]
    public async Task order_by_inner_id_when_the_inner_key_is_not_id()
    {
        await using var query = _store.QuerySession();

        var rows = await query.Query<JoinOrderItem>()
            .Join(query.Query<JoinOrderItem>(), p => (Guid?)p.Id, c => c.ParentId,
                (p, c) => new JoinOrderChildRow(p.Code, c.Id))
            .OrderBy(r => r.ChildId)
            .ToListAsync(Token);

        rows.Select(r => r.ChildId)
            .ShouldBe(_items.Where(x => x.ParentId != null).OrderBy(x => textOrder(x.Id), StringComparer.Ordinal)
                .Select(x => (Guid?)x.Id));
    }
}
