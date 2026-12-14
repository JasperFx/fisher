using JasperFx;
using Weasel.Core.Migrations;

namespace Fisher.Tests.Schema;

/// <summary>
///     <c>StoreOptions.MigrationLogger</c> is every database's migration logger, tenant databases included
///     (fisher#757).
/// </summary>
/// <remarks>
///     <para>
///         Every <c>FisherDatabase</c> used to be built with a new <see cref="DefaultMigrationLogger" /> over the
///         console. Since fisher#755 first-use DDL goes to the database's logger, but under database-per-tenant
///         setting <c>store.Database.MigrationLogger</c> reached one database, and a tenant that appeared at
///         runtime always wrote to the console. Marten's <c>StoreOptions</c> is the logger for every database it
///         builds, and this is the same reach.
///     </para>
///     <para>
///         The logger is a <see cref="DefaultMigrationLogger" /> over a <see cref="StringWriter" />, as in
///         <c>first_use_ddl_goes_to_the_migration_logger</c>, so failure semantics are the default ones.
///     </para>
/// </remarks>
public class store_level_migration_logger : IAsyncLifetime
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-migration-logger-" + Guid.NewGuid().ToString("n")[..8]);

    private readonly StringWriter _ddl = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _ddl.DisposeAsync();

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

    private CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void the_default_is_weasels_default_logger()
    {
        new StoreOptions().MigrationLogger.ShouldBeOfType<DefaultMigrationLogger>();

        using var database = TemporaryDatabase.Create("migration-logger-default");
        using var store = DocumentStore.For(database.ConnectionString);

        store.Database.MigrationLogger.ShouldBeOfType<DefaultMigrationLogger>();
    }

    [Fact]
    public void a_null_logger_is_refused()
    {
        Should.Throw<ArgumentNullException>(() => new StoreOptions().MigrationLogger = null!);
    }

    [Fact]
    public async Task every_tenant_database_writes_its_first_use_ddl_to_the_store_logger()
    {
        var logger = new DefaultMigrationLogger(_ddl);

        await using var store = DocumentStore.For(options =>
        {
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.MigrationLogger = logger;
            options.MultiTenantedDatabases(databases => databases.InDirectory(_directory).AddTenants("north", "south"));
        });

        store.Tenancy.AllDatabases().Count.ShouldBe(2);
        foreach (var database in store.Tenancy.AllDatabases())
        {
            database.MigrationLogger.ShouldBeSameAs(logger);
        }

        foreach (var tenant in new[] { "north", "south" })
        {
            _ddl.GetStringBuilder().Clear();

            await using (var session = store.LightweightSession(tenant))
            {
                session.Store(new TenantLoggedDocument { Id = tenant });
                await session.SaveChangesAsync(Token);
            }

            _ddl.ToString().ShouldContain("fi_doc_tenantloggeddocument", customMessage: tenant);
        }
    }

    /// <remarks>
    ///     The case nothing else could reach: the database does not exist until the tenant is first named, so
    ///     there is no <c>store.Database</c>-style handle to set a logger on beforehand. Its first-use migration
    ///     is the whole configuration, so the event store's tables land in the logger along with the document's.
    /// </remarks>
    [Fact]
    public async Task a_tenant_added_at_runtime_writes_its_first_use_ddl_to_the_store_logger()
    {
        var directory = _directory;
        var ddl = _ddl;

        #region sample_fisher_store_level_migration_logger

        await using var store = DocumentStore.For(options =>
        {
            options.MultiTenantedDatabasesInDirectory(directory);

            // Every database this store builds writes its migration DDL here, including the database of a
            // tenant that first appears at runtime
            options.MigrationLogger = new DefaultMigrationLogger(ddl);
        });

        #endregion

        await using (var session = store.LightweightSession("arrived-late"))
        {
            session.Store(new TenantLoggedDocument { Id = "one" });
            session.Events.StartStream(Guid.NewGuid(), new TenantLoggedEvent("a"));
            await session.SaveChangesAsync(Token);
        }

        store.Tenancy.DatabaseFor("arrived-late").MigrationLogger.ShouldBeSameAs(store.Options.MigrationLogger);

        _ddl.ToString().ShouldContain("fi_doc_tenantloggeddocument");
        _ddl.ToString().ShouldContain("fi_events");
    }
}

public class TenantLoggedDocument
{
    public string Id { get; set; } = string.Empty;
}

public record TenantLoggedEvent(string Name);
