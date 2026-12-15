using JasperFx;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Documents;

/// <summary>
///     fisher#770: <c>FisherDatabase.ExistingTableForAsync</c> and <c>ListTenantIdsForAsync</c>, for Wolverine's saga
///     diagnostics (wolverine#6579), find a document type's table and list the tenants with rows in it without ever
///     creating the table.
/// </summary>
public class document_table_tenant_listing : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("table-tenants");
    private DocumentStore _store = null!;

    private CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<ConjoinedSaga>().MultiTenanted();
        });

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task a_table_that_does_not_exist_is_reported_missing_and_is_not_created()
    {
        var before = await TablesAsync();

        (await _store.Database.ExistingTableForAsync<ConjoinedSaga>(Token)).ShouldBeNull();
        (await _store.Database.ListTenantIdsForAsync<ConjoinedSaga>(Token)).ShouldBeEmpty();
        (await _store.Database.ExistingTableForAsync(typeof(PlainSaga), Token)).ShouldBeNull();
        (await _store.Database.ListTenantIdsForAsync(typeof(PlainSaga), Token)).ShouldBeEmpty();

        // Asked twice over each type, and the catalog is as it was.
        (await TablesAsync()).ShouldBe(before);

        // The same names a write then creates, so the answers above were about these tables.
        await StoreAsync("acme", new ConjoinedSaga { Id = Guid.NewGuid() });
        await StoreAsync("acme", new PlainSaga { Id = Guid.NewGuid() });
        (await _store.Database.ExistingTableForAsync<ConjoinedSaga>(Token)).ShouldNotBeNull();
        (await _store.Database.ExistingTableForAsync<PlainSaga>(Token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task one_tenant()
    {
        await StoreAsync("acme", new ConjoinedSaga { Id = Guid.NewGuid() });

        var table = await _store.Database.ExistingTableForAsync<ConjoinedSaga>(Token);
        table.ShouldNotBeNull();
        (await TablesAsync()).ShouldContain(table);

        (await _store.Database.ListTenantIdsForAsync<ConjoinedSaga>(Token)).ShouldBe(["acme"]);
    }

    [Fact]
    public async Task several_tenants_listed_once_each_in_ordinal_order()
    {
        await StoreAsync("north", new ConjoinedSaga { Id = Guid.NewGuid() }, new ConjoinedSaga { Id = Guid.NewGuid() });
        await StoreAsync("acme", new ConjoinedSaga { Id = Guid.NewGuid() });
        await StoreAsync("Beta", new ConjoinedSaga { Id = Guid.NewGuid() });

        (await _store.Database.ListTenantIdsForAsync(typeof(ConjoinedSaga), Token))
            .ShouldBe(["Beta", "acme", "north"]);
    }

    [Fact]
    public async Task a_type_without_conjoined_tenancy_has_a_table_but_no_tenant_dimension()
    {
        await StoreAsync("acme", new PlainSaga { Id = Guid.NewGuid() });

        (await _store.Database.ExistingTableForAsync<PlainSaga>(Token)).ShouldNotBeNull();
        (await _store.Database.ListTenantIdsForAsync<PlainSaga>(Token)).ShouldBeEmpty();
    }

    private async Task StoreAsync<T>(string tenantId, params T[] documents) where T : notnull
    {
        await using var session = _store.LightweightSession(tenantId);
        foreach (var document in documents)
        {
            session.Store(document);
        }

        await session.SaveChangesAsync(Token);
    }

    private async Task<List<string>> TablesAsync()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "select name from sqlite_master where type = 'table'";

        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public class ConjoinedSaga
    {
        public Guid Id { get; set; }
    }

    public class PlainSaga
    {
        public Guid Id { get; set; }
    }
}
