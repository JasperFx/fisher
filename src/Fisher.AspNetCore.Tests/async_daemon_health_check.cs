using Fisher.AspNetCore.Daemon;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fisher.AspNetCore.Tests;

public interface ILagStore : IDocumentStore;

/// <summary>
///     fisher#728 (parity with Marten's <c>AddMartenAsyncDaemonHealthCheck</c>): the projection-lag health check,
///     driven by a real daemon.
/// </summary>
/// <remarks>
///     <para>
///         A shard is made to lag by stopping it and appending past it, then waiting for the high-water mark to reach
///         the new events, so nothing here sleeps and nothing writes a progression row. The clock is the one thing
///         faked, and only on the check's side.
///     </para>
///     <para>
///         The daemon is built from the store rather than hosted: a hosted coordinator would restart a stopped shard
///         on its next poll. And the daemon stops its high-water agent when its last shard stops, which is why a
///         second projection keeps running beside the one that lags.
///     </para>
/// </remarks>
public class async_daemon_health_check : IAsyncLifetime
{
    private const int MaxEventLag = 5;
    private const string DefaultName = nameof(AsyncDaemonHealthCheckExtensions.AsyncDaemonHealthCheck);

    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("lag-health");
    private ServiceProvider? _services;
    private IProjectionDaemon? _daemon;

    // The shards of the two projections, as the store names them
    private string _laggingShard = null!;
    private string _runningShard = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_daemon is not null)
        {
            await _daemon.StopAllAsync();
            _daemon.Dispose();
        }

        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        _database.Dispose();
    }

    public record Hauled(string Species);

    public class Haul
    {
        public Guid Id { get; set; }
        public int Count { get; set; }

        public void Apply(Hauled _) => Count++;
    }

    /// <summary>Keeps running while <see cref="Haul" /> is stopped, so the high-water agent does too.</summary>
    public class Tally
    {
        public Guid Id { get; set; }
        public int Count { get; set; }

        public void Apply(Hauled _) => Count++;
    }

    private void Configure(StoreOptions options)
    {
        options.ConnectionString = _database.ConnectionString;
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.Projections.Snapshot<Haul>(SnapshotLifecycle.Async);
        options.Projections.Snapshot<Tally>(SnapshotLifecycle.Async);
    }

    private ServiceProvider Build(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configure(services);

        _services = services.BuildServiceProvider();
        return _services;
    }

    private static async Task AppendAsync(IDocumentStore store, int count)
    {
        await using var session = store.LightweightSession();
        for (var i = 0; i < count; i++)
        {
            session.Events.StartStream(Guid.NewGuid(), new Hauled("Trout"));
        }

        await session.SaveChangesAsync(Token);
    }

    private async Task RunTheDaemonAsync(IDocumentStore store)
    {
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        _laggingShard = ShardOf<Haul>(store);
        _runningShard = ShardOf<Tally>(store);

        _daemon = await store.BuildProjectionDaemonAsync();
        await _daemon.StartAllAsync();

        await AppendAsync(store, 1);
        await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
    }

    private static string ShardOf<T>(IDocumentStore store) => store.Options.Projections.All
        .Single(x => x.PublishedTypes().Contains(typeof(T)))
        .ShardNames().Single().Identity;

    /// <summary>
    ///     Appends while <see cref="_laggingShard" /> is stopped, and waits until the high-water mark and
    ///     <see cref="_runningShard" /> have both reached the new events. Only the stopped shard is behind after that.
    /// </summary>
    private async Task AppendPastTheStoppedShardAsync(IDocumentStore store, int events)
    {
        await AppendAsync(store, events);

        var highest = await store.Database.FetchHighestEventSequenceNumber(Token);
        await _daemon!.Tracker.WaitForHighWaterMark(highest, DaemonWait.Timeout);
        await _daemon.Tracker.WaitForShardState(_runningShard, highest, DaemonWait.Timeout);
    }

    private static async Task<HealthReportEntry> ProbeAsync(IServiceProvider services, string name)
    {
        var report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync(Token);
        return report.Entries[name];
    }

    [Fact]
    public async Task healthy_while_every_shard_keeps_up()
    {
        var provider = Build(services =>
        {
            services.AddFisher(Configure);

            #region sample_fisher_async_daemon_health_check

            services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck(maxEventLag: 500);

            #endregion
        });

        var store = provider.GetRequiredService<IDocumentStore>();
        await RunTheDaemonAsync(store);

        await AppendAsync(store, 10);
        await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);

        var entry = await ProbeAsync(provider, DefaultName);
        entry.Status.ShouldBe(HealthStatus.Healthy);
        entry.Tags.ShouldContain("AsyncDaemon");
    }

    [Fact]
    public async Task unhealthy_when_a_shard_falls_behind_by_the_threshold()
    {
        var provider = Build(services =>
        {
            services.AddFisher(Configure);
            services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck(maxEventLag: MaxEventLag);
        });

        var store = provider.GetRequiredService<IDocumentStore>();
        await RunTheDaemonAsync(store);
        await _daemon!.StopAgentAsync(_laggingShard);

        // One event short of the threshold is still healthy
        await AppendPastTheStoppedShardAsync(store, MaxEventLag - 1);
        (await ProbeAsync(provider, DefaultName)).Status.ShouldBe(HealthStatus.Healthy);

        // At the threshold it is not, and only the stopped shard is named
        await AppendPastTheStoppedShardAsync(store, 1);
        var entry = await ProbeAsync(provider, DefaultName);
        entry.Status.ShouldBe(HealthStatus.Unhealthy);
        entry.Description.ShouldBe(
            $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind for projection(s): {_laggingShard}");

        // Restarted, the shard catches up and the check is healthy again
        await _daemon.StartAgentAsync(_laggingShard, Token);
        await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
        (await ProbeAsync(provider, DefaultName)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task with_a_lag_time_unhealthy_only_once_the_shard_has_sat_still_that_long()
    {
        var clock = new SettableClock(DateTimeOffset.UtcNow);

        var provider = Build(services =>
        {
            // The check's clock. Registered first, so the check's TryAdd leaves it in place.
            services.AddSingleton<TimeProvider>(clock);
            services.AddFisher(Configure);

            #region sample_fisher_async_daemon_health_check_with_same_lag_time

            services.AddHealthChecks()
                .AddFisherAsyncDaemonHealthCheck(maxEventLag: 5, maxSameLagTime: TimeSpan.FromSeconds(30));

            #endregion
        });

        var store = provider.GetRequiredService<IDocumentStore>();
        await RunTheDaemonAsync(store);
        await _daemon!.StopAgentAsync(_laggingShard);
        await AppendPastTheStoppedShardAsync(store, MaxEventLag * 2);

        // Lagging, but the first check to see it lagging only starts the clock
        (await ProbeAsync(provider, DefaultName)).Status.ShouldBe(HealthStatus.Healthy);

        // Probed more often than the lag time, it is still counted from that first check
        clock.Advance(TimeSpan.FromSeconds(20));
        (await ProbeAsync(provider, DefaultName)).Status.ShouldBe(HealthStatus.Healthy);

        clock.Advance(TimeSpan.FromSeconds(10));
        var entry = await ProbeAsync(provider, DefaultName);
        entry.Status.ShouldBe(HealthStatus.Unhealthy);
        entry.Description.ShouldBe(
            $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind with same sequence for more than 00:00:30 for projection(s): {_laggingShard}");
    }

    [Fact]
    public async Task a_store_from_AddFisherStore_gets_its_own_check()
    {
        var provider = Build(services =>
        {
            services.AddFisherStore<ILagStore>(Configure);

            #region sample_fisher_async_daemon_health_check_for_a_separate_store

            // Registered as "AsyncDaemonHealthCheck:ILagStore"
            services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck<ILagStore>(maxEventLag: 5);

            #endregion
        });

        var store = provider.GetRequiredService<ILagStore>();
        await RunTheDaemonAsync(store);
        await _daemon!.StopAgentAsync(_laggingShard);
        await AppendPastTheStoppedShardAsync(store, MaxEventLag);

        var entry = await ProbeAsync(provider, AsyncDaemonHealthCheckExtensions.AsyncDaemonHealthCheckNameFor<ILagStore>());
        entry.Exception.ShouldBeNull();
        entry.Status.ShouldBe(HealthStatus.Unhealthy);
        entry.Description.ShouldNotBeNull().ShouldEndWith(_laggingShard);
        entry.Tags.ShouldContain(nameof(ILagStore));
    }

    /// <summary>
    ///     Database per tenant: one file per tenant, each with its own Solo daemon and its own mark. The check reads
    ///     every file, so a shard lagging in the second tenant's file is found.
    /// </summary>
    [Fact]
    public async Task every_tenant_database_is_checked()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fisher-lag-tenants-" + Guid.NewGuid().ToString("N"));

        try
        {
            var provider = Build(services =>
            {
                services.AddFisher(options =>
                {
                    options.AutoCreateSchemaObjects = AutoCreate.All;
                    options.MultiTenantedDatabases(x => x.InDirectory(directory).AddTenants("one", "two"));
                    options.Projections.Snapshot<Haul>(SnapshotLifecycle.Async);
                    options.Projections.Snapshot<Tally>(SnapshotLifecycle.Async);
                });

                services.AddHealthChecks().AddFisherAsyncDaemonHealthCheck(maxEventLag: MaxEventLag);
            });

            var store = provider.GetRequiredService<IDocumentStore>();
            await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
            _laggingShard = ShardOf<Haul>(store);
            _runningShard = ShardOf<Tally>(store);

            async Task<long> appendAsync(string tenant, int count)
            {
                await using var session = store.LightweightSession(tenant);
                for (var i = 0; i < count; i++)
                {
                    session.Events.StartStream(Guid.NewGuid(), new Hauled("Pike"));
                }

                await session.SaveChangesAsync(Token);
                return await store.Tenancy.DatabaseFor(tenant).FetchHighestEventSequenceNumber(Token);
            }

            // Tenant one's file is caught up; tenant two's has the stopped shard
            _daemon = await store.BuildProjectionDaemonAsync("two");
            await _daemon.StartAllAsync();

            await appendAsync("one", 3);
            var highest = await appendAsync("two", 1);
            await _daemon.Tracker.WaitForShardState(_laggingShard, highest, DaemonWait.Timeout);

            await _daemon.StopAgentAsync(_laggingShard);
            highest = await appendAsync("two", MaxEventLag);
            await _daemon.Tracker.WaitForHighWaterMark(highest, DaemonWait.Timeout);
            await _daemon.Tracker.WaitForShardState(_runningShard, highest, DaemonWait.Timeout);

            var entry = await ProbeAsync(provider, DefaultName);
            entry.Status.ShouldBe(HealthStatus.Unhealthy);
            entry.Description.ShouldBe(
                $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind for projection(s): {_laggingShard}");
        }
        finally
        {
            if (_daemon is not null)
            {
                await _daemon.StopAllAsync();
                _daemon.Dispose();
                _daemon = null;
            }

            if (_services is not null)
            {
                await _services.DisposeAsync();
                _services = null;
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
