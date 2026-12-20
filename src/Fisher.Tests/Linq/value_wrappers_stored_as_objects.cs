using System.Text.Json;
using JasperFx;
using Fisher.Linq;
using StjConverter = System.Text.Json.Serialization.JsonConverterAttribute;

namespace Fisher.Tests.Linq;

[StjConverter(typeof(BareContactEmailConverter))]
public readonly record struct BareContactEmail(string Value);

public class BareContactEmailConverter : System.Text.Json.Serialization.JsonConverter<BareContactEmail>
{
    public override BareContactEmail Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, BareContactEmail value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

// No converter: System.Text.Json writes it as {"value": "a@b.com"}
public readonly record struct PlainContactEmail(string Value);

public class WrappedGuest
{
    public Guid Id { get; set; }
    public BareContactEmail Email { get; set; }
    public PlainContactEmail Contact { get; set; }
}

/// <summary>
///     marten#6332/#6335 (polecat: a silent no-match), checked on Fisher for 2.2. A strong-typed value member is compared
///     by its inner value, which assumes the serializer writes the bare value, as the converters Vogen and
///     StronglyTypedId emit do. A wrapper with no converter is written as an object, <c>{"value": ...}</c>; equality,
///     ordering and <c>Contains</c> have to agree with what loads either way.
/// </summary>
public class value_wrappers_stored_as_objects : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("value_wrappers_as_objects");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly WrappedGuest _alice = new()
    {
        Id = Guid.NewGuid(), Email = new("alice@example.com"), Contact = new("alice@contact.example.com")
    };

    private readonly WrappedGuest _bob = new()
    {
        Id = Guid.NewGuid(), Email = new("bob@example.com"), Contact = new("bob@contact.example.com")
    };

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
        });

        await using var session = _store.LightweightSession();
        session.Store(_alice, _bob);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task equality_on_a_value_its_converter_writes_bare()
    {
        await using var query = _store.QuerySession();
        var email = new BareContactEmail("alice@example.com");
        (await query.Query<WrappedGuest>().Where(x => x.Email == email).ToListAsync(Token))
            .Select(x => x.Id).ShouldBe([_alice.Id]);
    }

    [Fact]
    public async Task equality_on_a_value_stored_as_an_object()
    {
        await using var query = _store.QuerySession();
        var contact = new PlainContactEmail("alice@contact.example.com");
        (await query.Query<WrappedGuest>().Where(x => x.Contact == contact).ToListAsync(Token))
            .Select(x => x.Id).ShouldBe([_alice.Id]);
    }

    [Fact]
    public async Task a_value_stored_as_an_object_orders_negates_and_matches_a_list()
    {
        await using var query = _store.QuerySession();
        var contact = new PlainContactEmail("alice@contact.example.com");

        (await query.Query<WrappedGuest>().Where(x => x.Contact.Value == "alice@contact.example.com").ToListAsync(Token))
            .Select(x => x.Id).ShouldBe([_alice.Id]);
        (await query.Query<WrappedGuest>().Where(x => x.Contact != contact).ToListAsync(Token))
            .Select(x => x.Id).ShouldBe([_bob.Id]);
        (await query.Query<WrappedGuest>().OrderByDescending(x => x.Contact).Select(x => x.Contact).ToListAsync(Token))
            .ShouldBe([_bob.Contact, _alice.Contact]);
        (await query.Query<WrappedGuest>().Where(x => new[] { contact }.Contains(x.Contact)).ToListAsync(Token))
            .Select(x => x.Id).ShouldBe([_alice.Id]);
    }
}
