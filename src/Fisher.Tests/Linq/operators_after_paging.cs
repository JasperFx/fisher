using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

public class PageTarget
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
}

public class PageCustomer
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class PageOrder
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public int Quantity { get; set; }
}

/// <summary>
///     An operator after <c>Take</c>/<c>Skip</c> applies to the page — fisher#589.
/// </summary>
/// <remarks>
///     LINQ to Objects over the same rows is the oracle throughout. Before #589, <c>Take</c>/<c>Skip</c>
///     overwrote the statement's paging and every later operator was folded into the same statement,
///     so it ran before the LIMIT: a <c>Where</c> filtered the table and then took the page, and a
///     second <c>Take</c> or <c>Skip</c> replaced the first.
/// </remarks>
public class operators_after_paging : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("after-paging");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Number is unique, so ordering by it is total; Category has ties, which is what a re-sort's
    // tie-breaking needs.
    private static readonly List<PageTarget> Targets =
    [
        new() { Id = Guid.NewGuid(), Number = 3, Name = "delta", Category = "b" },
        new() { Id = Guid.NewGuid(), Number = 1, Name = "alpha", Category = "a" },
        new() { Id = Guid.NewGuid(), Number = 5, Name = "echo", Category = "b" },
        new() { Id = Guid.NewGuid(), Number = 2, Name = "charlie", Category = "c" },
        new() { Id = Guid.NewGuid(), Number = 4, Name = "bravo", Category = "a" },
        new() { Id = Guid.NewGuid(), Number = 6, Name = "foxtrot", Category = "b" }
    ];

    private static readonly List<PageCustomer> Customers =
    [
        new() { Id = Guid.NewGuid(), Name = "Ann" },
        new() { Id = Guid.NewGuid(), Name = "Bob" }
    ];

    private static readonly List<PageOrder> Orders =
    [
        new() { Id = Guid.NewGuid(), CustomerId = Customers[0].Id, Quantity = 5 },
        new() { Id = Guid.NewGuid(), CustomerId = Customers[0].Id, Quantity = 2 },
        new() { Id = Guid.NewGuid(), CustomerId = Customers[1].Id, Quantity = 9 },
        new() { Id = Guid.NewGuid(), CustomerId = Customers[1].Id, Quantity = 1 },
        new() { Id = Guid.NewGuid(), CustomerId = Customers[0].Id, Quantity = 7 }
    ];

    public record PageRow(string Name, int Quantity);

    private static IOrderedEnumerable<PageTarget> ByNumber => Targets.OrderBy(x => x.Number);

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;

            // A duplicated field is a generated column rather than a json_extract, so ordering by it
            // after the page proves the page carries every column of the table, not just `data`.
            options.Schema.For<PageTarget>().Duplicate(x => x.Name);
            options.Schema.For<PageCustomer>();
            options.Schema.For<PageOrder>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();
        foreach (var target in Targets) session.Store(target);
        foreach (var customer in Customers) session.Store(customer);
        foreach (var order in Orders) session.Store(order);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private IQueryable<PageTarget> Query(IQuerySession session)
        => session.Query<PageTarget>().OrderBy(x => x.Number);

    // ---- consecutive paging composes ----

    // ---- an operator after paging applies to the page ----

    [Fact]
    public async Task a_json_read_of_a_filtered_page()
    {
        await using var session = _store.QuerySession();

        var json = await Query(session).Take(3).Where(x => x.Number > 1).ToJsonArrayAsync(Token);

        var names = System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray()
            .Select(x => x.GetProperty("name").GetString()).ToList();

        names.ShouldBe(ByNumber.Take(3).Where(x => x.Number > 1).Select(x => x.Name));
    }

    [Fact]
    public async Task a_pager_pages_the_query_including_its_own_paging()
    {
        await using var session = _store.QuerySession();

        var page = await Query(session).Take(4).ToPagedListAsync(2, 3, Token);

        page.Select(x => x.Number).ShouldBe(ByNumber.Take(4).Skip(3).Take(3).Select(x => x.Number));
        page.TotalItemCount.ShouldBe(4);
    }

    // ---- joins compose their paging and refuse anything else after it ----

    [Fact]
    public async Task a_join_composes_its_paging()
    {
        await using var session = _store.QuerySession();

        var oracle = Customers.Join(Orders, c => c.Id, o => o.CustomerId, (c, o) => o.Quantity).Order().ToList();

        IQueryable<PageRow> Joined() => session.Query<PageCustomer>()
            .Join(session.Query<PageOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new PageRow(c.Name, o.Quantity))
            .OrderBy(x => x.Quantity);

        (await Joined().Take(4).Skip(1).ToListAsync(Token))
            .Select(x => x.Quantity).ShouldBe(oracle.Take(4).Skip(1));

        (await Joined().Take(2).Take(3).ToListAsync(Token))
            .Select(x => x.Quantity).ShouldBe(oracle.Take(2).Take(3));

        (await Joined().Take(4).Skip(1).CountAsync(Token)).ShouldBe(oracle.Take(4).Skip(1).Count());
    }

    [Fact]
    public async Task an_operator_after_a_joins_paging_is_refused()
    {
        await using var session = _store.QuerySession();

        var ex = await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<PageCustomer>()
            .Join(session.Query<PageOrder>(), c => c.Id, o => o.CustomerId, (c, o) => new { c.Name, o.Quantity })
            .OrderBy(x => x.Quantity).Take(3).Where(x => x.Quantity > 1).ToListAsync(Token));

        ex.Message.ShouldContain("'Where' after Take/Skip");
    }

    // ---- Stats over operators after paging (marten#6405) ----

    /// <summary>
    ///     marten#6405: a <c>Where</c> after the paging applies to the page (fisher#589), so <c>TotalResults</c> is
    ///     the size of the set the last <c>Take</c>/<c>Skip</c> paged through: here the <c>Number &gt; 1</c> match.
    ///     It used to be the count of both predicates over the whole table, a set the page was never cut from.
    /// </summary>
    [Fact]
    public async Task statistics_over_a_where_after_paging_count_what_the_page_was_cut_from()
    {
        await using var session = _store.QuerySession();

        var rows = await session.Query<PageTarget>()
            .Stats(out var stats)
            .Where(x => x.Number > 1)
            .OrderBy(x => x.Number)
            .Take(4)
            .Where(x => x.Number >= 4)
            .ToListAsync(Token);

        var page = ByNumber.Where(x => x.Number > 1).Take(4).ToList();
        rows.Select(x => x.Number).ShouldBe(page.Where(x => x.Number >= 4).Select(x => x.Number));
        stats.TotalResults.ShouldBe(Targets.Count(x => x.Number > 1));
    }

    /// <summary>
    ///     marten#6405: with a <c>Take</c> after the <c>Where</c> too, that later <c>Take</c> is the last paging, so
    ///     the total is the part of the first page the <c>Where</c> kept.
    /// </summary>
    [Fact]
    public async Task statistics_over_a_second_page_count_what_the_second_page_was_cut_from()
    {
        await using var session = _store.QuerySession();

        var rows = await session.Query<PageTarget>()
            .Stats(out var stats)
            .Where(x => x.Number > 1)
            .OrderBy(x => x.Number)
            .Take(4)
            .Where(x => x.Number >= 4)
            .Take(1)
            .ToListAsync(Token);

        var kept = ByNumber.Where(x => x.Number > 1).Take(4).Where(x => x.Number >= 4).ToList();
        rows.Select(x => x.Number).ShouldBe(kept.Take(1).Select(x => x.Number));
        stats.TotalResults.ShouldBe(kept.Count);
    }

    // ---- refused rather than answered wrongly ----

    [Fact]
    public async Task shapes_a_page_cannot_answer_are_refused_by_name()
    {
        await using var session = _store.QuerySession();

        (await Should.ThrowAsync<BadLinqExpressionException>(() =>
                Query(session).Take(3).GroupBy(x => x.Category).Select(g => g.Key).ToListAsync(Token)))
            .Message.ShouldContain("'GroupBy' after Take/Skip");

        (await Should.ThrowAsync<BadLinqExpressionException>(() =>
                session.Query<PageTarget>().Select(x => x.Category).Distinct().Take(2).OrderBy(x => x)
                    .ToListAsync(Token)))
            .Message.ShouldContain("'OrderBy' after Take/Skip");

        (await Should.ThrowAsync<BadLinqExpressionException>(() =>
                Query(session).Take(4).Where(x => x.Number > 1).Take(2).Where(x => x.Number > 2)
                    .ToListAsync(Token)))
            .Message.ShouldContain("one level of operators over a page");

        (await Should.ThrowAsync<BadLinqExpressionException>(() =>
                Query(session).Take(3).DistinctBy(x => x.Category).ToListAsync(Token)))
            .Message.ShouldContain("'DistinctBy' after Take/Skip");

        (await Should.ThrowAsync<BadLinqExpressionException>(() =>
                Query(session).Take(3).Distinct().ToListAsync(Token)))
            .Message.ShouldContain("Distinct() after Take/Skip");
    }

    [Fact]
    public async Task keyset_paging_refuses_a_query_that_is_already_paged()
    {
        await using var session = _store.QuerySession();

        (await Should.ThrowAsync<BadLinqExpressionException>(() =>
                session.Query<PageTarget>().OrderBy(x => x.Number).ThenBy(x => x.Id).Take(3)
                    .ToCursorPageAsync(2, null, Token)))
            .Message.ShouldContain("cannot follow Take or Skip");
    }
}
