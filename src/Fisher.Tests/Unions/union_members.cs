#if NET11_0_OR_GREATER
using JasperFx;
using Fisher.Linq;

namespace Fisher.Tests.Unions;

public record Card(string Last4, DateTimeOffset Expires);

/// <summary>One object case and two primitive cases of different JSON kinds, so STJ can read it back.</summary>
public union Tender(Card, int, string);

public class Till
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Tender Tender { get; set; }
    public Tender? Maybe { get; set; }
}

public record Deposited(decimal Amount);
public record Withdrawn(decimal Amount, int Code);

/// <summary>
///     Two object cases where one's shape contains the other's: <c>amount</c> is in both, and only the
///     absence of <c>code</c> tells a Deposited row from a Withdrawn one.
/// </summary>
public union Movement(Deposited, Withdrawn);

public class Account
{
    public Guid Id { get; set; }
    public Movement Last { get; set; }
}

public record Note(decimal Amount, string? Reason);
public union Ambiguous(Deposited, Note);
public union Width(int, long);

public class Oddity
{
    public Guid Id { get; set; }
    public Ambiguous Thing { get; set; }
    public Width Size { get; set; }
}

/// <summary>
///     fisher#466 — LINQ over a document member typed as a C# 15 union, through Weasel's
///     <c>SqliteUnionSqlDialect</c> (weasel#744).
/// </summary>
/// <remarks>
///     C# refuses a union pattern inside an expression tree, so every query here goes through the
///     union's <c>Value</c>: <c>x.Tender.Value is Card</c>, <c>((Card)x.Tender.Value).Last4</c>,
///     <c>(int)x.Tender.Value</c> and <c>x.Tender.Value == null</c>. <see cref="Account" /> cannot be
///     loaded at all (System.Text.Json has no way to pick between two object cases without a
///     classifier), so its facts read ids, which is also what keeps them about the SQL.
/// </remarks>
public class union_members : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("union_members");
    private DocumentStore _store = null!;

    private static readonly DateTimeOffset Expiry = new(2027, 6, 30, 0, 0, 0, TimeSpan.Zero);

    private readonly Guid _card = Guid.NewGuid();
    private readonly Guid _otherCard = Guid.NewGuid();
    private readonly Guid _cash = Guid.NewGuid();
    private readonly Guid _voucher = Guid.NewGuid();
    private readonly Guid _empty = Guid.NewGuid();

    private readonly Guid _smallDeposit = Guid.NewGuid();
    private readonly Guid _bigDeposit = Guid.NewGuid();
    private readonly Guid _bigWithdrawal = Guid.NewGuid();

    private CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Till>();
            options.Schema.For<Account>();
            options.Schema.For<Oddity>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();
        session.Store(new Till { Id = _card, Name = "card", Tender = new Card("1234", Expiry), Maybe = new Card("9999", Expiry) });
        session.Store(new Till { Id = _otherCard, Name = "other card", Tender = new Card("5678", Expiry.AddYears(2)) });
        session.Store(new Till { Id = _cash, Name = "cash", Tender = 7 });
        session.Store(new Till { Id = _voucher, Name = "voucher", Tender = "1234" });
        session.Store(new Till { Id = _empty, Name = "empty" });

        session.Store(new Account { Id = _smallDeposit, Last = new Deposited(1m) });
        session.Store(new Account { Id = _bigDeposit, Last = new Deposited(500m) });
        session.Store(new Account { Id = _bigWithdrawal, Last = new Withdrawn(500m, 3) });
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<Guid[]> TillsAsync(System.Linq.Expressions.Expression<Func<Till, bool>> filter)
    {
        await using var session = _store.QuerySession();
        var ids = await session.Query<Till>().Where(filter).Select(x => x.Id).ToListAsync(Token);
        return ids.OrderBy(x => x).ToArray();
    }

    private async Task<Guid[]> AccountsAsync(System.Linq.Expressions.Expression<Func<Account, bool>> filter)
    {
        await using var session = _store.QuerySession();
        var ids = await session.Query<Account>().Where(filter).Select(x => x.Id).ToListAsync(Token);
        return ids.OrderBy(x => x).ToArray();
    }

    private static Guid[] Sorted(params Guid[] ids) => ids.OrderBy(x => x).ToArray();

    [Fact]
    public async Task the_sql_carries_the_json_type_test()
    {
        await using var session = _store.QuerySession();
        var sql = session.ToSql(session.Query<Account>().Where(x => x.Last.Value is Deposited));

        sql.ShouldContain("json_type(data, '$.\"last\"') = 'object'");
        sql.ShouldContain("json_type(data, '$.\"last\".\"code\"') is null");
    }

    // ---- refusals ----

    [Fact]
    public async Task an_object_case_compared_whole_is_refused()
    {
        var card = new Card("1234", Expiry);
        await using var session = _store.QuerySession();
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Till>().Where(x => (Card)x.Tender.Value! == card)));
    }

    [Fact]
    public async Task object_cases_differing_only_by_an_omittable_property_are_refused()
    {
        // Note's Reason is omitted when null (WhenWritingNull), so Note(5, null) and Deposited(5) are the
        // same JSON. Refusing beats a test that matches both.
        await using var session = _store.QuerySession();
        var ex = Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Oddity>().Where(x => x.Thing.Value is Deposited)));
        ex.Message.ShouldContain("Note");
    }

    [Fact]
    public async Task a_type_test_on_anything_but_a_union_value_is_refused()
    {
        await using var session = _store.QuerySession();
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Till>().Where(x => (object)x.Name is string)));
    }
}
#endif
