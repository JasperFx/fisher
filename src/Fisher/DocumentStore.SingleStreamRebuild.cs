using System.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Fisher;

/// <summary>
///     <see cref="IEventStore.RebuildSingleStreamAsync(Type, object, string?, CancellationToken)" /> and its
///     projection-name twin (fisher#710, jasperfx#1322): the store-agnostic route to
///     <see cref="AdvancedOperations.RebuildSingleStreamAsync{T}(Guid, string, CancellationToken)" />.
/// </summary>
/// <remarks>
///     <para>
///         <b>Reachability only.</b> Both overloads resolve the document type and check the contract's refusals up
///         front, then close the generic method over the type and call it, so the three paths (through this process's
///         daemon, refused when the shard is live elsewhere, or aggregated and stored here) are exactly the generic
///         method's.
///     </para>
///     <para>
///         <b>Refusals, before anything is read:</b> a document type no registered projection produces, or a name no
///         registered projection has, is an <see cref="ArgumentException" />; a projection that is not a single-stream
///         aggregation is an <see cref="InvalidOperationException" />; an identity that is not the configured stream
///         identity's type is an <see cref="ArgumentOutOfRangeException" />.
///     </para>
/// </remarks>
public partial class DocumentStore
{
    // Every daemon this store built in this process, hosted or by hand (BuildProjectionDaemonAsync), as Marten keeps
    // them (marten#6071). Weak, so a daemon nobody disposed is not kept alive by the store. What lets a single-stream
    // rebuild go through a hand-built daemon rather than finding its shard live and refusing.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Events.Daemon.FisherProjectionDaemon, object>
        _daemons = new();

    internal void TrackDaemon(Events.Daemon.FisherProjectionDaemon daemon) => _daemons.AddOrUpdate(daemon, daemon);

    internal IReadOnlyList<Events.Daemon.FisherProjectionDaemon> DaemonsInThisProcess()
        => _daemons.Select(x => x.Key).ToList();

    bool IEventStore.SupportsSingleStreamRebuild => true;

    /// <summary>jasperfx#1420: <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c> rebuilds one tag value's document.</summary>
    bool IEventStore.SupportsSingleTagRebuild => true;

    /// <summary>
    ///     jasperfx#1420: <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c> for a document type known only as a
    ///     <see cref="Type" />.
    /// </summary>
    Task IEventStore.RebuildSingleTagAsync(Type documentType, object tagValue, string? tenantId,
        CancellationToken token)
        => Advanced.RebuildSingleTagAsync(documentType, tagValue, tenantId, token);

    Task IEventStore.RebuildSingleStreamAsync(Type documentType, object streamIdentity, string? tenantId,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(documentType);
        ArgumentNullException.ThrowIfNull(streamIdentity);

        var projection = Options.Projections.All.FirstOrDefault(x =>
                             x is IAggregateProjection aggregate && aggregate.AggregateType == documentType)
                         ?? Options.Projections.All.FirstOrDefault(x => x.PublishedTypes().Contains(documentType))
                         ?? throw new ArgumentException(
                             $"No projection registered on this Fisher store produces {documentType.FullName}, so "
                             + "there is no single-stream projection document of that type to rebuild.",
                             nameof(documentType));

        return RebuildSingleStreamThroughAdvancedAsync(projection, documentType, streamIdentity, tenantId, token);
    }

    Task IEventStore.RebuildSingleStreamAsync(string projectionName, object streamIdentity, string? tenantId,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentNullException.ThrowIfNull(streamIdentity);

        var projection = Options.Projections.All.FirstOrDefault(x => x.Name == projectionName)
                         ?? throw new ArgumentException(
                             $"No projection named '{projectionName}' is registered on this Fisher store. Pass the "
                             + "projection's name without a version suffix, as ShardName.Name carries it.",
                             nameof(projectionName));

        var documentType = projection is IAggregateProjection aggregate
            ? aggregate.AggregateType
            : projection.PublishedTypes().FirstOrDefault() ?? typeof(object);

        return RebuildSingleStreamThroughAdvancedAsync(projection, documentType, streamIdentity, tenantId, token);
    }

    private Task RebuildSingleStreamThroughAdvancedAsync(IProjectionSource<IDocumentSession, IQuerySession> projection,
        Type documentType, object streamIdentity, string? tenantId, CancellationToken token)
    {
        if (projection is not IAggregateProjection { Scope: AggregationScope.SingleStream })
        {
            throw new InvalidOperationException(
                $"Projection '{projection.Name}' is not a single-stream aggregation, so one stream's document of "
                + $"{documentType.FullName} cannot be rebuilt from that stream alone. Rebuild the whole projection.");
        }

        var expected = Options.Events.StreamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);
        if (streamIdentity.GetType() != expected)
        {
            throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                $"This Fisher store identifies streams by {expected.Name}, but the identity to rebuild was a "
                + $"{streamIdentity.GetType().FullName}.");
        }

        return (Task)InvokeClosed(expected == typeof(Guid) ? RebuildByGuid : RebuildByKey, documentType, Advanced,
            [streamIdentity, tenantId, token])!;
    }

    private static readonly MethodInfo RebuildByGuid = typeof(AdvancedOperations).GetMethods()
        .Single(x => x is { Name: nameof(AdvancedOperations.RebuildSingleStreamAsync), IsGenericMethod: true }
                     && x.GetParameters()[0].ParameterType == typeof(Guid));

    private static readonly MethodInfo RebuildByKey = typeof(AdvancedOperations).GetMethods()
        .Single(x => x is { Name: nameof(AdvancedOperations.RebuildSingleStreamAsync), IsGenericMethod: true }
                     && x.GetParameters()[0].ParameterType == typeof(string));
}
