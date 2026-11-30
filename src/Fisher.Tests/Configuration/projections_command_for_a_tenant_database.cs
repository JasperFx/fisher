using Fisher.Events.Daemon;
using Fisher.Storage;
using JasperFx;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Spectre.Console;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#698 (the Fisher side of polecat#1152): <c>projections rebuild -p {projection} -t {tenant}</c> on a
///     database-per-tenant store. JasperFx picks the database whose descriptor lists the tenant, then builds the
///     daemon with that database's <em>identifier</em>. Run through <c>RunJasperFxCommands</c>, the way an operator
///     runs it.
/// </summary>
/// <remarks>
///     <para>
///         Two things failed. Every Fisher descriptor listed no tenants, so <c>-t</c> matched no database, and the
///         command printed "No projections or databases match the selected filters" and exited 0, having rebuilt
///         nothing. And a file several tenants share is identified as <c>"a+b"</c>, which
///         <see cref="DocumentStore.BuildProjectionDaemonAsync" /> read only as a tenant id and refused.
///     </para>
///     <para>
///         Every test asserts the other tenant's projection was <em>not</em> rebuilt, because rebuilding every
///         database would pass the "it rebuilt" half.
///     </para>
/// </remarks>
[Collection(ConsoleWritingCollection.Name)]
public class projections_command_for_a_tenant_database : IAsyncLifetime
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-698-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var file in Directory.EnumerateFiles(_directory))
        {
            SqliteConnection.ClearPool(new SqliteConnection(ConnectionStringFor(file)));
        }

        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    private static string ConnectionStringFor(string path)
        => new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    private string FileFor(string name) => ConnectionStringFor(Path.Combine(_directory, name + ".db"));

    // ---- the configurations ----

    private static void Projecting(StoreOptions options)
    {
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.Projections.Snapshot<SightingTally>(SnapshotLifecycle.Async);
    }

    private Action<StoreOptions> FilePerTenant => options =>
    {
        Projecting(options);
        options.MultiTenantedDatabases(x => x.AddTenant("north", FileFor("north")).AddTenant("south", FileFor("south")));
    };

    /// <remarks>
    ///     north and alder share a file, which is identified as <c>"alder+north"</c>; south has its own. A shared file
    ///     needs conjoined events and a multi-tenanted snapshot (fisher#257, fisher#335).
    /// </remarks>
    private Action<StoreOptions> SharedFile => options =>
    {
        Projecting(options);
        options.Events.TenancyStyle = TenancyStyle.Conjoined;
        options.Schema.For<SightingTally>().MultiTenanted();
        options.MultiTenantedDatabases(x => x
            .AddTenant("north", FileFor("shared"))
            .AddTenant("alder", FileFor("shared"))
            .AddTenant("south", FileFor("south")));
    };

    /// <remarks>
    ///     The tenants are whatever files the directory holds, and the store running the command has resolved none
    ///     of them but the default.
    /// </remarks>
    private Action<StoreOptions> Directory_ => options =>
    {
        Projecting(options);
        options.MultiTenantedDatabasesInDirectory(_directory);
    };

    // ---- the command ----

    [Fact]
    public async Task rebuild_for_one_tenant_rebuilds_only_that_tenants_file()
    {
        var (north, south) = await SeedAsync(FilePerTenant, "north", "south");

        var (exitCode, output) = await RunAsync(FilePerTenant, "rebuild", "-p", nameof(SightingTally), "-t", "north");

        output.ShouldNotContain("No projections or databases match");
        output.ShouldNotContain("Errors detected");
        exitCode.ShouldBe(0, output);

        (await TallyAsync(FilePerTenant, "north", north)).ShouldBe(3);
        (await TallyAsync(FilePerTenant, "south", south)).ShouldBeNull();
    }

    [Fact]
    public async Task rebuild_for_a_tenant_in_a_shared_file_rebuilds_that_file()
    {
        var (north, south) = await SeedAsync(SharedFile, "north", "south");

        var (exitCode, output) = await RunAsync(SharedFile, "rebuild", "-p", nameof(SightingTally), "-t", "north");

        output.ShouldNotContain("No projections or databases match");
        output.ShouldNotContain("Errors detected");
        exitCode.ShouldBe(0, output);

        (await TallyAsync(SharedFile, "north", north)).ShouldBe(3);
        (await TallyAsync(SharedFile, "south", south)).ShouldBeNull();
    }

    [Fact]
    public async Task rebuild_for_a_shared_file_by_its_database_identifier()
    {
        var (north, south) = await SeedAsync(SharedFile, "north", "south");

        var (exitCode, output) =
            await RunAsync(SharedFile, "rebuild", "-p", nameof(SightingTally), "-d", "alder+north");

        output.ShouldNotContain("Errors detected");
        exitCode.ShouldBe(0, output);

        (await TallyAsync(SharedFile, "north", north)).ShouldBe(3);
        (await TallyAsync(SharedFile, "south", south)).ShouldBeNull();
    }

    [Fact]
    public async Task rebuild_for_a_tenant_found_in_the_directory()
    {
        var (north, south) = await SeedAsync(Directory_, "north", "south");

        var (exitCode, output) = await RunAsync(Directory_, "rebuild", "-p", nameof(SightingTally), "-t", "south");

        output.ShouldNotContain("No projections or databases match");
        output.ShouldNotContain("Errors detected");
        exitCode.ShouldBe(0, output);

        (await TallyAsync(Directory_, "south", south)).ShouldBe(1);
        (await TallyAsync(Directory_, "north", north)).ShouldBeNull();
    }

    // ---- the daemon, built directly ----

    [Fact]
    public async Task each_database_describes_the_tenants_it_holds()
    {
        await using var store = DocumentStore.For(SharedFile);

        var usage = await ((JasperFx.Events.IEventStore)store).TryCreateUsage(Token);

        var databases = usage.ShouldNotBeNull().Database.Databases.ToDictionary(x => x.Identifier);
        databases["alder+north"].TenantIds.ShouldBe(["alder", "north"], ignoreOrder: true);
        databases["south"].TenantIds.ShouldBe(["south"]);
    }

    [Fact]
    public async Task a_daemon_can_be_built_for_a_shared_file_by_its_identifier()
    {
        await using var store = DocumentStore.For(SharedFile);
        var shared = store.Tenancy.DatabaseFor("north");
        shared.Identifier.ShouldBe("alder+north");

        using var byIdentifier = await store.BuildProjectionDaemonAsync("alder+north");
        ((FisherProjectionDaemon)byIdentifier).Database.ShouldBeSameAs(shared);

        // Case-insensitive, as the command's own -d match is
        using var byOtherCasing = await store.BuildProjectionDaemonAsync("ALDER+NORTH");
        ((FisherProjectionDaemon)byOtherCasing).Database.ShouldBeSameAs(shared);

        // Still a tenant id first
        using var byTenant = await store.BuildProjectionDaemonAsync("alder");
        ((FisherProjectionDaemon)byTenant).Database.ShouldBeSameAs(shared);
    }

    [Fact]
    public async Task a_value_that_is_neither_a_tenant_nor_a_database_identifier_is_refused()
    {
        await using var store = DocumentStore.For(SharedFile);

        await Should.ThrowAsync<UnknownTenantException>(async () =>
            await store.BuildProjectionDaemonAsync("north+south"));
    }

    // ---- helpers ----

    private async Task<(Guid North, Guid South)> SeedAsync(Action<StoreOptions> configure, string first,
        string second)
    {
        await using var store = DocumentStore.For(configure);

        var north = await AppendAsync(store, first, 3);
        var south = await AppendAsync(store, second, 1);

        // No daemon has run, so nothing is projected until the rebuild does it
        (await TallyAsync(store, first, north)).ShouldBeNull();
        (await TallyAsync(store, second, south)).ShouldBeNull();

        return (north, south);
    }

    private static async Task<Guid> AppendAsync(DocumentStore store, string tenantId, int count)
    {
        var id = Guid.NewGuid();

        await using var session = store.LightweightSession(tenantId);
        session.Events.StartStream<SightingTally>(id,
            Enumerable.Range(0, count).Select(object (_) => new SightingRecorded("heron")).ToArray());
        await session.SaveChangesAsync(Token);

        return id;
    }

    private static async Task<int?> TallyAsync(Action<StoreOptions> configure, string tenantId, Guid id)
    {
        await using var store = DocumentStore.For(configure);
        return await TallyAsync(store, tenantId, id);
    }

    private static async Task<int?> TallyAsync(DocumentStore store, string tenantId, Guid id)
    {
        await using var session = store.QuerySession(tenantId);
        return (await session.LoadAsync<SightingTally>(id, Token))?.Count;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(Action<StoreOptions> configure,
        params string[] arguments)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 500;

        var original = AnsiConsole.Console;
        AnsiConsole.Console = console;
        try
        {
            var exitCode = await Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddFisher(configure))
                .RunJasperFxCommands(["projections", .. arguments]);

            return (exitCode, writer.ToString());
        }
        finally
        {
            AnsiConsole.Console = original;
        }
    }
}
