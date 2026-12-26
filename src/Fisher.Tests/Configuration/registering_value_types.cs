using System.Text.Json;
using Fisher.Linq;
using Fisher.Tests.Documents;
using JasperFx;
using JasperFx.Core.Reflection;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Configuration;

/// <summary>
///     <c>StoreOptions.RegisterValueType&lt;T&gt;()</c> (fisher#75) — the call Fisher does not need and
///     carries anyway, so a strong-typed-id configuration block reads identically against all three
///     stores.
/// </summary>
/// <remarks>
///     The interesting property is <em>not</em> that registering makes a wrapper work — it already did,
///     and <c>strong_typed_identities</c> covers that. It is that the call means something rather than
///     being an accepted no-op: naming a type is an assertion it is a wrapper, so a type that is not one
///     is a configuration error reported here instead of surfacing later as "has no identity member"
///     from a place that cannot mention the wrapper.
/// </remarks>
public class registering_value_types
{
    [Fact]
    public void a_wrapper_resolves_to_its_inner_type()
    {
        var options = new StoreOptions();

        options.RegisterValueType<RodId>().SimpleType.ShouldBe(typeof(Guid));
        options.RegisterValueType<HookId>().SimpleType.ShouldBe(typeof(string));
        options.RegisterValueType<SwivelId>().SimpleType.ShouldBe(typeof(int));
    }

    /// <remarks>
    ///     The builder shape rather than a constructor — the other form <c>ValueTypeInfo</c> accepts,
    ///     included because a registration call that only understood constructors would look correct.
    /// </remarks>
    [Fact]
    public void a_wrapper_built_by_a_static_factory_resolves_too()
    {
        new StoreOptions().RegisterValueType<SpoonId>().SimpleType.ShouldBe(typeof(long));
    }

    [Fact]
    public void the_non_generic_overload_answers_the_same()
    {
        var options = new StoreOptions();

        options.RegisterValueType(typeof(RodId)).SimpleType
            .ShouldBe(options.RegisterValueType<RodId>().SimpleType);
    }

    [Fact]
    public void a_type_that_is_not_a_wrapper_is_refused()
    {
        Should.Throw<InvalidValueTypeException>(() => new StoreOptions().RegisterValueType<NotAWrapper>())
            .Message.ShouldContain(nameof(NotAWrapper));
    }

    /// <remarks>
    ///     A perfectly well-shaped wrapper around something Fisher cannot store as an identity. The
    ///     message has to say which five it can, because the shape is not what is wrong.
    /// </remarks>
    [Fact]
    public void a_wrapper_around_an_unstorable_type_is_refused_by_its_inner_type()
    {
        var message = Should.Throw<InvalidValueTypeException>(
            () => new StoreOptions().RegisterValueType<PriceId>()).Message;

        message.ShouldContain("Decimal");
        message.ShouldContain("Guid, string, int, long or DateOnly");
    }

    /// <remarks>
    ///     Registration is a validation, not a mutation — the store discovers wrappers either way, so
    ///     calling it twice, or not at all, has to reach the same place.
    /// </remarks>
    [Fact]
    public void registering_twice_is_harmless()
    {
        var options = new StoreOptions();

        options.RegisterValueType<RodId>();
        options.RegisterValueType<RodId>().SimpleType.ShouldBe(typeof(Guid));
    }
}

public class NotAWrapper
{
    public string First { get; set; } = string.Empty;
    public string Second { get; set; } = string.Empty;
}

public readonly record struct PriceId(decimal Value);

public readonly record struct MooringTag(string Value);

public class MooredBuoy
{
    public Guid Id { get; set; }
    public MooringTag Tag { get; set; }
}

/// <summary>
///     marten#6336 parity: Marten's <c>RegisterValueType</c> wrote into the process-wide <c>PostgresqlProvider.Instance</c>,
///     so one store's registration changed how every other store in the process stored and queried the type. Fisher
///     keeps registrations on the store's own <see cref="StoreOptions" />: a second store that never registered the
///     wrapper still writes it as an object and still queries it, whichever store was built first.
/// </summary>
public class value_type_registrations_stay_with_their_store : IAsyncLifetime
{
    private readonly TemporaryDatabase _registering = TemporaryDatabase.Create("value-type-registering");
    private readonly TemporaryDatabase _plain = TemporaryDatabase.Create("value-type-plain");
    private DocumentStore _registeringStore = null!;
    private DocumentStore _plainStore = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        // Built first, so a registration leaking into anything process-wide would be in place for the second
        _registeringStore = DocumentStore.For(options =>
        {
            options.ConnectionString = _registering.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.RegisterValueType<MooringTag>();
            options.Schema.For<MooredBuoy>();
        });
        await _registeringStore.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        _plainStore = DocumentStore.For(options =>
        {
            options.ConnectionString = _plain.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<MooredBuoy>();
        });
        await _plainStore.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _registeringStore.DisposeAsync();
        await _plainStore.DisposeAsync();
        _registering.Dispose();
        _plain.Dispose();
    }

    [Fact]
    public void the_registration_is_on_the_registering_store_only()
    {
        _registeringStore.Options.RegisteredValueTypes.ShouldContainKey(typeof(MooringTag));
        _plainStore.Options.RegisteredValueTypes.ShouldNotContainKey(typeof(MooringTag));
    }

    [Fact]
    public async Task each_store_writes_and_queries_the_wrapper_its_own_way()
    {
        var tag = new MooringTag("north-" + Guid.NewGuid().ToString("n")[..6]);

        foreach (var store in new[] { _registeringStore, _plainStore })
        {
            await using var session = store.LightweightSession();
            session.Store(new MooredBuoy { Id = Guid.NewGuid(), Tag = tag });
            session.Store(new MooredBuoy { Id = Guid.NewGuid(), Tag = new MooringTag("south") });
            await session.SaveChangesAsync(Token);
        }

        (await TagJsonKindAsync(_registering, tag)).ShouldBe(JsonValueKind.String);
        (await TagJsonKindAsync(_plain, tag)).ShouldBe(JsonValueKind.Object);

        foreach (var store in new[] { _registeringStore, _plainStore })
        {
            await using var query = store.QuerySession();
            (await query.Query<MooredBuoy>().Where(x => x.Tag == tag).ToListAsync(Token))
                .ShouldHaveSingleItem().Tag.ShouldBe(tag);
        }
    }

    private static async Task<JsonValueKind> TagJsonKindAsync(TemporaryDatabase database, MooringTag tag)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "select data from fi_doc_mooredbuoy";

        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            var root = JsonDocument.Parse(reader.GetString(0)).RootElement;
            var element = root.GetProperty("tag");
            var text = element.ValueKind == JsonValueKind.Object ? element.GetProperty("value").GetString() : element.GetString();
            if (text == tag.Value) return element.ValueKind;
        }

        throw new InvalidOperationException("No row carries the tag");
    }
}
