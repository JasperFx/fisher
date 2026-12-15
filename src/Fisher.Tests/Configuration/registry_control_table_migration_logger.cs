using Fisher.Storage;
using JasperFx;
using Microsoft.Data.Sqlite;
using Weasel.Core.Migrations;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#763: the tenant registry's control table is created through Weasel's
///     <c>MasterTableTenancyBase</c>, whose DDL used to be reported nowhere. Since weasel#942 the base reports it to
///     its <c>MigrationLogger</c>, and Fisher hands it <c>StoreOptions.MigrationLogger</c> (fisher#757), so the
///     control table's DDL goes wherever the rest of the store's DDL goes.
/// </summary>
public class registry_control_table_migration_logger : IAsyncLifetime
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-registry-logger-" + Guid.NewGuid().ToString("n")[..8]);

    private readonly TemporaryDatabase _registry = TemporaryDatabase.Create("registry-logger");

    private readonly StringWriter _ddl = new();

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _ddl.DisposeAsync();
        _registry.Dispose();

        if (Directory.Exists(_directory))
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // A tenant file still held by a pooled connection; the directory is under temp.
            }
        }
    }

    private string ConnectionStringFor(string tenantId)
        => new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, $"{tenantId}.db") }.ToString();

    [Fact]
    public async Task the_control_table_ddl_goes_to_the_store_migration_logger()
    {
        MasterTableTenantSource? source = null;

        await using var store = DocumentStore.For(options =>
        {
            options.AutoCreateSchemaObjects = AutoCreate.All;

            source = options.MultiTenantedDatabasesInRegistry(x =>
            {
                x.ConnectionString = _registry.ConnectionString;
                x.SeedDatabases.RegisterDefault(ConnectionStringFor("default"));
            });

            // Set AFTER the registry is configured, so the logger has to be read when the store is built rather
            // than when the source is constructed.
            options.MigrationLogger = new DefaultMigrationLogger(_ddl);
        });

        source!.MigrationLogger.ShouldBeSameAs(store.Options.MigrationLogger);

        await source.AddTenantAsync("one", ConnectionStringFor("one"), TestContext.Current.CancellationToken);

        _ddl.ToString().ShouldContain(SqliteMasterTenantTableDialect.TableName);
    }

    [Fact]
    public void a_source_used_before_its_store_is_built_takes_the_logger_configured_so_far()
    {
        var logger = new DefaultMigrationLogger(_ddl);
        var options = new StoreOptions { MigrationLogger = logger };

        var source = options.MultiTenantedDatabasesInRegistry(x =>
        {
            x.ConnectionString = _registry.ConnectionString;
            x.SeedDatabases.RegisterDefault(ConnectionStringFor("default"));
        });

        source.MigrationLogger.ShouldBeSameAs(logger);
    }
}
