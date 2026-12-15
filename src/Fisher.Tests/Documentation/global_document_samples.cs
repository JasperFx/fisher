using JasperFx;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Fisher.Linq;
using Fisher.Projections;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Documentation;

/*
 * The compiled source behind docs/events/projections/multi-stream-projections.md's "A single global document"
 * section (fisher#765), after the HotelManagement sample's SalesReport. The tests below pin its behaviour.
 */

#region sample_global_document_events
public record FolioSettled(Guid BookingId, decimal TotalCharges);

public record FolioRefunded(Guid BookingId, decimal Amount);
#endregion

#region sample_global_document_projection
public class SalesReport
{
    // The one well-known identity. Every contributing event maps to it
    public const string TheReport = "sales";

    public string Id { get; set; } = TheReport;
    public decimal TotalRevenue { get; set; }
    public int TransactionCount { get; set; }
    public decimal AverageBookingValue { get; set; }
}

public partial class SalesReportProjection : MultiStreamProjection<SalesReport, string>
{
    public SalesReportProjection()
    {
        // One Identity() rule per contributing event type, all naming the same document.
        // A common interface or base type on the events would need just one rule
        Identity<FolioSettled>(_ => SalesReport.TheReport);
        Identity<FolioRefunded>(_ => SalesReport.TheReport);
    }

    public void Apply(FolioSettled e, SalesReport report)
    {
        report.TotalRevenue += e.TotalCharges;
        report.TransactionCount++;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }

    public void Apply(FolioRefunded e, SalesReport report)
    {
        report.TotalRevenue -= e.Amount;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }
}
#endregion

public static class global_document_samples
{
    public static void register(StoreOptions options)
    {
        #region sample_registering_global_document_projection
        // Async: the daemon is the only writer of the one row every contributing event updates
        options.Projections.Add(new SalesReportProjection(), ProjectionLifecycle.Async);
        #endregion
    }

    public static void register_conjoined(StoreOptions options)
    {
        #region sample_global_document_under_conjoined_tenancy
        options.Events.TenancyStyle = TenancyStyle.Conjoined;

        // The projected document has to be conjoined too. Each tenant then gets its own "sales" report
        options.Schema.For<SalesReport>().MultiTenanted();

        options.Projections.Add(new SalesReportProjection(), ProjectionLifecycle.Async);
        #endregion
    }

    public static async Task<SalesReport?> read(IQuerySession session, CancellationToken token)
    {
        #region sample_reading_global_document
        var report = await session.LoadAsync<SalesReport>(SalesReport.TheReport, token);
        #endregion

        return report;
    }
}

public class global_document_projection : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("global-document");
    private DocumentStore? _store;
    private IProjectionDaemon? _daemon;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_daemon is not null)
        {
            await _daemon.StopAllAsync();
            _daemon.Dispose();
        }

        if (_store is not null) await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<DocumentStore> buildAsync(Action<StoreOptions> configure)
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            configure(options);
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        return _store;
    }

    private async Task catchUpAsync(DocumentStore store)
    {
        _daemon = await store.BuildProjectionDaemonAsync();
        await _daemon.StartAllAsync();
        await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
    }

    [Fact]
    public async Task every_contributing_event_lands_on_the_one_document()
    {
        var store = await buildAsync(global_document_samples.register);

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 300m));
            session.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 500m));
            await session.SaveChangesAsync(Token);
        }

        await using (var session = store.LightweightSession())
        {
            var refunded = Guid.NewGuid();
            session.Events.StartStream(refunded, new FolioSettled(refunded, 400m));
            session.Events.Append(refunded, new FolioRefunded(refunded, 100m));
            await session.SaveChangesAsync(Token);
        }

        await catchUpAsync(store);

        await using var query = store.QuerySession();
        var report = await global_document_samples.read(query, Token);

        report.ShouldNotBeNull();
        report.TransactionCount.ShouldBe(3);
        report.TotalRevenue.ShouldBe(1100m);
        report.AverageBookingValue.ShouldBe(366.67m);

        (await query.Query<SalesReport>().CountAsync(Token)).ShouldBe(1);
    }

    [Fact]
    public async Task conjoined_tenancy_gives_one_document_per_tenant()
    {
        var store = await buildAsync(global_document_samples.register_conjoined);

        await using (var red = store.LightweightSession("red"))
        {
            red.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 100m));
            red.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 200m));
            await red.SaveChangesAsync(Token);
        }

        await using (var blue = store.LightweightSession("blue"))
        {
            blue.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 50m));
            await blue.SaveChangesAsync(Token);
        }

        await catchUpAsync(store);

        await using var redQuery = store.QuerySession("red");
        var redReport = await global_document_samples.read(redQuery, Token);
        redReport.ShouldNotBeNull();
        redReport.TotalRevenue.ShouldBe(300m);
        redReport.TransactionCount.ShouldBe(2);

        await using var blueQuery = store.QuerySession("blue");
        var blueReport = await global_document_samples.read(blueQuery, Token);
        blueReport.ShouldNotBeNull();
        blueReport.TotalRevenue.ShouldBe(50m);
        blueReport.TransactionCount.ShouldBe(1);
    }
}
