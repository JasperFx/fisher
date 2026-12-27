using System.Collections.Concurrent;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Fisher.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fisher.AspNetCore.Daemon;

/// <summary>
///     An ASP.NET Core health check reporting whether the async daemon's high-water mark is keeping
///     up (fisher#49).
/// </summary>
/// <remarks>
///     <para>
///         <b>This has an argument of its own on Fisher, separate from the streaming results'.</b>
///         Fisher's daemon <em>warns</em> rather than refuses when the journal mode is not WAL,
///         because a non-WAL store projects correctly but serialises against every writer — the
///         misconfiguration presents as a slow projection rather than as an error. A health check
///         reporting the daemon falling behind is how an operator finds out that warning mattered.
///     </para>
///     <para>
///         Two staleness signals, because they fail differently:
///     </para>
///     <list type="number">
///         <item>
///             <description>
///                 <b>Poll-cycle age (primary).</b> The high-water agent re-stamps <c>last_updated</c>
///                 on its progression row on an idle cycle as well as on an advance — see
///                 <see cref="EventStoreOptions.HighWaterLivenessInterval" />. Its age therefore says
///                 the loop is <em>cycling</em>, whether or not the mark <em>advances</em>, so a quiet
///                 store never trips it.
///             </description>
///         </item>
///         <item>
///             <description>
///                 <b>Sequence gap (secondary).</b> The mark sitting unchanged while later events pile
///                 up past it. The only signal available when the liveness touch is turned off, and it
///                 cannot tell a stopped daemon from an idle one.
///             </description>
///         </item>
///     </list>
///     <para>
///         <b>The extended-progression <c>heartbeat</c> column is deliberately not consulted</b>
///         (fisher#60, sibling of marten#5181). It is never written for a high-water row —
///         JasperFx's <c>ExtendedProgressionWriter.OnNext</c> returns early for
///         <c>ShardState.HighWaterMark</c> — so reading it made this check look like it had a signal it
///         did not have, and every real deployment silently fell through to the gap heuristic. Marten's
///         own tests passed only because they seeded the column with raw SQL, which is why the test
///         behind this one drives a running daemon instead.
///     </para>
/// </remarks>
public static class HighWaterHealthCheckExtensions
{
    private static readonly string[] Tags = ["Fisher", "AsyncDaemon", "HighWater"];

    /// <summary>
    ///     Appended to a stuck-mark description: on SQLite the usual cause is the journal mode.
    /// </summary>
    internal const string WalHint =
        " On SQLite the usual cause is a non-WAL journal mode, which serialises the daemon against every writer; the "
        + "store logs a warning for it at startup.";

    /// <summary>
    ///     Register the high-water health check.
    /// </summary>
    /// <remarks>
    ///     Since JasperFx 3.39 the check is JasperFx's shared <see cref="HighWaterMarkHealthCheck" /> (jasperfx#1532). It
    ///     judges a store in <see cref="DaemonMode.Solo" /> or <see cref="DaemonMode.HotCold" />, by the poll-cycle age
    ///     while <see cref="EventStoreOptions.HighWaterLivenessInterval" /> is above zero and by the sequence gap
    ///     otherwise. Fisher has no auto-restart.
    /// </remarks>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="staleThreshold">
    ///     How long the agent may go without completing a poll cycle — or, on the gap path, how long
    ///     the mark may sit unchanged while behind — before the check is unhealthy. 30 seconds by
    ///     default. Keep it comfortably above
    ///     <see cref="EventStoreOptions.HighWaterLivenessInterval" /> (five seconds by default), or a
    ///     healthy agent reports unhealthy between two of its own touches.
    /// </param>
    /// <param name="minimumGap">
    ///     How far behind the mark may sit before it counts as behind at all. One, by default:
    ///     the daemon is always at least one event behind a writer that has just committed.
    /// </param>
    public static IHealthChecksBuilder AddFisherHighWaterHealthCheck(this IHealthChecksBuilder builder,
        TimeSpan? staleThreshold = null, long minimumGap = 1)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var settings = new HighWaterHealthCheckSettings(staleThreshold ?? TimeSpan.FromSeconds(30), minimumGap);

        // Still registered, for anything that resolves them
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<HighWaterStateTracker>();

        return builder.Add(CreateRegistration<IDocumentStore>(HighWaterMarkHealthCheck.DefaultName, settings));
    }

    /// <summary>
    ///     Register the high-water health check for a store registered with
    ///     <c>AddFisherStore&lt;T&gt;()</c> (fisher#492, marten#5705).
    /// </summary>
    /// <remarks>
    ///     A second store is usually a second file with a daemon of its own, so its mark is a separate
    ///     thing to watch. The settings and the readings belong to this registration, and its name carries
    ///     the store's, so it can sit beside the primary store's check.
    /// </remarks>
    /// <inheritdoc cref="AddFisherHighWaterHealthCheck(IHealthChecksBuilder, TimeSpan?, long)" />
    public static IHealthChecksBuilder AddFisherHighWaterHealthCheck<T>(this IHealthChecksBuilder builder,
        TimeSpan? staleThreshold = null, long minimumGap = 1) where T : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(builder);

        var settings = new HighWaterHealthCheckSettings(staleThreshold ?? TimeSpan.FromSeconds(30), minimumGap);

        builder.Services.TryAddSingleton(TimeProvider.System);

        return builder.Add(CreateRegistration<T>(HighWaterMarkHealthCheck.NameFor(typeof(T)), settings));
    }

    /// <summary>
    ///     The registration both methods above add: the shared check (jasperfx#1532) over Fisher's scope, databases and
    ///     progression reading, as <see cref="HighWaterMarkHealthCheck.CreateRegistration{TStore}" /> builds it, but
    ///     constructing Fisher's subclass so a stuck mark's description carries the WAL hint. One tracker per
    ///     registration, so two stores never share readings.
    /// </summary>
    /// <param name="name">The check's name.</param>
    /// <param name="settings">How the check decides a mark is stale.</param>
    /// <param name="judgeByPollCycle">
    ///     Null to judge by the poll cycle exactly when the store's <see cref="EventStoreOptions.HighWaterLivenessInterval" />
    ///     is above zero; false to judge by the sequence gap regardless, as the shared compliance facts do.
    /// </param>
    /// <param name="judgeAsMode">
    ///     Null to scope by the store's own <c>DaemonSettings.AsyncMode</c>; otherwise the mode to scope by, for a store
    ///     whose daemon is built by hand rather than hosted, as the shared compliance facts' is.
    /// </param>
    internal static HealthCheckRegistration CreateRegistration<TStore>(string name,
        HighWaterHealthCheckSettings settings, bool? judgeByPollCycle = null, DaemonMode? judgeAsMode = null)
        where TStore : class, IDocumentStore
    {
        var shared = settings.ToShared();
        var tracker = new HighWaterMarkTracker();

        return new HealthCheckRegistration(name,
            services => new FisherHighWaterMarkHealthCheck(services.GetRequiredService<TStore>(), shared,
                services.GetService<TimeProvider>(), tracker, judgeByPollCycle, judgeAsMode),
            failureStatus: null,
            tags: Tags);
    }

    internal static HighWaterMarkScope ScopeFor(IDocumentStore store, DaemonMode? judgeAsMode = null)
        => HighWaterMarkHealth.ScopeFor(store.Options.Projections.HasAnyAsyncProjections(),
            judgeAsMode ?? store.Options.DaemonSettings.AsyncMode, includeExternallyManaged: false);

    internal static async ValueTask<IReadOnlyList<IEventDatabase>> DatabasesOfAsync(IDocumentStore store,
        CancellationToken token)
    {
        // Through the tenancy rather than IEventStore, which is implemented explicitly and so is
        // not on the proxy an ancillary store arrives as.
        if (store.Tenancy is DynamicTenancy tenancy)
        {
            await tenancy.RefreshAsync(token).ConfigureAwait(false);
        }

        return store.Tenancy.AllDatabases().Cast<IEventDatabase>().ToList();
    }

    /// <summary>
    ///     Read straight from the progression row rather than through <c>AllProjectionProgress</c>: <c>ShardState</c>
    ///     has no field for <c>last_updated</c>, the only signal a liveness check can use. The agent re-stamps it on an
    ///     idle poll cycle as well as on an advance, so with the liveness touch on it is judged as a poll cycle, and
    ///     with it off by the sequence gap. A database Fisher did not create is not one this check knows how to read.
    /// </summary>
    internal static async Task<IReadOnlyList<HighWaterMarkObservation>> ObserveAsync(IDocumentStore store,
        IEventDatabase database, bool? judgeByPollCycle, CancellationToken token)
    {
        var highWater = database is FisherDatabase fisher
            ? await fisher.FetchHighWaterStatusAsync(token).ConfigureAwait(false)
            : null;

        if (highWater is null)
        {
            // The daemon has never run against this database. Not a fault.
            return [];
        }

        var observation = judgeByPollCycle ?? store.Options.Events.HighWaterLivenessInterval > TimeSpan.Zero
            ? new HighWaterMarkObservation(database.Identifier, ShardState.HighWaterMark, highWater.Sequence,
                HighWaterMarkSignal.PollCycle, highWater.LastUpdated)
            : new HighWaterMarkObservation(database.Identifier, ShardState.HighWaterMark, highWater.Sequence);

        return [observation];
    }

    /// <summary>How the check decides a mark is stale.</summary>
    public sealed record HighWaterHealthCheckSettings(TimeSpan StaleThreshold, long MinimumGap)
    {
        internal HighWaterMarkHealthSettings ToShared() => new(StaleThreshold, MinimumGap);
    }

    /// <summary>
    ///     What the check remembers between polls.
    /// </summary>
    /// <remarks>
    ///     <b>A stuck mark is only detectable across two readings</b> — one reading says the daemon is
    ///     behind, which is normal; two identical readings separated by the threshold say it has
    ///     stopped. Since JasperFx 3.39 the readings are kept by the shared check's
    ///     <see cref="HighWaterMarkTracker" />, one per tracker, and <see cref="Readings" /> stays empty.
    /// </remarks>
    public sealed class HighWaterStateTracker
    {
        /// <summary>Not written since JasperFx 3.39; the shared tracker holds the readings.</summary>
        public ConcurrentDictionary<string, (DateTimeOffset FirstObservedAt, long HighWaterMark)> Readings { get; }
            = new();

        internal HighWaterMarkTracker Shared { get; } = new();
    }

    /// <inheritdoc cref="AddFisherHighWaterHealthCheck" />
    /// <remarks>
    ///     Kept for applications that build the check themselves. It forwards to JasperFx's shared
    ///     <see cref="HighWaterMarkHealthCheck" /> (jasperfx#1532), which the registration methods above add directly.
    /// </remarks>
    public sealed class HighWaterHealthCheck : IHealthCheck
    {
        private readonly IHealthCheck _inner;

        /// <summary>Construct the check from the registered store and its settings.</summary>
        public HighWaterHealthCheck(IDocumentStore store, HighWaterHealthCheckSettings settings,
            TimeProvider timeProvider, HighWaterStateTracker tracker)
        {
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(tracker);

            _inner = new FisherHighWaterMarkHealthCheck(store, settings.ToShared(), timeProvider, tracker.Shared,
                judgeByPollCycle: null, judgeAsMode: null);
        }

        /// <inheritdoc />
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default)
            => _inner.CheckHealthAsync(context, cancellationToken);
    }

    /// <summary>
    ///     The shared check over one Fisher store, re-implementing <see cref="IHealthCheck" /> only to add
    ///     <see cref="WalHint" /> to a stuck mark's description.
    /// </summary>
    private sealed class FisherHighWaterMarkHealthCheck : HighWaterMarkHealthCheck, IHealthCheck
    {
        public FisherHighWaterMarkHealthCheck(IDocumentStore store, HighWaterMarkHealthSettings settings,
            TimeProvider? timeProvider, HighWaterMarkTracker tracker, bool? judgeByPollCycle,
            DaemonMode? judgeAsMode)
            : base(() => ScopeFor(store, judgeAsMode), token => DatabasesOfAsync(store, token),
                (database, token) => ObserveAsync(store, database, judgeByPollCycle, token), settings, timeProvider,
                tracker)
        {
        }

        async Task<HealthCheckResult> IHealthCheck.CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken)
        {
            var result = await CheckHealthAsync(context, cancellationToken).ConfigureAwait(false);
            if (result.Status != HealthStatus.Unhealthy || result.Description is not { } description
                || !description.Contains("has been stuck at", StringComparison.Ordinal))
            {
                return result;
            }

            return new HealthCheckResult(result.Status, description + WalHint, result.Exception, result.Data);
        }
    }
}
