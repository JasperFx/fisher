using Fisher.Linq;
using JasperFx;

namespace Fisher.Tests.Linq;

/// <summary>
///     <c>session.Query&lt;T&gt;()</c> end to end, against real stored documents.
/// </summary>
public class querying_documents : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("query");
    private DocumentStore _store = null!;
    private readonly Guid _frodoId = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Explorer>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(TestContext.Current.CancellationToken);

        await using var session = _store.LightweightSession();
        session.Store(new Explorer
        {
            Id = _frodoId, Name = "Frodo", Age = 33, Active = true,
            Grade = Grade.HighDistinction, Home = new Address { City = "Bag End" },
            JoinedAt = JoinedAtFor("Frodo")
        });
        session.Store(new Explorer
        {
            Id = Guid.NewGuid(), Name = "Samwise", Age = 38, Active = true,
            Grade = Grade.Pass, Home = new Address { City = "Bag End" },
            JoinedAt = JoinedAtFor("Samwise")
        });
        session.Store(new Explorer
        {
            Id = Guid.NewGuid(), Name = "Merry", Age = 36, Active = false,
            Grade = Grade.Pass, Home = new Address { City = "Buckland" },
            JoinedAt = JoinedAtFor("Merry")
        });
        session.Store(new Explorer
        {
            Id = Guid.NewGuid(), Name = "Pippin", Age = 28, Active = false,
            Grade = Grade.Pass, Home = new Address { City = "Tuckborough" },
            JoinedAt = JoinedAtFor("Pippin")
        });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     Four join times chosen so that <em>text</em> order and <em>instant</em> order disagree
    ///     completely, which is what makes the ordering and range tests below discriminating.
    /// </summary>
    /// <remarks>
    ///     By instant, ascending: Pippin 11:00, Frodo 12:34:56.789, Samwise 13:00, Merry 14:00.
    ///     By the raw JSON text System.Text.Json wrote, ascending: Samwise ("...T08:00:00-05:00"),
    ///     Frodo, Merry, Pippin ("...T20:00:00+09:00"). No two positions agree. A query that compared
    ///     the stored text directly would pass an assertion built on the wrong list and nothing else
    ///     would notice.
    /// </remarks>
    private static DateTimeOffset JoinedAtFor(string name) => name switch
    {
        "Frodo" => new DateTimeOffset(2026, 8, 4, 12, 34, 56, 789, TimeSpan.Zero),
        "Samwise" => new DateTimeOffset(2026, 8, 4, 8, 0, 0, TimeSpan.FromHours(-5)),
        "Merry" => new DateTimeOffset(2026, 8, 4, 14, 0, 0, TimeSpan.Zero),
        _ => new DateTimeOffset(2026, 8, 4, 20, 0, 0, TimeSpan.FromHours(9))
    };

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private IQuerySession Session() => _store.LightweightSession();

    [Fact]
    public async Task an_unfiltered_query_returns_everything()
    {
        await using var session = Session();

        var all = await session.Query<Explorer>().ToListAsync(TestContext.Current.CancellationToken);

        all.Count.ShouldBe(4);
    }

    /// <summary>
    ///     Documents come back fully materialised through the same query-only selector
    ///     <c>LoadAsync</c> uses, so nested members survive the round trip.
    /// </summary>
    [Fact]
    public async Task results_are_fully_deserialized()
    {
        await using var session = Session();

        var frodo = await session.Query<Explorer>()
            .Where(x => x.Name == "Frodo")
            .SingleAsync(TestContext.Current.CancellationToken);

        frodo.ShouldNotBeNull();
        frodo.Id.ShouldBe(_frodoId);
        frodo.Age.ShouldBe(33);
        frodo.Active.ShouldBeTrue();
        frodo.Grade.ShouldBe(Grade.HighDistinction);
        frodo.Home.City.ShouldBe("Bag End");
    }

    /// <summary>
    ///     A query inside a unit of work runs on the session's own connection, so it sees writes that
    ///     session has already committed.
    /// </summary>
    [Fact]
    public async Task a_query_sees_documents_the_same_session_saved()
    {
        await using var session = _store.LightweightSession();

        session.Store(new Explorer { Id = Guid.NewGuid(), Name = "Bilbo", Age = 111 });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var bilbo = await session.Query<Explorer>()
            .Where(x => x.Name == "Bilbo")
            .SingleAsync(TestContext.Current.CancellationToken);

        bilbo!.Age.ShouldBe(111);
    }

    /// <summary>
    ///     Refused rather than silently evaluated in memory — pulling the table down to satisfy a
    ///     foreach is not help.
    /// </summary>
    [Fact]
    public async Task synchronous_enumeration_is_refused()
    {
        await using var session = Session();

        var ex = Should.Throw<NotSupportedException>(() => session.Query<Explorer>().ToList());

        ex.Message.ShouldContain("ToListAsync");
    }

    [Fact]
    public async Task an_untranslatable_operator_names_itself()
    {
        await using var session = Session();

        var ex = await Should.ThrowAsync<BadLinqExpressionException>(async () =>
            await session.Query<Explorer>().Distinct().ToListAsync(TestContext.Current.CancellationToken));

        ex.Message.ShouldContain("Distinct");
    }

    /// <summary>
    ///     fisher#1: ordering by a timestamp orders by <em>instant</em>, not by the text System.Text.Json
    ///     happened to write.
    /// </summary>
    /// <remarks>
    ///     The expected list is the whole test. Every one of these four documents carries a different
    ///     UTC offset and only one of them has a fractional part, so ordering the stored text would
    ///     produce Samwise, Frodo, Merry, Pippin — a different answer at every position. See
    ///     <see cref="JoinedAtFor" />.
    /// </remarks>
    [Fact]
    public async Task ordering_by_a_timestamp_orders_by_instant()
    {
        await using var session = Session();

        var ascending = await session.Query<Explorer>().OrderBy(x => x.JoinedAt)
            .ToListAsync(TestContext.Current.CancellationToken);

        ascending.Select(x => x.Name).ShouldBe(["Pippin", "Frodo", "Samwise", "Merry"]);

        var descending = await session.Query<Explorer>().OrderByDescending(x => x.JoinedAt)
            .ToListAsync(TestContext.Current.CancellationToken);

        descending.Select(x => x.Name).ShouldBe(["Merry", "Samwise", "Frodo", "Pippin"]);
    }

    /// <summary>
    ///     Equality goes through the same normalisation, so the same instant written with a different
    ///     offset than the document holds still matches.
    /// </summary>
    [Fact]
    public async Task equality_on_a_timestamp_matches_across_offsets()
    {
        await using var session = Session();

        // Frodo joined at 12:34:56.789 UTC; ask for it as 07:34:56.789-05:00.
        var sameInstant = new DateTimeOffset(2026, 8, 4, 7, 34, 56, 789, TimeSpan.FromHours(-5));

        var matches = await session.Query<Explorer>()
            .Where(x => x.JoinedAt == sameInstant)
            .ToListAsync(TestContext.Current.CancellationToken);

        matches.Select(x => x.Name).ShouldBe(["Frodo"]);
    }
}
