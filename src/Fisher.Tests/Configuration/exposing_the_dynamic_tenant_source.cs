using Fisher.Storage;
using JasperFx;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Fisher.Tests.Configuration;

public interface IRegistryStore : IDocumentStore;

/// <summary>
///     fisher#718, the port of marten#6196 (marten#6190) and polecat#1144. Store-agnostic tenant administration
///     (CritterWatch's tenant handlers, JasperFx's <c>DynamicTenantSources()</c>) resolves
///     <c>IDynamicTenantSource&lt;string&gt;</c> from the container. Fisher's tenant registry implements it, and no
///     registration put it there, so it was unreachable from DI. <c>ExposeDynamicTenantSource()</c> does.
/// </summary>
public class exposing_the_dynamic_tenant_source : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-expose-" + Guid.NewGuid().ToString("n")[..8]);

    private readonly TemporaryDatabase _registry = TemporaryDatabase.Create("expose-registry");
    private readonly TemporaryDatabase _plain = TemporaryDatabase.Create("expose-plain");

    public exposing_the_dynamic_tenant_source() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        _registry.Dispose();
        _plain.Dispose();

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A tenant file still held by a pooled connection; the directory is under temp.
        }
    }

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private string ConnectionStringFor(string tenantId)
        => new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, $"{tenantId}.db") }.ToString();

    private void Registry(StoreOptions options)
    {
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.MultiTenantedDatabasesInRegistry(x =>
        {
            x.ConnectionString = _registry.ConnectionString;

            // A registry store has no store-level file, so the default tenant is seeded
            x.SeedDatabases.RegisterDefault(ConnectionStringFor("default"));
        });
    }

    [Fact]
    public async Task the_tenant_registry_is_reachable_through_the_shared_admin_surface()
    {
        var services = new ServiceCollection();

        #region sample_fisher_expose_dynamic_tenant_source
        services.AddFisher(options =>
            {
                options.AutoCreateSchemaObjects = AutoCreate.All;
                options.MultiTenantedDatabasesInRegistry(x =>
                {
                    x.ConnectionString = _registry.ConnectionString;
                    x.SeedDatabases.RegisterDefault(ConnectionStringFor("default"));
                });
            })
            // Puts the tenant registry into the container as IDynamicTenantSource<string>
            .ExposeDynamicTenantSource();
        #endregion

        await using var provider = services.BuildServiceProvider();

        var source = provider.DynamicTenantSources().ShouldHaveSingleItem();
        var store = provider.GetRequiredService<DocumentStore>();
        source.ShouldBeSameAs(((DynamicTenancy)store.Tenancy).Source);

        // Dispatched through JasperFx's store-agnostic helper, as CritterWatch does
        await provider.AddTenantAsync("acme", ConnectionStringFor("acme"));
        (await source.FindAsync("acme")).ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task exposing_twice_registers_one_source()
    {
        var services = new ServiceCollection();
        services.AddFisher(Registry).ExposeDynamicTenantSource().ExposeDynamicTenantSource();

        await using var provider = services.BuildServiceProvider();
        provider.DynamicTenantSources().Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_store_that_does_not_ask_registers_nothing()
    {
        var services = new ServiceCollection();
        services.AddFisher(_plain.ConnectionString);

        await using var provider = services.BuildServiceProvider();
        provider.DynamicTenantSources().ShouldBeEmpty();
    }

    [Fact]
    public async Task exposing_a_store_that_is_not_dynamic_is_an_error_rather_than_a_null()
    {
        var services = new ServiceCollection();
        services.AddFisher(_plain.ConnectionString).ExposeDynamicTenantSource();

        await using var provider = services.BuildServiceProvider();

        var refusal = Should.Throw<InvalidOperationException>(() => provider.DynamicTenantSources());
        refusal.Message.ShouldContain("MultiTenantedDatabasesInRegistry");
    }

    [Fact]
    public async Task an_ancillary_store_exposes_its_own_registry()
    {
        var services = new ServiceCollection();
        services.AddFisher(_plain.ConnectionString);
        services.AddFisherStore<IRegistryStore>(Registry).ExposeDynamicTenantSource();

        await using var provider = services.BuildServiceProvider();

        var source = provider.DynamicTenantSources().ShouldHaveSingleItem();
        source.ShouldBeSameAs(((DynamicTenancy)provider.GetRequiredService<IRegistryStore>().Tenancy).Source);
        await Task.CompletedTask;
    }
}
