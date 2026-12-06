using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

public readonly record struct BinNumber(int Value);

public class Shelved
{
    public Guid Id { get; set; }
    public int? Rank { get; set; }
    public DateTime? Checked { get; set; }
    public string? Label { get; set; }
    public BinNumber? Bin { get; set; }
}

/// <summary>
///     fisher#717, the port of marten#5836 (Polecat's #838). A cursor walk over a nullable key must visit every row
///     once, in the order of the unpaged query. SQLite sorts NULL first ascending and last descending, so the seek
///     past a NULL boundary is <c>k is not null</c> ascending and nothing on that key descending, and past a value
///     descending it is <c>k &lt; v or k is null</c>. The seek used to write <c>k is null</c> for any null slot, which
///     repeated the NULL rows forever, and dropped the NULL rows after a descending value.
///     <para>
///         The no-nulls DateTime cases found a second bug on the way: a timestamp key's cursor carried a re-rendered
///         DateTime rather than the strftime() text it is ordered by, so the rows tied on the boundary were skipped.
///     </para>
/// </summary>
public class cursor_paging_over_nullable_keys : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("nullable-cursor");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.RegisterValueType<BinNumber>();
            o.Schema.For<Shelved>();
        });
        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    public enum Shape
    {
        NoNulls,
        NullsLeading,
        NullsInside,
        NullsTrailing,
        AllNull
    }

    // Ranks with ties; null is "no rank". Each shape puts the NULLs somewhere else in the value range.
    private static int?[] RanksFor(Shape shape) => shape switch
    {
        Shape.NoNulls => [3, 1, 2, 2, 5],
        Shape.NullsLeading => [null, null, null, 1, 1, 2, 3],
        Shape.NullsInside => [1, 1, null, null, 5, 5, null, 9],
        Shape.NullsTrailing => [1, 2, 2, 3, null, null, null],
        Shape.AllNull => [null, null, null, null, null],
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    private async Task SeedAsync(Shape shape)
    {
        await using var session = _store.LightweightSession();

        var ranks = RanksFor(shape);
        for (var i = 0; i < ranks.Length; i++)
        {
            var rank = ranks[i];
            session.Store(new Shelved
            {
                Id = Guid.NewGuid(),
                Rank = rank,
                Checked = rank is { } r ? new DateTime(2026, 1, r, 0, 0, 0, DateTimeKind.Utc) : null,
                Label = rank?.ToString("D2"),

                // A second nullable key that is null on a different set of rows than the first
                Bin = i % 3 == 0 ? null : new BinNumber(i % 2)
            });
        }

        await session.SaveChangesAsync(Token);
    }

    private async Task AssertWalkMatchesUnpaged(Func<IQueryable<Shelved>, IOrderedQueryable<Shelved>> order)
    {
        await using var session = _store.QuerySession();

        var expected = (await order(session.Query<Shelved>()).ToListAsync(Token)).Select(x => x.Id).ToList();

        var walked = new List<Guid>();
        string? cursor = null;
        var pages = 0;

        do
        {
            var page = await order(session.Query<Shelved>()).ToCursorPageAsync(2, cursor, Token);
            walked.AddRange(page.Items.Select(x => x.Id));
            cursor = page.NextCursor;

            // A repeating page never ends on its own
            (++pages).ShouldBeLessThan(50, "the cursor walk does not terminate");
        } while (cursor is not null);

        walked.ShouldBe(expected);
    }

    [Theory]
    [InlineData(Shape.NullsLeading)]
    [InlineData(Shape.NullsInside)]
    [InlineData(Shape.NullsTrailing)]
    [InlineData(Shape.AllNull)]
    public async Task a_nullable_int_ascending(Shape shape)
    {
        await SeedAsync(shape);
        await AssertWalkMatchesUnpaged(q => q.OrderBy(x => x.Rank).ThenBy(x => x.Id));
    }

    [Theory]
    [InlineData(Shape.NullsLeading)]
    [InlineData(Shape.NullsInside)]
    [InlineData(Shape.NullsTrailing)]
    [InlineData(Shape.AllNull)]
    public async Task a_nullable_int_descending(Shape shape)
    {
        await SeedAsync(shape);
        await AssertWalkMatchesUnpaged(q => q.OrderByDescending(x => x.Rank).ThenBy(x => x.Id));
    }

    [Theory]
    [InlineData(Shape.NoNulls, false)]
    [InlineData(Shape.NoNulls, true)]
    [InlineData(Shape.NullsLeading, false)]
    [InlineData(Shape.NullsInside, false)]
    [InlineData(Shape.NullsInside, true)]
    [InlineData(Shape.NullsTrailing, true)]
    public async Task a_nullable_date_time(Shape shape, bool descending)
    {
        await SeedAsync(shape);
        await AssertWalkMatchesUnpaged(q => descending
            ? q.OrderByDescending(x => x.Checked).ThenBy(x => x.Id)
            : q.OrderBy(x => x.Checked).ThenBy(x => x.Id));
    }

    [Theory]
    [InlineData(Shape.NullsLeading, false)]
    [InlineData(Shape.NullsInside, true)]
    public async Task a_nullable_string(Shape shape, bool descending)
    {
        await SeedAsync(shape);
        await AssertWalkMatchesUnpaged(q => descending
            ? q.OrderByDescending(x => x.Label).ThenBy(x => x.Id)
            : q.OrderBy(x => x.Label).ThenBy(x => x.Id));
    }

    [Theory]
    [InlineData(Shape.NullsInside, false, false)]
    [InlineData(Shape.NullsInside, true, false)]
    [InlineData(Shape.NullsInside, false, true)]
    [InlineData(Shape.NullsLeading, true, true)]
    [InlineData(Shape.AllNull, true, false)]
    public async Task two_nullable_keys(Shape shape, bool firstDescending, bool secondDescending)
    {
        await SeedAsync(shape);
        await AssertWalkMatchesUnpaged(q =>
        {
            var first = firstDescending ? q.OrderByDescending(x => x.Rank) : q.OrderBy(x => x.Rank);
            var second = secondDescending ? first.ThenByDescending(x => x.Bin) : first.ThenBy(x => x.Bin);
            return second.ThenBy(x => x.Id);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_nullable_strong_typed_id(bool descending)
    {
        await SeedAsync(Shape.NullsInside);
        await AssertWalkMatchesUnpaged(q => descending
            ? q.OrderByDescending(x => x.Bin).ThenBy(x => x.Id)
            : q.OrderBy(x => x.Bin).ThenBy(x => x.Id));
    }
}
