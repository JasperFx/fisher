using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Events;

public record TenantLoadedEvent(string Tenant);

public record OtherTenantLoadedEvent(string Tenant);

/// <summary>
///     fisher#818, port of marten#6464 (marten PR #6465). Under conjoined tenancy <c>Events.LoadAsync(eventId)</c>,
///     <c>LoadAsync&lt;T&gt;(eventId)</c> and a batch's <c>Events.Load(eventId)</c> read by event id with no tenant
///     filter, so a session loaded another tenant's event by id. They now apply the same tenant filter as the
///     session's other event reads, and another tenant's event loads as null.
/// </summary>
public class load_event_by_id_stays_in_its_tenant
{
    private const string Red = "red";
    private const string Blue = "blue";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(TemporaryDatabase, DocumentStore)> StoreFor(StreamIdentity identity)
    {
        var database = TemporaryDatabase.Create($"load-event-tenant-{identity}");
        var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.TenancyStyle = TenancyStyle.Conjoined;
            options.Events.StreamIdentity = identity;
            options.Events.AddEventType<TenantLoadedEvent>();
            options.Events.AddEventType<OtherTenantLoadedEvent>();
        });

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        return (database, store);
    }

    private static async Task<Guid> AppendAsync(DocumentStore store, StreamIdentity identity, string? tenantId)
    {
        await using var session = tenantId is null ? store.LightweightSession() : store.LightweightSession(tenantId);
        var @event = new TenantLoadedEvent(tenantId ?? StorageConstants.DefaultTenantId);

        IReadOnlyList<IEvent> events;
        if (identity == StreamIdentity.AsGuid)
        {
            var streamId = Guid.NewGuid();
            session.Events.StartStream(streamId, @event);
            await session.SaveChangesAsync(Token);
            events = await session.Events.FetchStreamAsync(streamId, token: Token);
        }
        else
        {
            var streamKey = "stream-" + Guid.NewGuid();
            session.Events.StartStream(streamKey, @event);
            await session.SaveChangesAsync(Token);
            events = await session.Events.FetchStreamAsync(streamKey, token: Token);
        }

        return events.Single().Id;
    }

    [Theory]
    [InlineData(StreamIdentity.AsGuid)]
    [InlineData(StreamIdentity.AsString)]
    public async Task load_by_id_only_reads_the_sessions_tenant(StreamIdentity identity)
    {
        var (database, store) = await StoreFor(identity);
        using var _ = database;
        await using var __ = store;

        var redEventId = await AppendAsync(store, identity, Red);
        var blueEventId = await AppendAsync(store, identity, Blue);
        var defaultEventId = await AppendAsync(store, identity, null);

        await using var red = store.QuerySession(Red);

        // Untyped
        (await red.Events.LoadAsync(redEventId, Token)).ShouldNotBeNull().TenantId.ShouldBe(Red);
        (await red.Events.LoadAsync(blueEventId, Token)).ShouldBeNull();
        (await red.Events.LoadAsync(defaultEventId, Token)).ShouldBeNull();

        // Typed
        (await red.Events.LoadAsync<TenantLoadedEvent>(redEventId, Token)).ShouldNotBeNull().Data.Tenant.ShouldBe(Red);
        (await red.Events.LoadAsync<TenantLoadedEvent>(blueEventId, Token)).ShouldBeNull();

        // The default tenant's session reads only the default tenant's events
        await using var defaultSession = store.QuerySession();
        (await defaultSession.Events.LoadAsync(defaultEventId, Token)).ShouldNotBeNull().TenantId
            .ShouldBe(StorageConstants.DefaultTenantId);
        (await defaultSession.Events.LoadAsync(redEventId, Token)).ShouldBeNull();

        // Batched
        var batch = red.CreateBatchQuery();
        var redTask = batch.Events.Load(redEventId);
        var blueTask = batch.Events.Load(blueEventId);
        await batch.Execute(Token);

        (await redTask).ShouldNotBeNull().TenantId.ShouldBe(Red);
        (await blueTask).ShouldBeNull();
    }

    [Fact]
    public async Task a_for_tenant_scope_loads_its_own_tenants_event()
    {
        var (database, store) = await StoreFor(StreamIdentity.AsGuid);
        using var _ = database;
        await using var __ = store;

        var redEventId = await AppendAsync(store, StreamIdentity.AsGuid, Red);
        var blueEventId = await AppendAsync(store, StreamIdentity.AsGuid, Blue);

        await using var session = store.LightweightSession(Red);
        var blue = session.ForTenant(Blue);

        (await blue.Events.LoadAsync(blueEventId, Token)).ShouldNotBeNull().TenantId.ShouldBe(Blue);
        (await blue.Events.LoadAsync(redEventId, Token)).ShouldBeNull();
        (await session.Events.LoadAsync(blueEventId, Token)).ShouldBeNull();
    }
}
