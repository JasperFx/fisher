using Fisher.EntityFrameworkCore;
using Fisher.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests.DotNet;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.EntityFrameworkCore;

namespace Fisher.EntityFrameworkCore.Tests.Compliance;

#region Fisher's three EF projections over the shared logic

/// <summary>
///     Fisher reaches EF from an aggregation projection by swapping its document storage
///     (<c>ProjectToEfCore</c>), so the projection itself is an ordinary single stream projection. fisher#801: its
///     apply reaches the storage's own DbContext through <c>session.EfCoreContext&lt;TDoc, TContext&gt;()</c>, so the
///     shared logic's side effect is saved with the aggregate. Live aggregation has no storage, so it folds against a
///     scratch context that is never saved.
/// </summary>
#region sample_fisher_ef_core_aggregation_side_effect
public class ComplianceOrderProjection(Func<ComplianceEfDbContext> contextFactory)
    : SingleStreamProjection<ComplianceEfOrder, Guid>
{
    public override ValueTask<ComplianceEfOrder?> EvolveAsync(ComplianceEfOrder? snapshot, Guid id,
        IQuerySession session, IEvent e, CancellationToken cancellation)
    {
        if (session.EfCoreContext<ComplianceEfOrder, ComplianceEfDbContext>() is { } context)
        {
            return new ValueTask<ComplianceEfOrder?>(ComplianceEfProjections.ApplyOrder(snapshot, e, context));
        }

        using var scratch = contextFactory();
        return new ValueTask<ComplianceEfOrder?>(ComplianceEfProjections.ApplyOrder(snapshot, e, scratch));
    }
}
#endregion

public class ComplianceCustomerHistoryProjection : MultiStreamProjection<ComplianceEfCustomerHistory, string>
{
    public ComplianceCustomerHistoryProjection()
    {
        Identity<ComplianceCustomerOrderPlaced>(ComplianceEfProjections.CustomerIdentity);
    }

    public override ComplianceEfCustomerHistory? Evolve(ComplianceEfCustomerHistory? snapshot, string id, IEvent e)
        => ComplianceEfProjections.ApplyCustomer(snapshot, id, e);
}

public class ComplianceOrderDetailProjection : EfCoreEventProjection<ComplianceEfDbContext>
{
    public ComplianceOrderDetailProjection(Func<ComplianceEfDbContext> contextFactory) : base(contextFactory)
    {
        IncludeType<ComplianceOrderPlaced>();
        IncludeType<ComplianceOrderShipped>();
        IncludeType<ComplianceOrderCancelled>();
    }

    protected override async Task ProjectAsync(IEvent @event, ComplianceEfDbContext context,
        IDocumentOperations operations, CancellationToken token)
    {
        await ComplianceEfProjections.ProjectDetailAsync(@event, context, token);

        var log = ComplianceEfProjections.OrderLogFor(@event);
        if (log != null) operations.Store(log);
    }
}

#endregion

/// <summary>fisher#790: Fisher's side of the shared EF Core projection suites (jasperfx#1475).</summary>
public class FisherEfCoreProjectionFixture : EfCoreProjectionComplianceFixture
{
    private TemporaryDatabase? _database;
    private DocumentStore? _store;
    private IProjectionDaemon? _daemon;

    private DocumentStore Store => _store ?? throw new InvalidOperationException("BuildStoreAsync was not called");

    public override async Task BuildStoreAsync(EfComplianceProjection projection, ProjectionLifecycle lifecycle)
    {
        _database = TemporaryDatabase.Create($"efcore-compliance-{projection}-{lifecycle}".ToLowerInvariant());

        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.StreamIdentity = StreamIdentity.AsGuid;

            switch (projection)
            {
                case EfComplianceProjection.SingleStream:
                    // Before the projection, which is the ordering the registry checks
                    options.ProjectToEfCore<ComplianceEfOrder, Guid, ComplianceEfDbContext>(
                        ComplianceEfDbContext.OrdersTable, CreateDbContext);
                    options.Projections.Add(new ComplianceOrderProjection(CreateDbContext), lifecycle);
                    break;

                case EfComplianceProjection.MultiStream:
                    options.ProjectToEfCore<ComplianceEfCustomerHistory, string, ComplianceEfDbContext>(
                        "ef_compliance_customer_histories", CreateDbContext);
                    options.Projections.Add(new ComplianceCustomerHistoryProjection(), lifecycle);
                    break;

                case EfComplianceProjection.EventProjection:
                    options.Schema.For<ComplianceEfOrderLog>();
                    options.Projections.Add(new ComplianceOrderDetailProjection(CreateDbContext), lifecycle);
                    break;
            }
        });

        // The EF tables are EF's own, so EF creates them, and first: EnsureCreated only creates tables in a database
        // that has none yet, which stops being true once Fisher's migration has run
        await using (var context = CreateDbContext())
        {
            await context.Database.EnsureCreatedAsync(Cancellation);
        }

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Cancellation);

        if (lifecycle == ProjectionLifecycle.Async)
        {
            _daemon = await _store.BuildProjectionDaemonAsync();
            await _daemon.StartAllAsync();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (_daemon != null)
        {
            await _daemon.StopAllAsync();
            _daemon.Dispose();
        }

        if (_store != null)
        {
            await _store.DisposeAsync();
        }

        _database?.Dispose();
    }

    public override async Task StartStreamAsync(Guid streamId, params object[] events)
    {
        await using var session = Store.LightweightSession();
        session.Events.StartStream(streamId, events);
        await session.SaveChangesAsync(Cancellation);
    }

    public override async Task AppendAsync(Guid streamId, params object[] events)
    {
        await using var session = Store.LightweightSession();
        session.Events.Append(streamId, events);
        await session.SaveChangesAsync(Cancellation);
    }

    public override async Task AppendInOneSaveAsync(IReadOnlyList<(Guid StreamId, object Event)> appends,
        bool startStreams)
    {
        await using var session = Store.LightweightSession();
        foreach (var (streamId, @event) in appends)
        {
            if (startStreams) session.Events.StartStream(streamId, @event);
            else session.Events.Append(streamId, @event);
        }

        await session.SaveChangesAsync(Cancellation);
    }

    public override Task WaitForProjectionsAsync()
        => _daemon == null
            ? Task.CompletedTask
            : Store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);

    public override ComplianceEfDbContext CreateDbContext()
        => new(new DbContextOptionsBuilder<ComplianceEfDbContext>().UseSqlite(_database!.ConnectionString).Options);

    public override async Task<ComplianceEfOrder?> AggregateStreamAsync(Guid streamId)
    {
        await using var session = Store.QuerySession();
        return await session.Events.AggregateStreamAsync<ComplianceEfOrder>(streamId, token: Cancellation);
    }

    public override async Task<ComplianceEfOrderLog?> LoadOrderLogAsync(Guid id)
    {
        await using var session = Store.QuerySession();
        return await session.LoadAsync<ComplianceEfOrderLog>(id, Cancellation);
    }
}

public class inline_ef_core_projection_compliance : InlineEfCoreProjectionCompliance<FisherEfCoreProjectionFixture>;

public class async_ef_core_projection_compliance : AsyncEfCoreProjectionCompliance<FisherEfCoreProjectionFixture>;

public class live_ef_core_aggregation_compliance : LiveEfCoreAggregationCompliance<FisherEfCoreProjectionFixture>;
