#if NET11_0_OR_GREATER
using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx;
using Fisher.Linq;

namespace Fisher.Tests.Unions;

public record NameOnly(string Name);
public record NameAndCode(string Name, string Code);

/// <summary>Two object cases told apart only by a not-null reference property, <c>Code</c>.</summary>
public union Labelled(NameOnly, NameAndCode);

/// <summary><c>Half</c> is a JSON number, so it is told apart from a string case by kind.</summary>
public union Reading(Half, string);

/// <summary>A dictionary has no fixed property names, so an object case beside it cannot be recognised.</summary>
public union Bag(Card, Dictionary<string, object>);

[JsonConverter(typeof(ShelfCodeConverter))]
public record ShelfCode(string Value);

public class ShelfCodeConverter : JsonConverter<ShelfCode>
{
    public override ShelfCode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, ShelfCode value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

/// <summary>What a converter writes is unknown, so the cases beside it cannot be recognised.</summary>
public union Shelved(Card, ShelfCode);
public union Counted(int, ShelfCode);

public union Flag(int, bool);

/// <summary>A union nested in a union: what it writes depends on its own active case.</summary>
public union Nested(Flag, Card);

public class Labelling
{
    public Guid Id { get; set; }
    public Labelled Label { get; set; }
    public Reading Reading { get; set; }
}

public class Shapeless
{
    public Guid Id { get; set; }
    public Bag Bag { get; set; }
    public Shelved Shelved { get; set; }
    public Counted Counted { get; set; }
    public Nested Nested { get; set; }
}

/// <summary>
///     Q12 (weasel#978): Fisher recognises a union case in the stored JSON by Weasel's shared <c>UnionShape</c>, the rules
///     Marten and Polecat use, in place of Fisher's own. The rules changed in both directions, and these facts pin each
///     change: shapes Fisher used to refuse that it now translates, and shapes it used to translate, wrongly where a row
///     happened to match, that it now refuses.
/// </summary>
public class union_case_shape_rules : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("union_case_shape_rules");
    private DocumentStore _store = null!;

    private readonly Guid _nameOnly = Guid.NewGuid();
    private readonly Guid _nameAndCode = Guid.NewGuid();

    private CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Labelling>();
            options.Schema.For<Shapeless>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();
        session.Store(new Labelling { Id = _nameOnly, Label = new NameOnly("north"), Reading = (Half)1.5 });
        session.Store(new Labelling { Id = _nameAndCode, Label = new NameAndCode("south", "S1"), Reading = "high" });
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<Guid[]> LabellingsAsync(System.Linq.Expressions.Expression<Func<Labelling, bool>> filter)
    {
        await using var session = _store.QuerySession();
        return (await session.Query<Labelling>().Where(filter).Select(x => x.Id).ToListAsync(Token)).ToArray();
    }

    // ---- now translated: Fisher used to refuse these ----

    [Fact]
    public async Task a_not_null_reference_property_tells_object_cases_apart()
    {
        // Under the default WhenWritingNull, a not-null string is always written, so Code tells the cases apart.
        // Fisher used to count only non-nullable value types as always written, and refused both cases.
        (await LabellingsAsync(x => x.Label.Value is NameOnly)).ShouldBe([_nameOnly]);
        (await LabellingsAsync(x => x.Label.Value is NameAndCode)).ShouldBe([_nameAndCode]);
    }

    [Fact]
    public async Task a_not_null_reference_property_tells_object_cases_apart_under_when_writing_default()
    {
        using var database = TemporaryDatabase.Create("union_case_shape_rules_default");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.ConfigureSerialization(configure: json =>
                json.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault);
            options.Schema.For<Labelling>();
        });

        await using var session = store.QuerySession();
        var sql = session.ToSql(session.Query<Labelling>().Where(x => x.Label.Value is NameAndCode));
        sql.ShouldContain("\"code\"");
    }

    [Fact]
    public async Task a_half_case_is_a_number_beside_a_string_case()
    {
        // Half, Int128 and UInt128 are numbers. Fisher used to treat them as strings, and refused them beside one.
        (await LabellingsAsync(x => x.Reading.Value is Half)).ShouldBe([_nameOnly]);
        (await LabellingsAsync(x => x.Reading.Value is string)).ShouldBe([_nameAndCode]);
    }

    // ---- now refused: Fisher used to translate these ----

    [Fact]
    public async Task an_object_case_beside_a_dictionary_case_is_refused()
    {
        // A dictionary row that happens to carry the object case's keys would have matched the object case.
        await using var session = _store.QuerySession();
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Shapeless>().Where(x => x.Bag.Value is Card)));
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Shapeless>().Where(x => x.Bag.Value is Dictionary<string, object>)));
    }

    [Fact]
    public async Task an_object_case_beside_a_custom_converter_case_is_refused()
    {
        // Fisher used to assume a converter writes a JSON string. Nothing says it does.
        await using var session = _store.QuerySession();
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Shapeless>().Where(x => x.Shelved.Value is Card)));
    }

    [Fact]
    public async Task a_number_case_beside_a_custom_converter_case_is_refused()
    {
        await using var session = _store.QuerySession();
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Shapeless>().Where(x => x.Counted.Value is int)));
    }

    [Fact]
    public async Task the_cases_beside_a_nested_union_are_refused()
    {
        // A nested union writes whatever its own active case is, which can look like any case beside it. Fisher
        // used to refuse only the nested union itself.
        await using var session = _store.QuerySession();
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Shapeless>().Where(x => x.Nested.Value is Card)));
        Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Shapeless>().Where(x => x.Nested.Value is Flag)));
    }

    // ---- unchanged ----

    [Fact]
    public async Task a_type_that_is_not_a_case_is_refused()
    {
        await using var session = _store.QuerySession();
        var ex = Should.Throw<BadLinqExpressionException>(() =>
            session.ToSql(session.Query<Labelling>().Where(x => x.Label.Value is Card)));
        ex.Message.ShouldContain("Card");
    }
}
#endif
