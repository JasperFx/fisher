using JasperFx.Events;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fisher.AspNetCore.Daemon;

/// <summary>
///     An ASP.NET Core health check that reports <see cref="HealthStatus.Degraded" /> while any async projection
///     identity is parked (fisher#652, marten#6003), and <see cref="HealthStatus.Unhealthy" /> while a shard is paused
///     at the parking cap (<see cref="ShardFailureCategory.ParkedLimitReached" />, fisher#661, marten#6122).
/// </summary>
/// <remarks>
///     A parked identity's document is stuck at its last good state until someone replays or discards it, but the
///     rest of the projection keeps going, so that is Degraded. A shard that hit the cap has stopped altogether, so
///     that is Unhealthy. The cap is read from the extended progression columns
///     (<c>Events.EnableExtendedProgressionTracking</c>), so it works from any process, whichever one runs the shard.
///     Without extended tracking the check can only see what is parked.
///     While Degraded, the description lists the parked identities, at most ten per projection, with the stream's
///     natural key beside its id when the aggregate has one (fisher#667), and the result's <c>Data</c> carries the
///     listed identities by projection name.
/// </remarks>
public static class ParkedIdentitiesHealthCheckExtensions
{
    private static readonly string[] Tags = ["Fisher", "AsyncDaemon", "Parked"];

    /// <summary>Register the parked identities health check for the store <c>AddFisher</c> registered.</summary>
    /// <remarks>
    ///     Since JasperFx 3.39 the check is JasperFx's shared <see cref="ParkedIdentityHealthCheck" /> (jasperfx#1532), read
    ///     over every database of the store. Fisher writes the shard failure columns, so the progression alone finds a
    ///     shard paused at the cap, and no running daemon is consulted.
    /// </remarks>
    public static IHealthChecksBuilder AddFisherParkedIdentitiesHealthCheck(this IHealthChecksBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Add(ParkedIdentityHealthCheck.CreateRegistration<IDocumentStore>(
            ParkedIdentityHealthCheck.DefaultName, DatabasesOf, runningDaemons: null, Tags));
    }

    /// <summary>Register the parked identities health check for a store registered with <c>AddFisherStore&lt;T&gt;()</c>.</summary>
    /// <inheritdoc cref="AddFisherParkedIdentitiesHealthCheck(IHealthChecksBuilder)" path="/remarks" />
    public static IHealthChecksBuilder AddFisherParkedIdentitiesHealthCheck<T>(this IHealthChecksBuilder builder)
        where T : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Add(ParkedIdentityHealthCheck.CreateRegistration<T>(
            ParkedIdentityHealthCheck.NameFor(typeof(T)), (store, token) => DatabasesOf(store, token),
            runningDaemons: null, Tags));
    }

    internal static ValueTask<IReadOnlyList<IEventDatabase>> DatabasesOf(IDocumentStore store, CancellationToken _)
        => new(store.Tenancy.AllDatabases().Cast<IEventDatabase>().ToList());

    /// <summary>
    ///     Degraded while any identity is parked, Unhealthy while any shard is paused at the parking cap, in any of the
    ///     store's databases.
    /// </summary>
    /// <remarks>
    ///     Kept for applications that build the check themselves. It forwards to JasperFx's shared
    ///     <see cref="ParkedIdentityHealthCheck" /> (jasperfx#1532), which the registration methods above add directly.
    /// </remarks>
    public sealed class ParkedIdentitiesHealthCheck : IHealthCheck
    {
        private readonly ParkedIdentityHealthCheck _inner;

        /// <summary>Construct the check over a store.</summary>
        public ParkedIdentitiesHealthCheck(IDocumentStore store)
        {
            ArgumentNullException.ThrowIfNull(store);
            _inner = new ParkedIdentityHealthCheck(token => DatabasesOf(store, token));
        }

        /// <inheritdoc />
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default)
            => _inner.CheckHealthAsync(context, cancellationToken);

        /// <summary>The most parked identities the check's description lists for one projection.</summary>
        public const int MaxIdentitiesPerProjection = ParkedIdentityHealthCheck.IdentitiesListedPerProjection;
    }
}
