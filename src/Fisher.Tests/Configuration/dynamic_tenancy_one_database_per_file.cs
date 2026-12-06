using Fisher.Events.Daemon;
using Fisher.Linq;
using Fisher.Storage;
using Fisher.Tests.Events;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Weasel.Core.MultiTenancy;
using Weasel.Sqlite;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#737: two runtime tenants sharing one SQLite file, which a conjoined store allows since fisher#733,
///     get one <see cref="FisherDatabase" /> between them, as fisher#252 made <see cref="SeparateDatabaseTenancy" />
///     build one per file. Before, each tenant had its own database over the file: <c>AllDatabases()</c> listed
///     the file twice, a fan-out read it twice, two connection pools opened it and two daemons projected one
///     conjoined event table.
/// </summary>
public class dynamic_tenancy_one_database_per_file : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-737-" + Guid.NewGuid().ToString("N"));

    public dynamic_tenancy_one_database_per_file()
    {
        Directory.CreateDirectory(_directory);
    }

    // Every test disposes its store, which releases its own pools. Never ClearAllPools(): it is process-wide
    // and empties the pools of tests running beside this one.
    public void Dispose()
    {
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

    /// <summary>The issue's repro: acme and globex on one file, the default tenant on its own.</summary>
    private InMemoryTenantSource SharedSource()
        => new InMemoryTenantSource()
            .Add(StorageConstants.DefaultTenantId, ConnectionStringFor("main.db"))
            .Add("acme", ConnectionStringFor("shared.db"))
            .Add("globex", ConnectionStringFor("shared.db"));

    private static void Conjoined(StoreOptions o)
    {
        o.Events.TenancyStyle = TenancyStyle.Conjoined;
        o.Schema.For<ShardedNote>().MultiTenanted();
    }

    private static DocumentStore StoreFor(ITenantSource source)
        => DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            Conjoined(o);
            o.MultiTenantedDatabasesFrom(source);
        });

    /// <summary>
    ///     Whether anything still holds the shared file open. SQLite deletes the <c>-wal</c> sidecar when the
    ///     last connection to a WAL database closes, so its presence says the pool is still holding one.
    /// </summary>
    private bool IsOpen(string name) => System.IO.File.Exists(File(name) + "-wal");

    /// <summary>Wait for a released pool's last connection to close; see pooled_connection_release.</summary>
    private async Task ShouldCloseAsync(string name)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);

        while (IsOpen(name) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20, Token);
        }

        IsOpen(name).ShouldBeFalse($"'{name}' was never released.");
    }

    private static async Task StoreNoteAsync(DocumentStore store, string tenantId, Guid id, string text)
    {
        await using var session = store.LightweightSession(tenantId);
        session.Store(new ShardedNote { Id = id, Text = text });
        await session.SaveChangesAsync(Token);
    }

    private static async Task<IReadOnlyList<ShardedNote>> NotesAsync(DocumentStore store, string tenantId)
    {
        await using var session = store.QuerySession(tenantId);
        return await session.Query<ShardedNote>().ToListAsync(Token);
    }

    // ---- one database per file ----

    [Fact]
    public async Task tenants_sharing_a_file_share_one_database()
    {
        await using var store = StoreFor(SharedSource());
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        await tenancy.RefreshAsync(Token);

        var acme = tenancy.DatabaseFor("acme");
        tenancy.DatabaseFor("globex").ShouldBeSameAs(acme);
        tenancy.ExistingDatabaseFor("GLOBEX").ShouldBeSameAs(acme);

        // The default tenant's file and the shared one: two files, two databases
        tenancy.AllDatabases().Count.ShouldBe(2);
        tenancy.AllDatabases().Count(x => ReferenceEquals(x, acme)).ShouldBe(1);

        // Named and attributed the way SeparateDatabaseTenancy names a shared file
        acme.Identifier.ShouldBe("acme+globex");
        acme.TenantId.ShouldBeNull();
        acme.TenantIds.OrderBy(x => x, StringComparer.Ordinal).ShouldBe(["acme", "globex"]);

        // Each tenant keeps its own spelling, though the database has no tenant to read it from
        tenancy.TenantIdFor("ACME").ShouldBe("acme");
        tenancy.TenantIdFor("Globex").ShouldBe("globex");
    }

    [Fact]
    public async Task tenants_in_one_file_still_see_only_their_own_rows()
    {
        await using var store = StoreFor(SharedSource());

        await StoreNoteAsync(store, "acme", Guid.NewGuid(), "acme's");
        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's");

        store.Tenancy.DatabaseFor("acme").ShouldBeSameAs(store.Tenancy.DatabaseFor("globex"));

        (await NotesAsync(store, "acme")).ShouldHaveSingleItem().Text.ShouldBe("acme's");
        (await NotesAsync(store, "globex")).ShouldHaveSingleItem().Text.ShouldBe("globex's");
    }

    /// <summary>
    ///     The fan-out fisher#252 found: a store-global listing read the shared file once per tenant, so every
    ///     stream in it came back twice.
    /// </summary>
    [Fact]
    public async Task a_store_global_stream_listing_reads_a_shared_file_once()
    {
        await using var store = StoreFor(SharedSource());

        var acme = Guid.NewGuid();
        var globex = Guid.NewGuid();

        await using (var session = store.LightweightSession("acme"))
        {
            session.Events.StartStream<Quest>(acme, new QuestStarted("Chart the Minch"));
            await session.SaveChangesAsync(Token);
        }

        await using (var session = store.LightweightSession("globex"))
        {
            session.Events.StartStream<Quest>(globex, new QuestStarted("Chart the Solent"));
            await session.SaveChangesAsync(Token);
        }

        var streams = await ((IEventStore)store).GetRecentStreamsAsync(100, Token);

        streams.Count.ShouldBe(2);
        streams.Single(x => x.StreamId == acme.ToString()).TenantId.ShouldBe("acme");
        streams.Single(x => x.StreamId == globex.ToString()).TenantId.ShouldBe("globex");
    }

    /// <summary>
    ///     A tenant the source only learns of after the first has resolved joins the first one's database, and
    ///     the database stops claiming a tenant from then on.
    /// </summary>
    [Fact]
    public async Task a_tenant_added_later_joins_the_files_database()
    {
        var source = new InMemoryTenantSource()
            .Add(StorageConstants.DefaultTenantId, ConnectionStringFor("main.db"))
            .Add("acme", ConnectionStringFor("shared.db"));

        await using var store = StoreFor(source);

        var acme = store.Tenancy.DatabaseFor("acme");
        acme.TenantId.ShouldBe("acme");

        // Another spelling of the same file
        source.Add("globex", $"Data Source={Path.Combine(_directory, ".", "shared.db")}");

        var globex = store.Tenancy.DatabaseFor("globex");
        globex.ShouldBeSameAs(acme);

        // Kept its name, which a running daemon is keyed by, and no longer claims to be acme's
        acme.Identifier.ShouldBe("acme");
        acme.TenantId.ShouldBeNull();
        store.Tenancy.AllDatabases().Count.ShouldBe(2);

        store.Tenancy.TenantIdFor("GLOBEX").ShouldBe("globex");
        store.Tenancy.TenantIdFor("ACME").ShouldBe("acme");

        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's");
        (await NotesAsync(store, "acme")).ShouldBeEmpty();
    }

    // ---- revocation ----

    [Fact]
    public async Task suspending_one_tenant_leaves_the_other_its_database()
    {
        var source = SharedSource();
        await using var store = StoreFor(source);

        await StoreNoteAsync(store, "acme", Guid.NewGuid(), "acme's");
        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's");

        var shared = store.Tenancy.DatabaseFor("globex");
        store.Tenancy.DatabaseFor("acme").ShouldBeSameAs(shared);

        source.SetActive("acme", false);

        Should.Throw<Fisher.Storage.DisabledTenantException>(() => store.Tenancy.DatabaseFor("acme"));

        // globex still has the same database, still listed, its pool not released
        store.Tenancy.DatabaseFor("globex").ShouldBeSameAs(shared);
        store.Tenancy.AllDatabases().ShouldContain(shared);
        shared.TenantIds.ShouldBe(["globex"]);
        IsOpen("shared.db").ShouldBeTrue();

        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's second");
        (await NotesAsync(store, "globex")).Count.ShouldBe(2);

        // And acme comes back to the same database, with its rows
        source.SetActive("acme", true);
        store.Tenancy.DatabaseFor("acme").ShouldBeSameAs(shared);
        (await NotesAsync(store, "acme")).ShouldHaveSingleItem().Text.ShouldBe("acme's");
    }

    [Fact]
    public async Task removing_the_last_tenant_disposes_the_database()
    {
        var source = SharedSource();
        await using var store = StoreFor(source);

        await StoreNoteAsync(store, "acme", Guid.NewGuid(), "acme's");
        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's");

        var shared = store.Tenancy.DatabaseFor("acme");
        store.Tenancy.DatabaseFor("globex").ShouldBeSameAs(shared);

        source.Remove("acme");

        store.Tenancy.AllDatabases().ShouldContain(shared);
        IsOpen("shared.db").ShouldBeTrue();

        source.Remove("globex");

        store.Tenancy.AllDatabases().ShouldNotContain(shared);
        store.Tenancy.AllDatabases().Count.ShouldBe(1);
        await ShouldCloseAsync("shared.db");
    }

    /// <summary>
    ///     A file that has held two tenants keeps both tenants' rows, so a database rebuilt over it for one
    ///     tenant must not claim the file as that tenant's: the daemon would stamp the other tenant's events
    ///     as its own.
    /// </summary>
    [Fact]
    public void a_file_that_was_shared_stays_shared_when_one_tenant_comes_back()
    {
        var source = SharedSource();
        using var store = StoreFor(source);

        var first = store.Tenancy.DatabaseFor("acme");
        store.Tenancy.DatabaseFor("globex");

        source.SetActive("acme", false);
        source.SetActive("globex", false);
        store.Tenancy.AllDatabases().ShouldNotContain(first);

        source.SetActive("acme", true);

        var second = store.Tenancy.DatabaseFor("acme");
        second.ShouldNotBeSameAs(first);
        second.TenantId.ShouldBeNull();
    }

    [Fact]
    public async Task forgetting_a_tenant_keeps_a_database_another_tenant_uses()
    {
        await using var store = StoreFor(SharedSource());
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        await StoreNoteAsync(store, "acme", Guid.NewGuid(), "acme's");
        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's");

        var shared = tenancy.DatabaseFor("acme");
        tenancy.DatabaseFor("globex").ShouldBeSameAs(shared);

        (await tenancy.ForgetTenantAsync("acme")).ShouldBeTrue();

        tenancy.AllDatabases().ShouldContain(shared);
        IsOpen("shared.db").ShouldBeTrue();
        (await NotesAsync(store, "globex")).ShouldHaveSingleItem();

        // A forgotten tenant resolves again, to the database its file still has
        tenancy.DatabaseFor("acme").ShouldBeSameAs(shared);

        (await tenancy.ForgetTenantAsync("acme")).ShouldBeTrue();
        (await tenancy.ForgetTenantAsync("globex")).ShouldBeTrue();

        tenancy.AllDatabases().ShouldNotContain(shared);
        await ShouldCloseAsync("shared.db");
    }

    // ---- daemons ----

    private DocumentStore ProjectingStoreFor(ITenantSource source)
        => DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            Conjoined(o);
            o.Schema.For<SightingTally>().MultiTenanted();
            o.Projections.Snapshot<SightingTally>(SnapshotLifecycle.Async);
            o.MultiTenantedDatabasesFrom(source);
        });

    private static async Task AppendSightingsAsync(DocumentStore store, string tenantId, params string[] species)
    {
        await using var session = store.LightweightSession(tenantId);
        session.Events.StartStream<SightingTally>(Guid.NewGuid(),
            species.Select(object (x) => new SightingRecorded(x)).ToArray());
        await session.SaveChangesAsync(Token);
    }

    private static async Task<int> TallyAsync(DocumentStore store, string tenantId)
    {
        await using var session = store.QuerySession(tenantId);
        return (await session.Query<SightingTally>().ToListAsync(Token)).Sum(x => x.Count);
    }

    /// <summary>
    ///     One daemon over the shared file, which projects each tenant's events as that tenant's.
    /// </summary>
    [Fact]
    public async Task one_daemon_projects_a_shared_file()
    {
        await using var store = ProjectingStoreFor(SharedSource());
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await AppendSightingsAsync(store, "acme", "Osprey", "Kite");
        await AppendSightingsAsync(store, "globex", "Petrel");

        var daemons = await store.BuildProjectionDaemonsAsync();

        try
        {
            // The default tenant's file and the shared one
            daemons.Count.ShouldBe(2);

            foreach (var daemon in daemons)
            {
                await daemon.StartAllAsync();
            }

            foreach (var database in store.Tenancy.AllDatabases())
            {
                await database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
            }

            (await TallyAsync(store, "acme")).ShouldBe(2);
            (await TallyAsync(store, "globex")).ShouldBe(1);
        }
        finally
        {
            foreach (var daemon in daemons)
            {
                await daemon.StopAllAsync();
                daemon.Dispose();
            }
        }
    }

    private static async Task<IProjectionDaemon[]> DaemonsAsync(IProjectionCoordinator coordinator)
        => (await coordinator.AllDaemonsAsync()).ToArray();

    private static FisherDatabase DatabaseOf(IProjectionDaemon daemon)
        => (FisherDatabase)((FisherProjectionDaemon)daemon).Database;

    /// <summary>
    ///     The hosted daemon runs one daemon per file, keeps it while any tenant in the file is routable, and
    ///     retires it with the last one.
    /// </summary>
    [Fact]
    public async Task the_hosted_daemon_runs_one_daemon_per_file_until_its_last_tenant_goes()
    {
        var source = SharedSource();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddFisher(o =>
                {
                    o.AutoCreateSchemaObjects = AutoCreate.All;
                    Conjoined(o);
                    o.Schema.For<SightingTally>().MultiTenanted();
                    o.Projections.Snapshot<SightingTally>(SnapshotLifecycle.Async);
                    o.MultiTenantedDatabasesFrom(source);
                })
                .AddAsyncDaemon())
            .StartAsync(Token);

        try
        {
            var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();
            var store = (DocumentStore)host.Services.GetRequiredService<IDocumentStore>();
            var shared = store.Tenancy.DatabaseFor("acme");

            var daemons = await DaemonsAsync(coordinator);
            daemons.Length.ShouldBe(2);
            var sharedDaemon = daemons.Single(x => ReferenceEquals(DatabaseOf(x), shared));

            // One tenant suspended: the file still has a routable tenant, so its daemon keeps running
            source.SetActive("acme", false);
            await coordinator.ResumeAsync();

            daemons = await DaemonsAsync(coordinator);
            daemons.Length.ShouldBe(2);
            daemons.ShouldContain(sharedDaemon);

            // The last one removed: the database is disposed and its daemon retired
            source.Remove("globex");
            await coordinator.ResumeAsync();

            daemons = await DaemonsAsync(coordinator);
            daemons.ShouldHaveSingleItem();
            daemons.ShouldNotContain(sharedDaemon);
        }
        finally
        {
            await host.StopAsync(Token);
        }
    }

    // ---- the registry source ----

    private DocumentStore RegistryStoreFor(TemporaryDatabase registry, out MasterTableTenantSource source)
    {
        MasterTableTenantSource? built = null;

        var store = DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            Conjoined(o);

            built = o.MultiTenantedDatabasesInRegistry(x =>
            {
                x.ConnectionString = registry.ConnectionString;
                x.SeedDatabases.RegisterDefault(ConnectionStringFor("main.db"));
            });
        });

        source = built!;

        return store;
    }

    [Fact]
    public async Task registry_tenants_sharing_a_file_share_one_database()
    {
        using var registry = TemporaryDatabase.Create("registry_737");
        var shared = ConnectionStringFor("shared.db");

        await using var store = RegistryStoreFor(registry, out var source);

        await source.AddTenantAsync("acme", shared, Token);
        await source.AddTenantAsync("globex", $"{shared};Pooling=False", Token);

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var database = store.Tenancy.DatabaseFor("acme");
        store.Tenancy.DatabaseFor("globex").ShouldBeSameAs(database);
        database.TenantId.ShouldBeNull();
        store.Tenancy.AllDatabases().Count.ShouldBe(2);

        await StoreNoteAsync(store, "globex", Guid.NewGuid(), "globex's");

        // Suspending acme leaves globex its database
        await source.SuspendTenantAsync("acme", Token);

        store.Tenancy.DatabaseFor("globex").ShouldBeSameAs(database);
        store.Tenancy.AllDatabases().ShouldContain(database);
        (await NotesAsync(store, "globex")).ShouldHaveSingleItem();
    }

    /// <summary>
    ///     A store starting over a control table another process filled meets the rows at its first refresh.
    /// </summary>
    [Fact]
    public async Task registry_rows_sharing_a_file_are_one_database_after_a_refresh()
    {
        using var registry = TemporaryDatabase.Create("registry_737");
        var shared = ConnectionStringFor("shared.db");

        await using (var writer = RegistryStoreFor(registry, out var writing))
        {
            await writing.AddTenantAsync("acme", shared, Token);
            await writing.AddTenantAsync("globex", shared, Token);
            await writing.AddTenantAsync("initech", ConnectionStringFor("initech.db"), Token);
        }

        await using var store = RegistryStoreFor(registry, out _);
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        // main, shared and initech's
        store.Tenancy.AllDatabases().Count.ShouldBe(3);
        store.Tenancy.DatabaseFor("acme").ShouldBeSameAs(store.Tenancy.DatabaseFor("globex"));
        store.Tenancy.DatabaseFor("initech").TenantId.ShouldBe("initech");
    }
}
