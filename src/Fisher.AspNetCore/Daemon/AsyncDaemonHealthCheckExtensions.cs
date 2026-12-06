using System.Collections.Concurrent;
using Fisher.Storage;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fisher.AspNetCore.Daemon;

/// <summary>
///     The projection-lag health check (fisher#728), Fisher's parity with Marten's
///     <c>AddMartenAsyncDaemonHealthCheck</c>. It reports <see cref="HealthCheckResult.Unhealthy" /> when a shard of
///     an async projection is <c>maxEventLag</c> events or more behind the high-water mark, and with
///     <c>maxSameLagTime</c>, only once it has sat at the same sequence for that long.
/// </summary>
/// <remarks>
///     <para>
///         It measures each shard <em>against</em> the high-water mark, so it cannot see a stopped high-water agent:
///         the mark freezes, the shards catch up to it, and this check goes Healthy. That is what
///         <see cref="HighWaterHealthCheckExtensions.AddFisherHighWaterHealthCheck(IHealthChecksBuilder, TimeSpan?, long)" />
///         is for, and the two are meant to run side by side.
///     </para>
///     <para>
///         <b>On Fisher a lagging shard is usually a slow one, not a dead one.</b> One writer per file means the Solo
///         daemon competes with the application's own writes, and a store whose journal mode is not WAL serialises
///         the two outright. The daemon warns about that at startup; this check is how an operator finds out the
///         warning mattered.
///     </para>
///     <para>
///         It reads <c>fi_event_progression</c> in every database file of the store, through the tenancy, so a
///         database-per-tenant store is checked file by file, and a store that runs its daemon in another process can
///         still be checked from this one.
///     </para>
/// </remarks>
public static class AsyncDaemonHealthCheckExtensions
{
    private static readonly string[] Tags = ["Fisher", "AsyncDaemon"];

    /// <summary>
    ///     Register the projection-lag health check for the store <c>AddFisher</c> registered. It reports
    ///     <see cref="HealthCheckResult.Unhealthy" /> when any shard of an async projection is
    ///     <paramref name="maxEventLag" /> events or more behind the high-water mark, or when the check itself throws.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="maxEventLag">
    ///     How far behind the high-water mark a shard may be before it counts as lagging. A shard lags when its
    ///     sequence is at or below <c>HighWaterMark - maxEventLag</c>. 100 by default.
    /// </param>
    /// <param name="maxSameLagTime">
    ///     When set, a lagging shard is only unhealthy once it has sat at the same sequence for this long, counted from
    ///     the first check that found it lagging there. Null by default, so any lagging shard is unhealthy.
    /// </param>
    public static IHealthChecksBuilder AddFisherAsyncDaemonHealthCheck(this IHealthChecksBuilder builder,
        int maxEventLag = 100, TimeSpan? maxSameLagTime = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddSingleton(new AsyncDaemonHealthCheckSettings(maxEventLag, maxSameLagTime));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ProjectionStateTracker>();

        return builder.AddCheck<AsyncDaemonHealthCheck>(nameof(AsyncDaemonHealthCheck), tags: Tags);
    }

    /// <summary>
    ///     Register the projection-lag health check for a store registered with <c>AddFisherStore&lt;T&gt;()</c>.
    /// </summary>
    /// <remarks>
    ///     A second store is usually a second file with a daemon of its own. The settings and the lag tracking belong
    ///     to this registration, and it is named <c>AsyncDaemonHealthCheck:&lt;store type&gt;</c>, so it can sit
    ///     beside the primary store's check. The tracking has to be its own: a single-file store's database is
    ///     identified as <c>"Fisher"</c> whichever store it belongs to, so two stores sharing one would read each
    ///     other's lagging shards as their own.
    /// </remarks>
    /// <inheritdoc cref="AddFisherAsyncDaemonHealthCheck(IHealthChecksBuilder, int, TimeSpan?)" />
    public static IHealthChecksBuilder AddFisherAsyncDaemonHealthCheck<T>(this IHealthChecksBuilder builder,
        int maxEventLag = 100, TimeSpan? maxSameLagTime = null) where T : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(builder);

        var settings = new AsyncDaemonHealthCheckSettings(maxEventLag, maxSameLagTime);
        var tracker = new ProjectionStateTracker();

        builder.Services.TryAddSingleton(TimeProvider.System);

        return builder.Add(new HealthCheckRegistration(
            AsyncDaemonHealthCheckNameFor<T>(),
            services => new AsyncDaemonHealthCheck(services.GetRequiredService<T>(), settings,
                services.GetRequiredService<TimeProvider>(), tracker),
            failureStatus: null,
            tags: [..Tags, typeof(T).Name]));
    }

    /// <summary>
    ///     The name a store's projection-lag check is registered under by
    ///     <see cref="AddFisherAsyncDaemonHealthCheck{T}" />, so a caller filtering health check results can find it.
    /// </summary>
    public static string AsyncDaemonHealthCheckNameFor<T>() where T : class, IDocumentStore =>
        $"{nameof(AsyncDaemonHealthCheck)}:{typeof(T).Name}";

    /// <summary>The settings of <see cref="AsyncDaemonHealthCheck" />.</summary>
    /// <param name="MaxEventLag">How far behind the high-water mark a shard may be before it counts as lagging.</param>
    /// <param name="MaxSameLagTime">How long a lagging shard may sit at one sequence before it is unhealthy.</param>
    public sealed record AsyncDaemonHealthCheckSettings(int MaxEventLag, TimeSpan? MaxSameLagTime = null);

    /// <summary>
    ///     What the check remembers between polls, for <c>maxSameLagTime</c>.
    /// </summary>
    public sealed class ProjectionStateTracker
    {
        /// <summary>
        ///     Every shard found lagging on the last check, keyed by database identifier and shard identity, with when
        ///     it was first seen lagging at its current sequence and that sequence.
        /// </summary>
        public ConcurrentDictionary<string, (DateTime CheckedAt, long Sequence)> LastProjectionsChecks { get; } = new();
    }

    /// <summary>
    ///     Unhealthy while a shard of an async projection lags the high-water mark by <c>maxEventLag</c> events or more,
    ///     in any of the store's databases.
    /// </summary>
    public sealed class AsyncDaemonHealthCheck : IHealthCheck
    {
        private readonly IDocumentStore _store;
        private readonly int _maxEventLag;
        private readonly TimeSpan? _maxSameLagTime;
        private readonly TimeProvider _timeProvider;
        private readonly ProjectionStateTracker _stateTracker;

        /// <summary>Construct the check from the registered store and its settings.</summary>
        public AsyncDaemonHealthCheck(IDocumentStore store, AsyncDaemonHealthCheckSettings settings,
            TimeProvider timeProvider, ProjectionStateTracker stateTracker)
        {
            _store = store;
            _maxEventLag = settings.MaxEventLag;
            _maxSameLagTime = settings.MaxSameLagTime;
            _timeProvider = timeProvider;
            _stateTracker = stateTracker;
        }

        /// <inheritdoc />
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // Every shard of every async projection, at its registered version. Subscriptions are not checked,
                // as in Marten.
                var projectionsToCheck = _store.Options.Projections.All
                    .Where(x => x.Lifecycle == ProjectionLifecycle.Async)
                    .SelectMany(x => x.ShardNames())
                    .Select(x => ShardName.Compose(x.Name, x.ShardKey, version: x.Version).Identity)
                    .ToHashSet();

                // Through the tenancy rather than IEventStore, which is implemented explicitly and so is not on the
                // proxy an ancillary store arrives as. A dynamic tenancy is refreshed first, so a tenant file added
                // by another process is checked too.
                if (_store.Tenancy is DynamicTenancy tenancy)
                {
                    await tenancy.RefreshAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (var database in _store.Tenancy.AllDatabases())
                {
                    var result = await CheckProjectionHealthAsync(database, projectionsToCheck, cancellationToken)
                        .ConfigureAwait(false);

                    if (result.Status != HealthStatus.Healthy)
                    {
                        return result;
                    }
                }

                return HealthCheckResult.Healthy("Healthy");
            }
            catch (Exception e)
            {
                return HealthCheckResult.Unhealthy($"Unhealthy: {e.Message}", e);
            }
        }

        /// <summary>Check one database's shards against its high-water mark.</summary>
        public async Task<HealthCheckResult> CheckProjectionHealthAsync(IEventDatabase database,
            HashSet<string> projectionsToCheck, CancellationToken cancellationToken)
        {
            var allProgress = await database.AllProjectionProgress(cancellationToken).ConfigureAwait(false);

            // Fisher keeps one mark per file. The per-tenant HighWaterMark:{tenant} rows Marten and Polecat keep
            // under per-tenant partitioned events are read the same way, so the logic stays the shared one.
            var highWaterMarks = new Dictionary<string, long>();
            foreach (var progress in allProgress)
            {
                if (ShardName.TryParse(progress.ShardName, out var name) && name!.IsHighWaterMark)
                {
                    highWaterMarks[name.TenantId ?? string.Empty] = progress.Sequence;
                }
            }

            if (highWaterMarks.Count == 0)
            {
                // The daemon has never run against this file
                return HealthCheckResult.Healthy("Healthy");
            }

            var projectionsSequences = allProgress.Where(x => isChecked(x.ShardName, projectionsToCheck))
                .Select(x => new
                {
                    x.ShardName, x.Sequence, HighWaterMark = highWaterMarkFor(x.ShardName, highWaterMarks)
                })
                .Where(x => x.HighWaterMark.HasValue)
                .ToArray();

            var laggingProjections = projectionsSequences
                .Where(x => x.Sequence <= x.HighWaterMark!.Value - _maxEventLag)
                .ToArray();

            if (_maxSameLagTime is null)
            {
                return laggingProjections.Length != 0
                    ? HealthCheckResult.Unhealthy(
                        $"Unhealthy: Async projection sequence is more than {_maxEventLag} events behind for projection(s): {string.Join(", ", laggingProjections.Select(x => x.ShardName))}")
                    : HealthCheckResult.Healthy("Healthy");
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var keyPrefix = $"{database.Identifier}:";

            // The timestamp is when the shard was first seen lagging at its current sequence. It is kept while the
            // sequence stays put and reset only when the shard moves, so the check fires once the shard has sat still
            // for maxSameLagTime however often it is probed (marten#6189).
            var stuck = new List<string>();
            foreach (var lagging in laggingProjections)
            {
                var (laggingSince, _) = _stateTracker.LastProjectionsChecks.AddOrUpdate(
                    keyPrefix + lagging.ShardName,
                    _ => (now, lagging.Sequence),
                    (_, existing) => existing.Sequence == lagging.Sequence ? existing : (now, lagging.Sequence));

                if (now.Subtract(laggingSince) >= _maxSameLagTime)
                {
                    stuck.Add(lagging.ShardName);
                }
            }

            // A shard that caught up starts its clock again the next time it lags
            var stillLagging = laggingProjections.Select(x => keyPrefix + x.ShardName).ToHashSet();
            foreach (var key in _stateTracker.LastProjectionsChecks.Keys)
            {
                if (key.StartsWith(keyPrefix, StringComparison.Ordinal) && !stillLagging.Contains(key))
                {
                    _stateTracker.LastProjectionsChecks.TryRemove(key, out _);
                }
            }

            return stuck.Count != 0
                ? HealthCheckResult.Unhealthy(
                    $"Unhealthy: Async projection sequence is more than {_maxEventLag} events behind with same sequence for more than {_maxSameLagTime} for projection(s): {string.Join(", ", stuck)}")
                : HealthCheckResult.Healthy("Healthy");
        }

        private static long? highWaterMarkFor(string progressionName, Dictionary<string, long> highWaterMarks)
        {
            // A per-tenant shard measures against its own tenant's mark when the store keeps one
            if (ShardName.TryParse(progressionName, out var shardName) && shardName!.TenantId != null &&
                highWaterMarks.TryGetValue(shardName.TenantId, out var tenantMark))
            {
                return tenantMark;
            }

            return highWaterMarks.TryGetValue(string.Empty, out var globalMark) ? globalMark : null;
        }

        private static bool isChecked(string progressionName, HashSet<string> projectionsToCheck)
        {
            if (projectionsToCheck.Contains(progressionName)) return true;

            // A per-tenant shard carries its tenant as a trailing segment
            return ShardName.TryParse(progressionName, out var shardName) &&
                   shardName is { IsHighWaterMark: false, TenantId: not null } &&
                   projectionsToCheck.Contains(ShardName
                       .Compose(shardName.Name, shardName.ShardKey, version: shardName.Version).Identity);
        }
    }
}
