using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Events;

public record ScopeRegionId(Guid Value);

public record ScopeOrderPlaced(string Customer);

/// <summary>
///     Parity check for marten#6497: under conjoined tenancy, <c>AssignTagWhere</c> issued through
///     <c>session.ForTenant(t)</c> tags tenant <c>t</c>'s events and moves tenant <c>t</c>'s tag versions, not the
///     tenant of the session that saves. The same stream id is used in both tenants so one where clause matches both.
/// </summary>
public class marten_parity_6497_assign_tag_where_through_for_tenant : IAsyncLifetime
{
    private const string Red = "red";
    private const string Parent = StorageConstants.DefaultTenantId;

    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("marten-6497");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.TenancyStyle = TenancyStyle.Conjoined;
            options.Events.AddEventType<ScopeOrderPlaced>();
            options.Events.RegisterTagType<ScopeRegionId>("scope_region");
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<Guid> StartTheSameStreamInBothTenantsAsync()
    {
        var streamId = Guid.NewGuid();
        foreach (var tenant in new[] { Parent, Red })
        {
            await using var session = _store.LightweightSession(tenant);
            session.Events.StartStream(streamId, new ScopeOrderPlaced("Alice"));
            await session.SaveChangesAsync(Token);
        }

        return streamId;
    }

    // Read straight from storage: a tag read filters by tenant, so it does not see a tag on another tenant's event
    private async Task<long> TaggedEventsOfAsync(string tenantId)
    {
        await using var connection = await _store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "select count(*) from fi_event_tag_scope_region t join fi_events e on e.seq_id = t.seq_id where e.tenant_id = $tenant";
        command.Parameters.AddWithValue("$tenant", tenantId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
    }

    private async Task<string[]> TenantsOfTheTagVersionsAsync()
    {
        await using var connection = await _store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "select distinct tenant_id from fi_dcb_tag_version where tag_table like 'scope_region%' order by tenant_id";

        var tenants = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token)) tenants.Add(reader.GetString(0));
        return tenants.ToArray();
    }

    private async Task<int> EventsTaggedInAsync(string tenantId, ScopeRegionId region)
    {
        await using var query = _store.QuerySession(tenantId);
        return (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(region), Token)).Count;
    }

    [Fact]
    public async Task assign_tag_where_through_for_tenant_tags_and_moves_the_versions_of_that_tenant()
    {
        var streamId = await StartTheSameStreamInBothTenantsAsync();
        var region = new ScopeRegionId(Guid.NewGuid());

        await using (var session = _store.LightweightSession())
        {
            session.ForTenant(Red).Events.AssignTagWhere(x => x.StreamId == streamId, region);
            await session.SaveChangesAsync(Token);
        }

        (await TaggedEventsOfAsync(Red)).ShouldBe(1);
        (await TaggedEventsOfAsync(Parent)).ShouldBe(0);
        (await EventsTaggedInAsync(Red, region)).ShouldBe(1);
        (await EventsTaggedInAsync(Parent, region)).ShouldBe(0);
        (await TenantsOfTheTagVersionsAsync()).ShouldBe([Red]);
    }

    [Fact]
    public async Task assign_tag_where_on_the_parent_session_tags_and_moves_the_versions_of_the_parents_tenant()
    {
        var streamId = await StartTheSameStreamInBothTenantsAsync();
        var region = new ScopeRegionId(Guid.NewGuid());

        await using (var session = _store.LightweightSession())
        {
            session.Events.AssignTagWhere(x => x.StreamId == streamId, region);
            await session.SaveChangesAsync(Token);
        }

        (await TaggedEventsOfAsync(Parent)).ShouldBe(1);
        (await TaggedEventsOfAsync(Red)).ShouldBe(0);
        (await EventsTaggedInAsync(Parent, region)).ShouldBe(1);
        (await EventsTaggedInAsync(Red, region)).ShouldBe(0);
        (await TenantsOfTheTagVersionsAsync()).ShouldBe([Parent]);
    }
}
