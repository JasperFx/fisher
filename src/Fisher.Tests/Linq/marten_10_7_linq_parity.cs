using System.Linq.Expressions;
using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

public class ParityTagged
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Number { get; set; }
    public IDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> ReadOnlyTags { get; set; } = new Dictionary<string, string>();
    public Dictionary<string, string> ConcreteTags { get; set; } = new();
}

/// <summary>
///     Marten 10.7 LINQ issues checked against Fisher (the 2026-12-25 sweep). Each fact names its Marten issue.
///     LINQ to Objects over the same documents is the oracle, and a shape Fisher refuses has to be refused rather than
///     answered with the wrong rows.
/// </summary>
public class marten_10_7_linq_parity : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("linq-parity-1225");
    private DocumentStore _store = null!;

    private static readonly List<ParityTagged> Documents =
    [
        new()
        {
            Id = Guid.NewGuid(), Name = "one", Number = 1,
            Tags = new Dictionary<string, string> { ["a"] = "b" },
            ReadOnlyTags = new Dictionary<string, string> { ["a"] = "b" },
            ConcreteTags = new Dictionary<string, string> { ["a"] = "b" }
        },
        new()
        {
            Id = Guid.NewGuid(), Name = "two", Number = 2,
            Tags = new Dictionary<string, string> { ["c"] = "d", ["e"] = "f" },
            ReadOnlyTags = new Dictionary<string, string> { ["c"] = "d", ["e"] = "f" },
            ConcreteTags = new Dictionary<string, string> { ["c"] = "d", ["e"] = "f" }
        },
        new() { Id = Guid.NewGuid(), Name = "three", Number = 3 }
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<ParityTagged>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();
        foreach (var document in Documents) session.Store(document);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    // ---- marten#6389: a Where after an anonymous-type Select ----

    /// <summary>
    ///     marten#6389: Marten ignored a <c>Where</c> after an anonymous-type <c>Select</c> and returned every row.
    ///     Fisher does not translate it (<c>SupportsWhereAfterAnonymousSelect</c> is false), and refuses it rather
    ///     than dropping the predicate.
    /// </summary>
    [Fact]
    public async Task a_where_after_an_anonymous_select_is_refused_rather_than_ignored()
    {
        await using var session = _store.QuerySession();

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<ParityTagged>()
            .Select(x => new { x.Name, x.Number })
            .Where(x => x.Number > 1)
            .ToListAsync(Token));
    }

    // ---- marten#6419: an IReadOnlyDictionary<,> member ----

    public static TheoryData<string> DictionaryShapes() =>
    [
        "indexer", "contains-key", "keys-contains", "values-contains", "any-key", "count"
    ];

    private static Expression<Func<ParityTagged, bool>> ShapeFor(string shape, string member) => (shape, member) switch
    {
        ("indexer", "interface") => x => x.Tags["a"] == "b",
        ("indexer", "concrete") => x => x.ConcreteTags["a"] == "b",
        ("indexer", "read-only") => x => x.ReadOnlyTags["a"] == "b",
        ("contains-key", "interface") => x => x.Tags.ContainsKey("a"),
        ("contains-key", "concrete") => x => x.ConcreteTags.ContainsKey("a"),
        ("contains-key", "read-only") => x => x.ReadOnlyTags.ContainsKey("a"),
        ("keys-contains", "interface") => x => x.Tags.Keys.Contains("a"),
        ("keys-contains", "concrete") => x => x.ConcreteTags.Keys.Contains("a"),
        ("keys-contains", "read-only") => x => x.ReadOnlyTags.Keys.Contains("a"),
        ("values-contains", "interface") => x => x.Tags.Values.Contains("b"),
        ("values-contains", "concrete") => x => x.ConcreteTags.Values.Contains("b"),
        ("values-contains", "read-only") => x => x.ReadOnlyTags.Values.Contains("b"),
        ("any-key", "interface") => x => x.Tags.Any(p => p.Key == "a"),
        ("any-key", "concrete") => x => x.ConcreteTags.Any(p => p.Key == "a"),
        ("any-key", "read-only") => x => x.ReadOnlyTags.Any(p => p.Key == "a"),
        ("count", "interface") => x => x.Tags.Count == 1,
        ("count", "concrete") => x => x.ConcreteTags.Count == 1,
        ("count", "read-only") => x => x.ReadOnlyTags.Count == 1,
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
    };

    private async Task<string> OutcomeOf(string shape, string member)
    {
        await using var session = _store.QuerySession();
        try
        {
            var names = await session.Query<ParityTagged>().Where(ShapeFor(shape, member))
                .Select(x => x.Name).ToListAsync(Token);
            return "rows: " + string.Join(",", names.Order());
        }
        catch (Exception e)
        {
            return "refused: " + e.GetType().Name;
        }
    }

    /// <summary>
    ///     marten#6419: Marten did not treat an <c>IReadOnlyDictionary&lt;,&gt;</c> member as a dictionary, and its
    ///     indexer matched nothing without an error. In Fisher each shape over an <c>IReadOnlyDictionary&lt;,&gt;</c>
    ///     member answers exactly as it does over an <c>IDictionary&lt;,&gt;</c> one, and a shape that returns rows
    ///     returns the right ones.
    /// </summary>
    [Theory]
    [MemberData(nameof(DictionaryShapes))]
    public async Task a_read_only_dictionary_member_answers_as_a_dictionary_member_does(string shape)
    {
        var dictionary = await OutcomeOf(shape, "concrete");
        var declaredAsInterface = await OutcomeOf(shape, "interface");
        var readOnly = await OutcomeOf(shape, "read-only");

        declaredAsInterface.ShouldBe(dictionary);
        readOnly.ShouldBe(dictionary);

        // Every shape asks for the one document holding the entry a = b. (LINQ to Objects cannot be the oracle for
        // the indexer, which throws for a missing key in memory.)
        if (dictionary.StartsWith("rows: "))
        {
            dictionary.ShouldBe("rows: one");
        }
    }

    /// <summary>
    ///     marten#6419: a dictionary's <c>Count</c> counts its entries whichever way the member is declared. A concrete
    ///     <c>Dictionary&lt;,&gt;</c> used to read a <c>count</c> key of the JSON object and match nothing.
    /// </summary>
    [Fact]
    public async Task a_dictionary_count_counts_its_entries_however_the_member_is_declared()
    {
        await using var session = _store.QuerySession();

        (await session.Query<ParityTagged>().Where(x => x.Tags.Count == 2).Select(x => x.Name).ToListAsync(Token))
            .ShouldBe(["two"]);
        (await session.Query<ParityTagged>().Where(x => x.ReadOnlyTags.Count == 2).Select(x => x.Name).ToListAsync(Token))
            .ShouldBe(["two"]);
        (await session.Query<ParityTagged>().Where(x => x.ConcreteTags.Count == 2).Select(x => x.Name).ToListAsync(Token))
            .ShouldBe(["two"]);
        (await session.Query<ParityTagged>().Where(x => x.ConcreteTags.Count == 0).Select(x => x.Name).ToListAsync(Token))
            .ShouldBe(["three"]);
    }

    /// <summary>marten#6419: a dictionary's Keys or Values read nothing; they are refused by name.</summary>
    [Fact]
    public async Task keys_and_values_of_a_dictionary_are_refused_by_name()
    {
        await using var session = _store.QuerySession();

        var ex = await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<ParityTagged>().Where(x => x.ReadOnlyTags.Keys.Contains("a")).ToListAsync(Token));
        ex.Message.ShouldContain("'ReadOnlyTags' is a dictionary");
    }
}
