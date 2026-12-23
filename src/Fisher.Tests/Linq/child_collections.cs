using System.Linq.Expressions;
using Fisher.Linq;
using Fisher.Linq.Members;
using Fisher.Linq.Parsing;
using JasperFx;
using Weasel.Core;

namespace Fisher.Tests.Linq;

public class Expedition
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public int[] Depths { get; set; } = [];
    public List<Grade> Grades { get; set; } = [];
    public List<Guid> CrewIds { get; set; } = [];
    public List<Stop> Stops { get; set; } = [];
}

public class Stop
{
    public string Port { get; set; } = "";
    public int Days { get; set; }
    public bool Resupplied { get; set; }
    public List<string> Cargo { get; set; } = [];
}

/// <summary>
///     Child-collection predicates over <c>json_each</c>: <c>Contains</c>, <c>Any</c>, <c>All</c> and
///     <c>Count</c> comparisons, asserted both as generated SQL and by running against documents the
///     store actually wrote.
/// </summary>
/// <remarks>
///     <para>
///         The seeded set deliberately includes the three degenerate storage shapes: a populated
///         collection, an empty one, and a member stored as JSON <b>null</b>. The null one is the case
///         that silently corrupts a naive translation — <c>json_each</c> over a null member yields one
///         phantom row where an absent key yields zero — so almost every executed assertion here is
///         discriminating against exactly that.
///     </para>
///     <para>
///         The refusal tests are as load-bearing as the happy paths. Fisher's house rule is refuse
///         rather than silently mis-translate, and each refused shape below is one that would
///         otherwise produce plausible SQL reading the wrong JSON.
///     </para>
/// </remarks>
public class child_collections : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("children");
    private DocumentStore _store = null!;
    private readonly Guid _shackletonId = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Expedition>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(TestContext.Current.CancellationToken);

        await using var session = _store.LightweightSession();
        session.Store(new Expedition
        {
            Id = Guid.NewGuid(), Name = "Endurance",
            Tags = ["urgent", "cold"],
            Depths = [10, 250],
            Grades = [Grade.HighDistinction],
            CrewIds = [_shackletonId],
            Stops =
            [
                new Stop { Port = "Oslo", Days = 3, Resupplied = true, Cargo = ["fuel"] },
                new Stop { Port = "Reykjavik", Days = 1, Resupplied = false, Cargo = [] }
            ]
        });
        session.Store(new Expedition
        {
            Id = Guid.NewGuid(), Name = "Beagle",
            Tags = ["survey", null!],
            Depths = [5],
            Grades = [Grade.Pass],
            Stops =
            [
                new Stop { Port = "Plymouth", Days = 10, Resupplied = true, Cargo = ["specimens", "fuel"] },
                // A null Port: the element for which a string predicate is NULL rather than
                // true or false — the three-valued-logic shape the All() tests discriminate on.
                new Stop { Port = null!, Days = 0, Resupplied = true, Cargo = [] }
            ]
        });
        session.Store(new Expedition
        {
            Id = Guid.NewGuid(), Name = "Fram",
            Tags = null!,      // stored as JSON null — the phantom-row shape
            Depths = [],       // stored as an empty array
            Grades = [],
            Stops = null!      // JSON null again, for the child-object operators
        });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private string SqlFor(Expression<Func<Expedition, bool>> predicate)
    {
        var factory = new MemberFactory(_store.Options, _store.Options.Schema.For<Expedition>().Mapping);
        var builder = new Weasel.Sqlite.CommandBuilder();
        new WhereClauseParser(factory).Parse(predicate.Body).Apply(builder);
        return builder.Compile().CommandText;
    }

    private async Task<List<string>> NamesMatchingAsync(Expression<Func<Expedition, bool>> predicate)
    {
        var mapping = _store.Options.Schema.For<Expedition>().Mapping;
        var factory = new MemberFactory(_store.Options, mapping);

        var builder = new Weasel.Sqlite.CommandBuilder();
        builder.Append($"select json_extract(data, '$.name') from {mapping.QuotedTableName} where ");
        new WhereClauseParser(factory).Parse(predicate.Body).Apply(builder);

        await using var connection = await _store.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var command = builder.Compile();
        command.Connection = connection;

        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>
    ///     Guid elements go through the element member's conversion, matching the lowercase canonical
    ///     text System.Text.Json wrote — the same trap every other Guid comparison has to dodge.
    /// </summary>
    [Fact]
    public async Task contains_converts_guid_elements_to_their_stored_text()
    {
        (await NamesMatchingAsync(x => x.CrewIds.Contains(_shackletonId))).ShouldBe(["Endurance"]);
    }

    /// <summary>
    ///     Under the default <c>EnumStorage.AsInteger</c> the elements are JSON numbers.
    /// </summary>
    [Fact]
    public async Task contains_on_an_enum_collection_stored_as_integers()
    {
        (await NamesMatchingAsync(x => x.Grades.Contains(Grade.HighDistinction))).ShouldBe(["Endurance"]);
        (await NamesMatchingAsync(x => x.Grades.Contains(Grade.Pass))).ShouldBe(["Beagle"]);
    }

    /// <summary>
    ///     Under <c>AsString</c> the stored element is the member's <em>name through the naming
    ///     policy</em> — "highDistinction", not "HighDistinction" — so this test fails against any
    ///     translation that does not route the value through <see cref="EnumMember" />'s conversion.
    /// </summary>
    [Fact]
    public async Task contains_on_an_enum_collection_stored_as_strings()
    {
        using var database = TemporaryDatabase.Create("children_enum");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.ConfigureSerialization(EnumStorage.AsString);
            options.Schema.For<Expedition>();
        });
        await store.ApplyAllConfiguredChangesToDatabaseAsync(TestContext.Current.CancellationToken);

        await using var session = store.LightweightSession();
        session.Store(new Expedition { Id = Guid.NewGuid(), Name = "Terror", Grades = [Grade.HighDistinction] });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var matches = await session.Query<Expedition>()
            .Where(x => x.Grades.Contains(Grade.HighDistinction))
            .ToListAsync(TestContext.Current.CancellationToken);

        matches.Select(x => x.Name).ShouldBe(["Terror"]);
    }

    /// <summary>
    ///     A member stored as JSON null contains nothing — including null. The discriminating half is
    ///     Beagle, whose array genuinely holds a null element and must still match, which is exactly
    ///     what the <c>key is not null</c> guard has to let through while blocking Fram's phantom row.
    /// </summary>
    [Fact]
    public async Task contains_null_matches_a_null_element_but_not_a_null_collection()
    {
        (await NamesMatchingAsync(x => x.Tags.Contains(null!))).ShouldBe(["Beagle"]);
    }

    /// <summary>
    ///     SQL three-valued logic must not let an element slip past <c>All</c>: an element for which
    ///     the predicate is NULL has not <em>satisfied</em> it, and a naive <c>not exists (… not (p))</c>
    ///     would read it as passing. A string method on the null member is undecided too, so Beagle's
    ///     null-Port stop fails.
    /// </summary>
    [Fact]
    public async Task an_element_the_predicate_cannot_decide_fails_all()
    {
        (await NamesMatchingAsync(x => x.Stops.All(s => !s.Port.StartsWith("O")))).ShouldBe(["Fram"]);
    }

    /// <summary>
    ///     fisher#803: SQL's <c>NULL != 'Oslo'</c> is unknown, so Beagle's null-Port stop has not satisfied the
    ///     predicate and Beagle fails <c>All</c>, as on Marten and Polecat. From fisher#608 to 2.3 it passed, as
    ///     C#'s <c>null != "Oslo"</c> is true; <c>s.Port == null || s.Port != "Oslo"</c> keeps that answer.
    /// </summary>
    [Fact]
    public async Task a_null_element_member_is_compared_with_sql_null_semantics()
    {
        (await NamesMatchingAsync(x => x.Stops.All(s => s.Port != "Oslo"))).ShouldBe(["Fram"]);
        (await NamesMatchingAsync(x => x.Stops.All(s => s.Port == null || s.Port != "Oslo")))
            .ShouldBe(["Beagle", "Fram"]);
    }

    /// <summary>
    ///     The previously-advertised docs examples, end to end through the real query provider.
    /// </summary>
    [Fact]
    public async Task the_documented_collection_examples_work_through_the_provider()
    {
        await using var session = _store.QuerySession();

        (await session.Query<Expedition>().Where(x => x.Tags.Contains("urgent"))
                .ToListAsync(TestContext.Current.CancellationToken))
            .Select(x => x.Name).ShouldBe(["Endurance"]);

        (await session.Query<Expedition>().Where(x => x.Tags.Any())
                .CountAsync(TestContext.Current.CancellationToken)).ShouldBe(2);

        (await session.Query<Expedition>().Where(x => x.Tags.Count() > 2)
                .ToListAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();

        (await session.Query<Expedition>().Where(x => x.Stops.Any(s => s.Days > 5))
                .ToListAsync(TestContext.Current.CancellationToken))
            .Select(x => x.Name).ShouldBe(["Beagle"]);
    }

    [Fact]
    public void a_predicate_referencing_the_outer_document_is_refused()
    {
        var ex = Should.Throw<BadLinqExpressionException>(
            () => SqlFor(x => x.Stops.Any(s => s.Port == x.Name)));

        ex.Message.ShouldContain("outside the collection element's scope");
    }

    [Fact]
    public void a_member_access_on_a_scalar_element_is_refused()
    {
        var ex = Should.Throw<BadLinqExpressionException>(
            () => SqlFor(x => x.CrewIds.Any(c => c.Variant > 3)));

        ex.Message.ShouldContain("no members to extract");
    }

    [Fact]
    public void contains_comparing_against_another_document_member_is_refused()
    {
        var ex = Should.Throw<BadLinqExpressionException>(() => SqlFor(x => x.Tags.Contains(x.Name)));

        ex.Message.ShouldContain("not another document member");
    }

    [Fact]
    public void contains_over_complex_elements_is_refused_toward_any()
    {
        var oslo = new Stop { Port = "Oslo" };

        var ex = Should.Throw<BadLinqExpressionException>(() => SqlFor(x => x.Stops.Contains(oslo)));

        ex.Message.ShouldContain("Any(c => ");
    }

    /// <summary>
    ///     <c>IsEmpty()</c> keeps its own translation — the null-inclusive json_array_length form —
    ///     untouched by any of this.
    /// </summary>
    [Fact]
    public async Task is_empty_still_answers_the_null_inclusive_question()
    {
        (await NamesMatchingAsync(x => x.Tags.IsEmpty())).ShouldBe(["Fram"]);
    }
}
