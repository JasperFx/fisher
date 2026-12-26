using Fisher.Linq;
using Fisher.Tests.Documents;
using JasperFx;

namespace Fisher.Tests.Linq;

public class SetTarget
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public HashSet<string> Labels { get; set; } = [];
}

/// <summary>
///     marten#6382 parity, the provider-neutral half: <c>Contains(x.Id)</c> / <c>Contains(x.Member)</c> over a captured
///     <c>HashSet&lt;T&gt;</c>, <c>ISet&lt;T&gt;</c> or <c>IReadOnlySet&lt;T&gt;</c>, with plain and strong-typed ids.
///     Marten's failure was an Npgsql array cast with no SQLite analogue; Polecat refused a set's instance
///     <c>Contains</c>. Fisher matches any instance <c>Contains</c> whose argument is a document member and binds the
///     unwrapped values, so these pin it.
/// </summary>
public class contains_over_captured_sets : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("captured-sets");
    private DocumentStore _store = null!;

    private static readonly List<SetTarget> Targets =
    [
        new() { Id = Guid.NewGuid(), Number = 1, Name = "one", Labels = ["red"] },
        new() { Id = Guid.NewGuid(), Number = 2, Name = "two", Labels = ["blue", "green"] },
        new() { Id = Guid.NewGuid(), Number = 3, Name = "three" }
    ];

    private static readonly TaggedRod[] Rods =
    [
        new() { Id = new RodId(Guid.NewGuid()), Name = "Sage" },
        new() { Id = new RodId(Guid.NewGuid()), Name = "Orvis" }
    ];

    private static readonly Swivel[] Swivels =
    [
        new() { Id = new SwivelId(101), Size = "7" },
        new() { Id = new SwivelId(102), Size = "9" }
    ];

    private static readonly Hook[] Hooks =
    [
        new() { Id = new HookId("hook-a"), Pattern = "Circle" },
        new() { Id = new HookId("hook-b"), Pattern = "J" }
    ];

    private static readonly Spoon[] Spoons =
    [
        new() { Id = SpoonId.From(9001), Finish = "Brass" },
        new() { Id = SpoonId.From(9002), Finish = "Nickel" }
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<SetTarget>();
            options.Schema.For<TaggedRod>();
            options.Schema.For<Swivel>();
            options.Schema.For<Hook>();
            options.Schema.For<Spoon>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var session = _store.LightweightSession();
        foreach (var target in Targets) session.Store(target);
        foreach (var rod in Rods) session.Store(rod);
        foreach (var swivel in Swivels) session.Store(swivel);
        foreach (var hook in Hooks) session.Store(hook);
        foreach (var spoon in Spoons) session.Store(spoon);
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task a_hash_set_an_iset_and_a_read_only_set_of_guid_ids()
    {
        await using var session = _store.QuerySession();

        var hashSet = new HashSet<Guid> { Targets[0].Id, Targets[2].Id };
        ISet<Guid> set = new HashSet<Guid> { Targets[1].Id };
        IReadOnlySet<Guid> readOnlySet = new HashSet<Guid> { Targets[0].Id, Targets[1].Id };

        (await session.Query<SetTarget>().Where(x => hashSet.Contains(x.Id)).OrderBy(x => x.Number)
            .Select(x => x.Number).ToListAsync(Token)).ShouldBe([1, 3]);
        (await session.Query<SetTarget>().Where(x => set.Contains(x.Id)).Select(x => x.Number).ToListAsync(Token))
            .ShouldBe([2]);
        (await session.Query<SetTarget>().Where(x => readOnlySet.Contains(x.Id)).OrderBy(x => x.Number)
            .Select(x => x.Number).ToListAsync(Token)).ShouldBe([1, 2]);
        (await session.Query<SetTarget>().Where(x => !hashSet.Contains(x.Id)).Select(x => x.Number).ToListAsync(Token))
            .ShouldBe([2]);
    }

    [Fact]
    public async Task sets_of_numbers_and_strings_over_document_members()
    {
        await using var session = _store.QuerySession();

        IReadOnlySet<int> numbers = new HashSet<int> { 2, 3 };
        ISet<string> names = new HashSet<string> { "one", "three" };

        (await session.Query<SetTarget>().Where(x => numbers.Contains(x.Number)).OrderBy(x => x.Number)
            .Select(x => x.Number).ToListAsync(Token)).ShouldBe([2, 3]);
        (await session.Query<SetTarget>().Where(x => names.Contains(x.Name)).OrderBy(x => x.Number)
            .Select(x => x.Number).ToListAsync(Token)).ShouldBe([1, 3]);
    }

    [Fact]
    public async Task a_set_the_document_holds()
    {
        await using var session = _store.QuerySession();

        (await session.Query<SetTarget>().Where(x => x.Labels.Contains("blue")).Select(x => x.Number)
            .ToListAsync(Token)).ShouldBe([2]);
    }

    [Fact]
    public async Task sets_of_strong_typed_ids_of_every_backing()
    {
        await using var session = _store.QuerySession();

        var rods = new HashSet<RodId> { Rods[1].Id };
        ISet<SwivelId> swivels = new HashSet<SwivelId> { Swivels[0].Id };
        IReadOnlySet<HookId> hooks = new HashSet<HookId> { Hooks[1].Id };
        var spoons = new HashSet<SpoonId> { Spoons[0].Id, Spoons[1].Id };

        (await session.Query<TaggedRod>().Where(x => rods.Contains(x.Id)).Select(x => x.Name).ToListAsync(Token))
            .ShouldBe(["Orvis"]);
        (await session.Query<Swivel>().Where(x => swivels.Contains(x.Id)).Select(x => x.Size).ToListAsync(Token))
            .ShouldBe(["7"]);
        (await session.Query<Hook>().Where(x => hooks.Contains(x.Id)).Select(x => x.Pattern).ToListAsync(Token))
            .ShouldBe(["J"]);
        (await session.Query<Spoon>().Where(x => spoons.Contains(x.Id)).OrderBy(x => x.Finish).Select(x => x.Finish)
            .ToListAsync(Token)).ShouldBe(["Brass", "Nickel"]);
    }

    [Fact]
    public async Task arrays_and_lists_of_int_and_string_backed_ids()
    {
        await using var session = _store.QuerySession();

        SwivelId[] swivels = [Swivels[1].Id];
        var hooks = new List<HookId> { Hooks[0].Id };

        (await session.Query<Swivel>().Where(x => swivels.Contains(x.Id)).Select(x => x.Size).ToListAsync(Token))
            .ShouldBe(["9"]);
        (await session.Query<Hook>().Where(x => hooks.Contains(x.Id)).Select(x => x.Pattern).ToListAsync(Token))
            .ShouldBe(["Circle"]);
    }
}
