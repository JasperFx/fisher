using System.Text.Json.Serialization;
using JasperFx;
using Fisher.Linq;
using Fisher.Serialization;

namespace Fisher.Tests.Linq;

// Not registered, and no converter, so System.Text.Json writes it as {"value": ...}
public readonly record struct OptionsFreezePlainId(Guid Value);

public class OptionsFreezeDoc
{
    public Guid Id { get; set; }
    public OptionsFreezePlainId Plain { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
///     Parity with polecat#1295: reading the JSON shape of a member for a LINQ query (an unregistered value wrapper's
///     inner key, a union's cases) must not make the store's own <c>JsonSerializerOptions</c> read-only as a side
///     effect, or a later <see cref="Weasel.Core.SystemTextJsonSerializer.Configure" /> call throws. Each fact runs a
///     query over an empty table, so nothing is serialized or deserialized for the documents themselves, and then
///     configures the serializer.
/// </summary>
public class linq_leaves_the_serializer_options_configurable : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("linq_leaves_options_configurable");
    private readonly Serializer _serializer = new();
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Serializer = _serializer;
            options.Schema.For<OptionsFreezeDoc>();
#if NET11_0_OR_GREATER
            options.Schema.For<Fisher.Tests.Unions.Account>();
#endif
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private void configureAgain()
        => Should.NotThrow(() => _serializer.Configure(o => o.NumberHandling = JsonNumberHandling.AllowReadingFromString));

    [Fact]
    public async Task the_control_a_plain_member_query_leaves_the_options_configurable()
    {
        await using var query = _store.QuerySession();
        (await query.Query<OptionsFreezeDoc>().Where(x => x.Name == "nobody").ToListAsync(Token)).ShouldBeEmpty();

        configureAgain();
    }

    [Fact]
    public async Task a_query_through_an_unregistered_value_wrapper_leaves_the_options_configurable()
    {
        var plain = new OptionsFreezePlainId(Guid.NewGuid());

        await using var query = _store.QuerySession();
        (await query.Query<OptionsFreezeDoc>().Where(x => x.Plain == plain).ToListAsync(Token)).ShouldBeEmpty();

        configureAgain();
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task a_union_type_test_leaves_the_options_configurable()
    {
        await using var query = _store.QuerySession();
        (await query.Query<Fisher.Tests.Unions.Account>().Where(x => x.Last.Value is Fisher.Tests.Unions.Deposited)
            .ToListAsync(Token)).ShouldBeEmpty();

        configureAgain();
    }
#endif
}
