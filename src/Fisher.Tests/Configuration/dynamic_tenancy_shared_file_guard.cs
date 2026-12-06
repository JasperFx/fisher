using Fisher.Linq;
using Fisher.Storage;
using Fisher.Tests.Events;
using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;
using Weasel.Core.MultiTenancy;
using Weasel.Sqlite;

namespace Fisher.Tests.Configuration;

/// <summary>
///     A document type nothing registers, so it is mapped lazily at its first use (fisher#733).
/// </summary>
public class UnregisteredTackleBox
{
    public Guid Id { get; set; }
    public string Owner { get; set; } = string.Empty;
}

/// <summary>
///     fisher#733: a dynamic tenancy is held to fisher#257's shared-file guard. Two tenants whose registrations
///     open one SQLite file are refused unless the events are conjoined and every document type is
///     <c>MultiTenanted()</c>, at startup for the tenants already known and whenever a tenant is resolved or
///     refreshed after that, with the exception and message the static case throws.
/// </summary>
public class dynamic_tenancy_shared_file_guard : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-733-" + Guid.NewGuid().ToString("N"));

    public dynamic_tenancy_shared_file_guard()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        // Never SqliteConnection.ClearAllPools() here (CLAUDE.md, fisher#739): it disposes other test classes'
        // pooled connections. A file still held open just leaves its temp directory behind
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string File(string name) => Path.Combine(_directory, name);

    private string ConnectionStringFor(string name) => $"Data Source={File(name)}";

    private InMemoryTenantSource SourceWithDefault()
        => new InMemoryTenantSource().Add(StorageConstants.DefaultTenantId, ConnectionStringFor("main.db"));

    /// <summary>The message the static case refuses acme and globex over one file with.</summary>
    private string StaticRefusalFor(string connectionString, Action<StoreOptions>? configure = null)
        => Should.Throw<InvalidOperationException>(() => DocumentStore.For(o =>
        {
            configure?.Invoke(o);
            o.MultiTenantedDatabases(t => t
                .AddTenant(StorageConstants.DefaultTenantId, ConnectionStringFor("main.db"))
                .AddTenant("acme", connectionString)
                .AddTenant("globex", connectionString));
        })).Message;

    private static DocumentStore StoreFor(ITenantSource source, Action<StoreOptions>? configure = null)
        => DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            configure?.Invoke(o);
            o.MultiTenantedDatabasesFrom(source);
        });

    private static void Conjoined(StoreOptions o)
    {
        o.Events.TenancyStyle = TenancyStyle.Conjoined;
        o.Schema.For<ShardedNote>().MultiTenanted();
    }

    // ---- the in-memory source ----

    [Fact]
    public void in_memory_tenants_sharing_a_file_refuse_the_store_at_startup()
    {
        var shared = ConnectionStringFor("shared.db");
        var source = SourceWithDefault().Add("acme", shared).Add("globex", shared);

        var message = Should.Throw<InvalidOperationException>(() => StoreFor(source)).Message;

        message.ShouldBe(StaticRefusalFor(shared));
        message.ShouldContain("'acme', 'globex'");
        message.ShouldContain("TenancyStyle.Conjoined");
    }

    [Fact]
    public async Task an_in_memory_tenant_added_later_over_a_known_file_is_refused()
    {
        var shared = ConnectionStringFor("shared.db");
        var source = SourceWithDefault().Add("acme", shared);

        await using var store = StoreFor(source, o => o.Schema.For<ShardedNote>());

        // acme owns the file and works
        await using (var session = store.LightweightSession("acme"))
        {
            session.Store(new ShardedNote { Id = Guid.NewGuid(), Text = "acme's" });
            await session.SaveChangesAsync(Token);
        }

        source.Add("globex", shared);

        var message = Should.Throw<InvalidOperationException>(() => store.LightweightSession("globex")).Message;
        message.ShouldBe(StaticRefusalFor(shared, o => o.Schema.For<ShardedNote>()));

        // Refused before it got a database, and refused again on the next ask rather than cached
        store.Tenancy.AllDatabases().Select(x => x.TenantId).ShouldNotContain("globex");
        Should.Throw<InvalidOperationException>(() => store.Tenancy.DatabaseFor("globex"));
        Should.Throw<InvalidOperationException>(() => store.Tenancy.ExistingDatabaseFor("globex"));

        // The tenant already using the file keeps it
        await using var acme = store.QuerySession("acme");
        (await acme.Query<ShardedNote>().ToListAsync(Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_refresh_registers_every_other_tenant_and_then_throws_the_refusal()
    {
        var shared = ConnectionStringFor("shared.db");
        var source = SourceWithDefault().Add("acme", shared);

        await using var store = StoreFor(source);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        source.Add("globex", shared).Add("initech", ConnectionStringFor("initech.db"));

        var refusal = await Should.ThrowAsync<InvalidOperationException>(() => tenancy.RefreshAsync(Token).AsTask());
        refusal.Message.ShouldBe(StaticRefusalFor(shared));

        var registered = store.Tenancy.AllDatabases().Select(x => x.TenantId).ToList();
        registered.ShouldContain("acme");
        registered.ShouldContain("initech");
        registered.ShouldNotContain("globex");
    }

    public static TheoryData<string> Spellings() =>
        new("dot segment", "dot dot", "pooling", "other options", "file uri", "relative");

    private string Spell(string spelling)
    {
        var full = File("shared.db");

        return spelling switch
        {
            "dot segment" => $"Data Source={Path.Combine(_directory, ".", "shared.db")}",
            "dot dot" => $"Data Source={Path.Combine(_directory, "..", Path.GetFileName(_directory), "shared.db")}",
            "pooling" => $"Data Source={full};Pooling=False",
            "other options" => $"Data Source={full};Default Timeout=5;Mode=ReadWriteCreate",
            "file uri" => $"Data Source={new Uri(full).AbsoluteUri}",
            "relative" => $"Data Source={Path.GetRelativePath(Environment.CurrentDirectory, full)}",
            _ => throw new ArgumentOutOfRangeException(nameof(spelling))
        };
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public async Task another_spelling_of_the_same_file_is_refused_at_runtime(string spelling)
    {
        var source = SourceWithDefault().Add("acme", ConnectionStringFor("shared.db"));

        await using var store = StoreFor(source);

        source.Add("globex", Spell(spelling));

        var message = Should.Throw<InvalidOperationException>(() => store.LightweightSession("globex")).Message;
        message.ShouldContain("'acme', 'globex'");
        message.ShouldContain("TenancyStyle.Conjoined");
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void another_spelling_of_the_same_file_is_refused_at_startup(string spelling)
    {
        var source = SourceWithDefault()
            .Add("acme", ConnectionStringFor("shared.db"))
            .Add("globex", Spell(spelling));

        Should.Throw<InvalidOperationException>(() => StoreFor(source))
            .Message.ShouldContain("TenancyStyle.Conjoined");
    }

    [Fact]
    public async Task a_conjoined_store_lets_runtime_tenants_share_a_file()
    {
        var source = SourceWithDefault().Add("acme", ConnectionStringFor("shared.db"));

        await using var store = StoreFor(source, Conjoined);

        source.Add("globex", $"Data Source={Path.Combine(_directory, ".", "shared.db")}");

        var id = Guid.NewGuid();
        await using (var session = store.LightweightSession("acme"))
        {
            session.Store(new ShardedNote { Id = id, Text = "acme's" });
            await session.SaveChangesAsync(Token);
        }

        await using (var globex = store.QuerySession("globex"))
        {
            (await globex.LoadAsync<ShardedNote>(id, Token)).ShouldBeNull();
        }

        await using (var acme = store.QuerySession("acme"))
        {
            (await acme.LoadAsync<ShardedNote>(id, Token)).ShouldNotBeNull().Text.ShouldBe("acme's");
        }

        var file = store.Tenancy.SharedFiles().ShouldHaveSingleItem();
        file.TenantIds.ShouldBe(["acme", "globex"]);
    }

    [Fact]
    public void a_conjoined_store_with_in_memory_tenants_sharing_a_file_builds()
    {
        var shared = ConnectionStringFor("shared.db");
        var source = SourceWithDefault().Add("acme", shared).Add("globex", shared);

        using var store = StoreFor(source, Conjoined);

        store.Tenancy.SharedFiles().ShouldHaveSingleItem().TenantIds.ShouldBe(["acme", "globex"]);
    }

    [Fact]
    public async Task a_single_tenant_document_type_is_refused_for_a_runtime_tenant()
    {
        var source = SourceWithDefault().Add("acme", ConnectionStringFor("shared.db"));

        await using var store = StoreFor(source, o =>
        {
            o.Events.TenancyStyle = TenancyStyle.Conjoined;
            o.Schema.For<ShardedNote>();
        });

        source.Add("globex", ConnectionStringFor("shared.db"));

        Should.Throw<InvalidOperationException>(() => store.LightweightSession("globex"))
            .Message.ShouldContain(nameof(ShardedNote));
    }

    /// <summary>
    ///     A type mapped after the file became shared is caught where its table is provisioned, which needs
    ///     the shared files the session reads to include one shared at runtime.
    /// </summary>
    [Fact]
    public async Task a_lazily_mapped_type_is_refused_once_a_runtime_tenant_shares_the_file()
    {
        var source = SourceWithDefault().Add("acme", ConnectionStringFor("shared.db"));

        await using var store = StoreFor(source, Conjoined);

        source.Add("globex", ConnectionStringFor("shared.db"));

        await using var session = store.LightweightSession("globex");
        session.Store(new UnregisteredTackleBox { Id = Guid.NewGuid(), Owner = "globex" });

        (await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync(Token)))
            .Message.ShouldContain(nameof(UnregisteredTackleBox));
    }

    [Fact]
    public async Task a_removed_tenant_stops_counting()
    {
        var shared = ConnectionStringFor("shared.db");
        var source = SourceWithDefault().Add("acme", shared);

        await using var store = StoreFor(source);
        store.Tenancy.DatabaseFor("acme");

        source.Remove("acme");
        source.Add("globex", shared);

        store.Tenancy.DatabaseFor("globex").TenantId.ShouldBe("globex");
    }

    [Fact]
    public void two_files_are_still_two()
    {
        var source = SourceWithDefault()
            .Add("acme", ConnectionStringFor("acme.db"))
            .Add("globex", ConnectionStringFor("globex.db"));

        using var store = StoreFor(source);

        store.Tenancy.DatabaseFor("acme").ShouldNotBeSameAs(store.Tenancy.DatabaseFor("globex"));
        store.Tenancy.SharedFiles().ShouldBeEmpty();
    }

    /// <summary>
    ///     A dynamic tenancy builds a database per tenant, and a private in-memory database is one per
    ///     database, so two tenants over <c>:memory:</c> share nothing.
    /// </summary>
    [Fact]
    public void private_memory_databases_are_not_shared()
    {
        var source = SourceWithDefault()
            .Add("acme", "Data Source=:memory:")
            .Add("globex", "Data Source=:memory:");

        using var store = StoreFor(source);

        store.Tenancy.DatabaseFor("acme").ShouldNotBeSameAs(store.Tenancy.DatabaseFor("globex"));
        store.Tenancy.SharedFiles().ShouldBeEmpty();
    }

    // ---- the registry source ----

    private DocumentStore RegistryStoreFor(TemporaryDatabase registry, out MasterTableTenantSource source,
        Action<StoreOptions>? configure = null, Action<MasterTableTenancyOptions<SqliteDataSource>>? seed = null)
    {
        MasterTableTenantSource? built = null;

        var store = DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            configure?.Invoke(o);

            built = o.MultiTenantedDatabasesInRegistry(x =>
            {
                x.ConnectionString = registry.ConnectionString;
                x.SeedDatabases.RegisterDefault(ConnectionStringFor("main.db"));
                seed?.Invoke(x);
            });
        });

        source = built!;

        return store;
    }

    [Fact]
    public void seeded_registry_tenants_sharing_a_file_refuse_the_store_at_startup()
    {
        using var registry = TemporaryDatabase.Create("registry_733");
        var shared = ConnectionStringFor("shared.db");

        var message = Should.Throw<InvalidOperationException>(() => RegistryStoreFor(registry, out _,
            seed: x =>
            {
                x.SeedDatabases.Register("acme", shared);
                x.SeedDatabases.Register("globex", shared);
            })).Message;

        message.ShouldBe(StaticRefusalFor(shared));
    }

    [Fact]
    public async Task a_registry_tenant_added_later_over_a_known_file_is_refused()
    {
        using var registry = TemporaryDatabase.Create("registry_733");

        await using var store = RegistryStoreFor(registry, out var source);

        await source.AddTenantAsync("acme", ConnectionStringFor("shared.db"), Token);
        store.Tenancy.DatabaseFor("acme");

        await source.AddTenantAsync("globex", Spell("dot segment"), Token);

        var message = Should.Throw<InvalidOperationException>(() => store.LightweightSession("globex")).Message;
        message.ShouldContain("'acme', 'globex'");
        message.ShouldContain("TenancyStyle.Conjoined");
    }

    /// <summary>
    ///     The control table's rows are read by a refresh, which is where a store starting over a registry
    ///     another process filled meets them.
    /// </summary>
    [Fact]
    public async Task registry_rows_sharing_a_file_are_refused_on_refresh()
    {
        using var registry = TemporaryDatabase.Create("registry_733");
        var shared = ConnectionStringFor("shared.db");

        await using (var writer = RegistryStoreFor(registry, out var writing))
        {
            await writing.AddTenantAsync("acme", shared, Token);
            await writing.AddTenantAsync("globex", shared, Token);
            await writing.AddTenantAsync("initech", ConnectionStringFor("initech.db"), Token);
        }

        await using var store = RegistryStoreFor(registry, out _);

        var refusal = await Should.ThrowAsync<InvalidOperationException>(
            () => store.ApplyAllConfiguredChangesToDatabaseAsync(Token));
        refusal.Message.ShouldContain("'acme', 'globex'");
        refusal.Message.ShouldContain("TenancyStyle.Conjoined");

        // The rest of the table registered
        store.Tenancy.AllDatabases().Select(x => x.TenantId).ShouldContain("initech");
    }

    [Fact]
    public async Task a_conjoined_registry_store_lets_tenants_share_a_file()
    {
        using var registry = TemporaryDatabase.Create("registry_733");
        var shared = ConnectionStringFor("shared.db");

        await using var store = RegistryStoreFor(registry, out var source, Conjoined);

        await source.AddTenantAsync("acme", shared, Token);
        await source.AddTenantAsync("globex", $"{shared};Pooling=False", Token);

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using (var session = store.LightweightSession("globex"))
        {
            session.Store(new ShardedNote { Id = Guid.NewGuid(), Text = "globex's" });
            await session.SaveChangesAsync(Token);
        }

        await using var acme = store.QuerySession("acme");
        (await acme.Query<ShardedNote>().ToListAsync(Token)).ShouldBeEmpty();

        store.Tenancy.SharedFiles().ShouldHaveSingleItem().TenantIds.ShouldBe(["acme", "globex"]);
    }
}
