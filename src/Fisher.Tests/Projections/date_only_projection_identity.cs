using JasperFx;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Fisher.Linq;

namespace Fisher.Tests.Projections;

#region sample_date_only_projection_identity
public readonly record struct SalesDay(DateOnly Value);

public record OrderPlacedOn(SalesDay Day, decimal Amount);

public class DailyOrderTotal
{
    public SalesDay Id { get; set; }
    public decimal Amount { get; set; }
    public int Orders { get; set; }

    public void Apply(OrderPlacedOn e)
    {
        Amount += e.Amount;
        Orders++;
    }
}

public partial class DailyOrderTotalProjection : Fisher.Projections.MultiStreamProjection<DailyOrderTotal, SalesDay>
{
    public DailyOrderTotalProjection()
    {
        Identity<OrderPlacedOn>(x => x.Day);
    }
}

public class RawDailyOrderTotal
{
    public DateOnly Id { get; set; }
    public decimal Amount { get; set; }
    public int Orders { get; set; }

    public void Apply(OrderPlacedOn e)
    {
        Amount += e.Amount;
        Orders++;
    }
}

public partial class RawDailyOrderTotalProjection
    : Fisher.Projections.MultiStreamProjection<RawDailyOrderTotal, DateOnly>
{
    public RawDailyOrderTotalProjection()
    {
        Identity<OrderPlacedOn>(x => x.Day.Value);
    }
}
#endregion

/// <summary>
///     fisher#779 (marten#6341, jasperfx#1458). A multi-stream projection keyed by a strong-typed day,
///     <c>SalesDay(DateOnly)</c>, and by the raw <see cref="DateOnly" />: one read model per day, in a TEXT id column
///     holding <c>yyyy-MM-dd</c>, which orders by date.
/// </summary>
public class date_only_projection_identity : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("date_only_projection_identity");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_store is not null) await _store.DisposeAsync();
        _database.Dispose();
    }

    private void configure(Action<StoreOptions> configure)
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            configure(options);
        });
    }

    private async Task appendAsync(DateOnly monday)
    {
        var tuesday = monday.AddDays(1);

        await using var session = _store.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new OrderPlacedOn(new SalesDay(monday), 10m),
            new OrderPlacedOn(new SalesDay(tuesday), 5m));
        session.Events.StartStream(Guid.NewGuid(), new OrderPlacedOn(new SalesDay(monday), 2.5m));
        await session.SaveChangesAsync(Token);
    }

    private async Task rebuildAsync<TProjection>(ProjectionLifecycle lifecycle)
    {
        if (lifecycle != ProjectionLifecycle.Async) return;

        using var daemon = await _store.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<TProjection>(Token);
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task one_document_per_day(ProjectionLifecycle lifecycle)
    {
        configure(opts => opts.Projections.Add<DailyOrderTotalProjection>(lifecycle));

        var monday = new DateOnly(2026, 12, 21);
        await appendAsync(monday);
        await rebuildAsync<DailyOrderTotalProjection>(lifecycle);

        await using var query = _store.QuerySession();
        var mondayTotal = (await query.LoadAsync<DailyOrderTotal>(new SalesDay(monday), Token)).ShouldNotBeNull();
        mondayTotal.Amount.ShouldBe(12.5m);
        mondayTotal.Orders.ShouldBe(2);

        (await query.Query<DailyOrderTotal>().OrderBy(x => x.Id).Select(x => x.Orders).ToListAsync(Token))
            .ShouldBe([2, 1]);
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task one_document_per_raw_day(ProjectionLifecycle lifecycle)
    {
        configure(opts => opts.Projections.Add<RawDailyOrderTotalProjection>(lifecycle));

        var monday = new DateOnly(2026, 12, 21);
        await appendAsync(monday);
        await rebuildAsync<RawDailyOrderTotalProjection>(lifecycle);

        await using var query = _store.QuerySession();
        var mondayTotal = (await query.LoadAsync<RawDailyOrderTotal>(monday, Token)).ShouldNotBeNull();
        mondayTotal.Amount.ShouldBe(12.5m);
        mondayTotal.Orders.ShouldBe(2);

        (await query.Query<RawDailyOrderTotal>().OrderBy(x => x.Id).Select(x => x.Orders).ToListAsync(Token))
            .ShouldBe([2, 1]);
    }

    [Fact]
    public async Task a_document_with_a_default_day_is_refused()
    {
        configure(_ => { });

        await using var session = _store.LightweightSession();

        // Weasel's assigned-DateOnly strategy refuses default(DateOnly) when the id is assigned, at Store()
        Should.Throw<InvalidOperationException>(() => session.Store(new RawDailyOrderTotal { Orders = 1 }))
            .Message.ShouldContain("default(DateOnly)");
    }

    [Fact]
    public async Task a_document_with_a_default_wrapped_day_is_refused()
    {
        configure(_ => { });

        await using var session = _store.LightweightSession();

        // A wrapped day is assigned too, and default(SalesDay) is not a day either
        Should.Throw<InvalidOperationException>(() => session.Store(new DailyOrderTotal { Orders = 1 }))
            .Message.ShouldContain("0001-01-01");
    }
}
