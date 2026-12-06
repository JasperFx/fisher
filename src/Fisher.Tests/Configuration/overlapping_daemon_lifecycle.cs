using Fisher.Events.Daemon;
using Fisher.Storage;
using JasperFx;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#718, the port of marten#5843 (jasperfx#1148). Under <c>WebApplicationFactory</c> or Alba with JasperFx's
///     <c>RunCommand</c>, two <c>IHost.StopAsync</c> calls are in flight at once and both reach the projection
///     coordinator. Fisher's coordinator doesn't derive from JasperFx's <c>ProjectionCoordinatorBase</c>, so its
///     start, stop, pause and the tenant sweeps have to be serialized by the coordinator itself.
/// </summary>
/// <remarks>
///     Against a dynamic tenancy, where the coordinator also owns a tenant poller and can gain daemons from
///     <c>DaemonForDatabase</c>, which is where the unserialized version shared the poller's cancellation source and
///     enumerated its daemon list while another call added to it.
/// </remarks>
public class overlapping_daemon_lifecycle : IAsyncLifetime
{
    private static readonly TimeSpan OverlapTimeout = TimeSpan.FromSeconds(30);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-overlap-" + Guid.NewGuid().ToString("n")[..8]);

    private InMemoryTenantSource _source = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string ConnectionStringFor(string tenantId)
        => new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, $"{tenantId}.db") }.ToString();

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);

        _source = new InMemoryTenantSource()
            .Add(StorageConstants.DefaultTenantId, ConnectionStringFor("default"))
            .Add("north", ConnectionStringFor("north"))
            .Add("south", ConnectionStringFor("south"));

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A tenant file still held by a pooled connection; the directory is under temp.
        }

        return ValueTask.CompletedTask;
    }

    private Task<IHost> StartedHost()
        => Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddFisher(options =>
                {
                    options.AutoCreateSchemaObjects = AutoCreate.All;
                    options.MultiTenantedDatabasesFrom(_source);
                    options.Projections.Snapshot<SightingTally>(SnapshotLifecycle.Async);
                })
                .AddAsyncDaemon())
            .StartAsync(Token);

    private static async Task OverlapAsync(int callers, Func<int, Task> call)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, callers)
            .Select(i => Task.Run(async () =>
            {
                await gate.Task;
                await call(i);
            }))
            .ToArray();

        gate.SetResult();

        // Bounded so a regression fails instead of hanging the run
        await Should.NotThrowAsync(() => Task.WhenAll(calls).WaitAsync(OverlapTimeout));
    }

    private static async Task<string[]> DatabasesWithADaemonAsync(IProjectionCoordinator coordinator)
        => (await coordinator.AllDaemonsAsync())
            .Select(x => ((FisherProjectionDaemon)x).Database.Identifier)
            .ToArray();

    [Fact]
    public async Task overlapping_stops_and_pauses_never_throw()
    {
        using var host = await StartedHost();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        for (var round = 0; round < 20; round++)
        {
            await coordinator.ResumeAsync();

            await OverlapAsync(16, i => i % 2 == 0
                ? ((IHostedService)coordinator).StopAsync(CancellationToken.None)
                : coordinator.PauseAsync());
        }

        await host.StopAsync(Token);
    }

    [Fact]
    public async Task starts_racing_stops_and_tenant_lookups_keep_one_daemon_per_database()
    {
        using var host = await StartedHost();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();
        var south = (await DatabasesWithADaemonAsync(coordinator)).Single(x => x.Contains("south"));

        for (var round = 0; round < 20; round++)
        {
            await OverlapAsync(16, async i =>
            {
                switch (i % 4)
                {
                    case 0:
                        await ((IHostedService)coordinator).StopAsync(CancellationToken.None);
                        break;
                    case 1:
                        await coordinator.ResumeAsync();
                        break;
                    case 2:
                        await coordinator.PauseAsync();
                        break;
                    default:
                        // A lookup that can start daemons of its own, racing the lifecycle calls
                        await coordinator.DaemonForDatabase(south);
                        await coordinator.AllDaemonsAsync();
                        break;
                }
            });
        }

        await coordinator.ResumeAsync();

        var databases = await DatabasesWithADaemonAsync(coordinator);
        databases.Length.ShouldBe(3);
        databases.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(3);

        await host.StopAsync(Token);
    }
}
