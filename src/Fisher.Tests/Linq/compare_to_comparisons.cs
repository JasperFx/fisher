using System.Linq.Expressions;
using Fisher.Linq;
using JasperFx;
using Weasel.Core;

namespace Fisher.Tests.Linq;

/// <summary>A strong-typed id that sorts, as Vogen's and StronglyTypedId's do.</summary>
public readonly record struct KeysetId(Guid Value) : IComparable<KeysetId>
{
    public int CompareTo(KeysetId other) => Value.CompareTo(other.Value);
}

public readonly record struct LotNumber(int Value) : IComparable<LotNumber>, IComparable
{
    public int CompareTo(LotNumber other) => Value.CompareTo(other.Value);
    public int CompareTo(object? obj) => obj is LotNumber other ? CompareTo(other) : 1;
}

public enum LotTier
{
    Low,
    Middle,
    High
}

public class RangedLot
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public long Long { get; set; }
    public double Double { get; set; }
    public decimal Decimal { get; set; }
    public float Float { get; set; }
    public string Name { get; set; } = "";
    public DateTime Date { get; set; }
    public DateTimeOffset Stamp { get; set; }
    public DateOnly Day { get; set; }
    public Guid Other { get; set; }
    public LotNumber Lot { get; set; }
    public LotTier LotTier { get; set; }
}

public class KeysetDoc
{
    public KeysetId Id { get; set; }
    public int Position { get; set; }
}

/// <summary>
///     fisher#730, parity with Marten 10 (marten#4920, marten#5816): <c>a.CompareTo(b) op 0</c> translates to
///     <c>a op b</c> on any member SQLite can compare, with the call on either side of the operator and the
///     document on either side of the call, and is refused against anything but the constant 0. Before this
///     every CompareTo() was refused as an untranslatable comparison.
/// </summary>
public class compare_to_comparisons : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("compare-to");
    private DocumentStore _store = null!;
    private RangedLot[] _docs = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Sorted the same way by .NET's Guid.CompareTo and by Fisher's stored text: only the last byte differs.
    private static Guid OrderedGuid(int i) => new(0, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)i]);

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.RegisterValueType<LotNumber>();
            o.RegisterValueType<KeysetId>();
            o.Schema.For<RangedLot>();
            o.Schema.For<KeysetDoc>();
        });
        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        _docs = Enumerable.Range(1, 20).Select(i => new RangedLot
        {
            Id = Guid.NewGuid(),
            Number = i,
            Long = i * 1000L,
            Double = i * 1.5,
            Decimal = i * 2.5m,
            Float = i * 0.5f,
            Name = $"name-{i:D2}",
            Date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i),
            Stamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i),
            Day = new DateOnly(2026, 1, 1).AddDays(i),
            Other = OrderedGuid(i),
            Lot = new LotNumber(i),
            LotTier = (LotTier)(i % 3)
        }).ToArray();

        await using var session = _store.LightweightSession();
        session.Store(_docs);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task assertMatches(Expression<Func<RangedLot, bool>> filter)
    {
        var expected = _docs.Where(filter.Compile()).Select(x => x.Id).OrderBy(x => x).ToList();
        expected.ShouldNotBeEmpty();
        expected.Count.ShouldBeLessThan(_docs.Length);

        await using var query = _store.QuerySession();
        var actual = await query.Query<RangedLot>().Where(filter).Select(x => x.Id).ToListAsync(Token);
        actual.OrderBy(x => x).ShouldBe(expected);
    }

    private async Task<int> countAsync(Expression<Func<RangedLot, bool>> filter)
    {
        await using var query = _store.QuerySession();
        return await query.Query<RangedLot>().Where(filter).CountAsync(Token);
    }

    [Fact]
    public async Task int_compare_to_with_every_operator()
    {
        await assertMatches(x => x.Number.CompareTo(10) > 0);
        await assertMatches(x => x.Number.CompareTo(10) >= 0);
        await assertMatches(x => x.Number.CompareTo(10) < 0);
        await assertMatches(x => x.Number.CompareTo(10) <= 0);
        await assertMatches(x => x.Number.CompareTo(10) == 0);
        await assertMatches(x => x.Number.CompareTo(10) != 0);
    }

    [Fact]
    public async Task the_other_primitives()
    {
        var date = new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc);
        var stamp = new DateTimeOffset(2026, 1, 11, 0, 0, 0, TimeSpan.Zero);

        await assertMatches(x => x.Long.CompareTo(7000L) >= 0);
        await assertMatches(x => x.Double.CompareTo(15.0) < 0);
        await assertMatches(x => x.Decimal.CompareTo(25.0m) > 0);
        await assertMatches(x => x.Float.CompareTo(5.0f) < 0);
        await assertMatches(x => x.Date.CompareTo(date) > 0);
        await assertMatches(x => x.Stamp.CompareTo(stamp) <= 0);
        await assertMatches(x => x.Day.CompareTo(new DateOnly(2026, 1, 8)) < 0);
    }

    [Fact]
    public async Task string_compare_to()
    {
        await assertMatches(x => x.Name.CompareTo("name-10") > 0);
        await assertMatches(x => x.Name.CompareTo("name-10") <= 0);
        await assertMatches(x => x.Name.CompareTo("name-10") == 0);
        await assertMatches(x => x.Name.ToUpper().CompareTo("NAME-10") < 0);
    }

    [Fact]
    public async Task guid_compare_to()
    {
        await assertMatches(x => x.Other.CompareTo(OrderedGuid(15)) < 0);
        await assertMatches(x => x.Other.CompareTo(OrderedGuid(15)) >= 0);
        await assertMatches(x => x.Other.CompareTo(OrderedGuid(15)) == 0);
    }

    [Fact]
    public async Task the_call_can_sit_on_either_side_of_the_operator()
    {
        await assertMatches(x => 0 < x.Number.CompareTo(10));
        await assertMatches(x => 0 >= x.Number.CompareTo(10));
        await assertMatches(x => 0 == x.Name.CompareTo("name-04"));
        await assertMatches(x => 0 > x.Other.CompareTo(OrderedGuid(3)));
    }

    [Fact]
    public async Task the_document_can_sit_on_either_side_of_the_call()
    {
        await assertMatches(x => 10.CompareTo(x.Number) > 0);
        await assertMatches(x => "name-10".CompareTo(x.Name) <= 0);
        await assertMatches(x => OrderedGuid(15).CompareTo(x.Other) > 0);
        await assertMatches(x => 0 > 10.CompareTo(x.Number));
    }

    [Fact]
    public async Task two_members_of_a_type_with_an_operator()
    {
        await assertMatches(x => x.Long.CompareTo(x.Number + 9000L) < 0 && x.Number.CompareTo(3) > 0);
        await assertMatches(x => x.Number.CompareTo(x.Number) == 0 && x.Number.CompareTo(5) < 0);
    }

    [Fact]
    public async Task compare_to_composes_with_other_predicates()
    {
        await assertMatches(x => x.Number.CompareTo(5) > 0 && x.Number.CompareTo(15) < 0);
        await assertMatches(x => !(x.Number.CompareTo(5) > 0) || x.Name.CompareTo("name-19") >= 0);
    }

    [Fact]
    public async Task value_type_members()
    {
        var lot = new LotNumber(12);

        await assertMatches(x => x.Lot.CompareTo(lot) > 0);
        await assertMatches(x => lot.CompareTo(x.Lot) > 0);
        await assertMatches(x => x.Lot.CompareTo(lot) == 0);

        // Through the inner value, as Marten 10 takes it. The wrapper's own CompareTo(object) has no answer for
        // that one, so there is no in-memory twin to check against.
        (await countAsync(x => x.Lot.CompareTo((object)12) < 0)).ShouldBe(11);
        (await countAsync(x => x.Lot.Value.CompareTo(12) <= 0)).ShouldBe(12);
    }

    [Fact]
    public async Task strong_typed_id_keyset_paging()
    {
        var ids = Enumerable.Range(1, 7).Select(i => new KeysetId(OrderedGuid(i))).ToArray();
        await using (var session = _store.LightweightSession())
        {
            session.Store(ids.Select((id, i) => new KeysetDoc { Id = id, Position = i }).ToArray());
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();

        var all = await query.Query<KeysetDoc>().OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(Token);

        var paged = new List<KeysetId>();
        KeysetId? cursor = null;
        while (true)
        {
            var source = query.Query<KeysetDoc>();
            var page = cursor is { } after
                ? await source.Where(x => x.Id.CompareTo(after) > 0).OrderBy(x => x.Id).Take(3).ToListAsync(Token)
                : await source.OrderBy(x => x.Id).Take(3).ToListAsync(Token);

            if (page.Count == 0)
            {
                break;
            }

            paged.AddRange(page.Select(x => x.Id));
            cursor = page[^1].Id;
        }

        paged.ShouldBe(all);
        paged.ShouldBe(ids);

        var pivot = ids[3];
        (await query.Query<KeysetDoc>().Where(x => x.Id.CompareTo(pivot) < 0).CountAsync(Token)).ShouldBe(3);
        (await query.Query<KeysetDoc>().Where(x => pivot.CompareTo(x.Id) < 0).CountAsync(Token)).ShouldBe(3);
        (await query.Query<KeysetDoc>().Where(x => x.Id.CompareTo(pivot) == 0).CountAsync(Token)).ShouldBe(1);
    }

    [Fact]
    public async Task compare_to_against_anything_but_zero_is_refused()
    {
        var one = 1;

        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => x.Number.CompareTo(10) > 1));
        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => x.Number.CompareTo(10) == -1));
        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => one < x.Number.CompareTo(10)));

        // Compared with another value of the row
        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => x.Number.CompareTo(10) > x.Long));
    }

    [Fact]
    public async Task compare_to_used_as_a_value_is_refused()
    {
        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => x.Number.CompareTo(10) + 1 > 0));
    }

    [Fact]
    public async Task an_integer_stored_enum()
    {
        await assertMatches(x => x.LotTier.CompareTo(LotTier.Middle) > 0);
        await assertMatches(x => x.LotTier.CompareTo(LotTier.Middle) == 0);
    }

    [Fact]
    public async Task what_a_written_out_comparison_refuses_stays_refused()
    {
        // A string-stored enum is stored as its name, which does not sort in the enum's order
        using var stringDatabase = TemporaryDatabase.Create("compare-to-string-enums");
        await using (var stringStore = DocumentStore.For(o =>
                     {
                         o.ConnectionString = stringDatabase.ConnectionString;
                         o.AutoCreateSchemaObjects = AutoCreate.All;
                         o.ConfigureSerialization(EnumStorage.AsString);
                         o.RegisterValueType<LotNumber>();
                     }))
        {
            await using var query = stringStore.QuerySession();
            await Should.ThrowAsync<BadLinqExpressionException>(() => query.Query<RangedLot>()
                .Where(x => x.LotTier.CompareTo(LotTier.Middle) > 0).CountAsync(Token));
        }

        // Two Guids or two strings of the row, which Fisher does not range-compare with each other
        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => x.Other.CompareTo(x.Id) > 0));
        await Should.ThrowAsync<BadLinqExpressionException>(() => countAsync(x => x.Name.CompareTo(x.Name) < 0));
    }
}
