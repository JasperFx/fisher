using System.Collections;
using System.Collections.Concurrent;
using Fisher.Storage;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fisher.AspNetCore.Daemon;

/// <summary>
///     The projection-lag health check (fisher#728), Fisher's parity with Marten's
///     <c>AddMartenAsyncDaemonHealthCheck</c>. It reports <see cref="HealthCheckResult.Unhealthy" /> when a shard of
///     an async projection is <c>maxEventLag</c> events or more behind the high-water mark, and with
///     <c>maxSameLagTime</c>, only once it has sat at the same sequence for that long. Since fisher#736 it is JasperFx's
///     shared <see cref="ProjectionLagHealthCheck" /> (jasperfx#1359).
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

        // fisher#736: the check itself is JasperFx's shared ProjectionLagHealthCheck. These three registrations are
        // kept so that code resolving them keeps working. The registration carries its own settings and tracker, so a
        // ProjectionStateTracker resolved from the container is not the one the check times its shards with.
        var settings = new AsyncDaemonHealthCheckSettings(maxEventLag, maxSameLagTime);
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ProjectionStateTracker>();

        return builder.Add(CreateRegistration<IDocumentStore>(nameof(AsyncDaemonHealthCheck), settings, Tags));
    }

    /// <summary>
    ///     Register the projection-lag health check for a store registered with <c>AddFisherStore&lt;T&gt;()</c>.
    /// </summary>
    /// <remarks>
    ///     A second store is usually a second file with a daemon of its own. The settings and the lag tracking belong
    ///     to this registration, and it is named <c>AsyncDaemonHealthCheck:&lt;store type&gt;</c>, so it can sit
    ///     beside the primary store's check. The tracking has to be its own: a single-file store's database is
    ///     identified as <c>"Fisher"</c> whichever store it belongs to, so two stores sharing one would read each
    ///     other's lagging shards as their own. <see cref="ProjectionLagHealthCheck.CreateRegistration{TStore}" />
    ///     keeps one per registration.
    /// </remarks>
    /// <inheritdoc cref="AddFisherAsyncDaemonHealthCheck(IHealthChecksBuilder, int, TimeSpan?)" />
    public static IHealthChecksBuilder AddFisherAsyncDaemonHealthCheck<T>(this IHealthChecksBuilder builder,
        int maxEventLag = 100, TimeSpan? maxSameLagTime = null) where T : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.TryAddSingleton(TimeProvider.System);

        return builder.Add(CreateRegistration<T>(AsyncDaemonHealthCheckNameFor<T>(),
            new AsyncDaemonHealthCheckSettings(maxEventLag, maxSameLagTime), [..Tags, typeof(T).Name]));
    }

    /// <summary>
    ///     The name a store's projection-lag check is registered under by
    ///     <see cref="AddFisherAsyncDaemonHealthCheck{T}" />, so a caller filtering health check results can find it.
    /// </summary>
    public static string AsyncDaemonHealthCheckNameFor<T>() where T : class, IDocumentStore =>
        ProjectionLagHealthCheck.NameFor(typeof(T));

    // fisher#736: both overloads register JasperFx's shared check, with one tracker per registration
    private static HealthCheckRegistration CreateRegistration<T>(string name, AsyncDaemonHealthCheckSettings settings,
        IEnumerable<string> tags) where T : class, IDocumentStore
    {
        return ProjectionLagHealthCheck.CreateRegistration<T>(name, settings, AsyncDaemonHealthCheck.ProjectionsOf,
            AsyncDaemonHealthCheck.EventDatabasesOf, tags);
    }

    /// <summary>
    ///     The settings of <see cref="AsyncDaemonHealthCheck" />. Fisher's name for JasperFx's
    ///     <see cref="ProjectionLagHealthCheckSettings" />.
    /// </summary>
    /// <param name="MaxEventLag">How far behind the high-water mark a shard may be before it counts as lagging.</param>
    /// <param name="MaxSameLagTime">How long a lagging shard may sit at one sequence before it is unhealthy.</param>
    public sealed record AsyncDaemonHealthCheckSettings(int MaxEventLag, TimeSpan? MaxSameLagTime = null)
        : ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime);

    /// <summary>
    ///     What the check remembers between polls, for <c>maxSameLagTime</c>. Fisher's name for JasperFx's
    ///     <see cref="ProjectionLagTracker" />.
    /// </summary>
    public sealed class ProjectionStateTracker : ProjectionLagTracker
    {
        /// <summary>
        ///     Every shard found lagging on the last check, keyed by database identifier and shard identity, with when
        ///     it was first seen lagging at its current sequence and that sequence. The same dictionary as
        ///     <see cref="ProjectionLagTracker.LaggingShards" />.
        /// </summary>
        public ConcurrentDictionary<string, (DateTime CheckedAt, long Sequence)> LastProjectionsChecks => LaggingShards;
    }

    /// <summary>
    ///     Unhealthy while a shard of an async projection lags the high-water mark by <c>maxEventLag</c> events or more,
    ///     in any of the store's databases: JasperFx's shared <see cref="ProjectionLagHealthCheck" /> over one store.
    /// </summary>
    public sealed class AsyncDaemonHealthCheck : ProjectionLagHealthCheck
    {
        /// <summary>Construct the check from the registered store and its settings.</summary>
        public AsyncDaemonHealthCheck(IDocumentStore store, AsyncDaemonHealthCheckSettings settings,
            TimeProvider timeProvider, ProjectionStateTracker stateTracker)
            : base(ProjectionsOf(store), token => EventDatabasesOf(store, token), settings, timeProvider,
                stateTracker)
        {
        }

        // Every shard of every async projection, at its registered version, read on every probe. Subscriptions are
        // not checked, as in Marten: Projections.All holds none.
        internal static IEnumerable<ISubscriptionSource> ProjectionsOf(IDocumentStore store)
        {
            ArgumentNullException.ThrowIfNull(store);
            return new StoreProjections(store);
        }

        // Through the tenancy rather than IEventStore, which is implemented explicitly and so is not on the proxy an
        // ancillary store arrives as. A dynamic tenancy is refreshed first, so a tenant file added by another process
        // is checked too.
        internal static async ValueTask<IReadOnlyList<IEventDatabase>> EventDatabasesOf(IDocumentStore store,
            CancellationToken cancellationToken)
        {
            if (store.Tenancy is DynamicTenancy tenancy)
            {
                await tenancy.RefreshAsync(cancellationToken).ConfigureAwait(false);
            }

            return store.Tenancy.AllDatabases();
        }

        private sealed class StoreProjections(IDocumentStore store) : IEnumerable<ISubscriptionSource>
        {
            public IEnumerator<ISubscriptionSource> GetEnumerator() =>
                ((IEnumerable<ISubscriptionSource>)store.Options.Projections.All).GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
