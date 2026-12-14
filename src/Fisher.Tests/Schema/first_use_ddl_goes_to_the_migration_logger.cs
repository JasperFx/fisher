using JasperFx;
using Weasel.Core.Migrations;

namespace Fisher.Tests.Schema;

/// <summary>
///     DDL a store applies on first use goes to the database's <c>MigrationLogger</c>, the same as DDL
///     from <c>ApplyAllConfiguredChangesToDatabaseAsync</c> (fisher#755).
/// </summary>
/// <remarks>
///     The first-use paths used to pass Weasel no logger, and Weasel replaces a missing one with a new
///     <see cref="DefaultMigrationLogger" /> over <see cref="Console.Out" />. So a store whose logger had been
///     pointed elsewhere still printed the DDL for every document table, the event store and <c>fi_hilo</c>
///     to stdout, and nothing an application set could reach it. The logger here is a
///     <see cref="DefaultMigrationLogger" /> over a <see cref="StringWriter" /> rather than a custom
///     <see cref="IMigrationLogger" />, because Weasel decides whether a failed statement rethrows by
///     checking for that type, and this test should not change that.
/// </remarks>
public class first_use_ddl_goes_to_the_migration_logger : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("first-use-ddl-logger");
    private readonly StringWriter _ddl = new();
    private DocumentStore _store = null!;

    public ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
        });

        // Set after the store is built, as an application would, and with no
        // ApplyAllConfiguredChangesToDatabaseAsync: every table below comes from first use.
        _store.Database.MigrationLogger = new DefaultMigrationLogger(_ddl);

        return default;
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
        await _ddl.DisposeAsync();
    }

    [Fact]
    public async Task a_document_tables_ddl_goes_to_the_logger()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Store(new LoggedDocument { Id = "one" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        _ddl.ToString().ShouldContain("fi_doc_loggeddocument");
    }

    [Fact]
    public async Task the_event_stores_ddl_goes_to_the_logger()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new LoggedEvent("a"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        _ddl.ToString().ShouldContain("fi_events");
    }

    /// <remarks>
    ///     The Hi-Lo table is created by the sequence itself when <c>Store</c> assigns the id, on a path
    ///     of its own that does not go through the database's migration methods.
    /// </remarks>
    [Fact]
    public async Task the_hilo_tables_ddl_goes_to_the_logger()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Store(new LoggedNumberedDocument());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        _ddl.ToString().ShouldContain("fi_hilo");
    }
}

public class LoggedDocument
{
    public string Id { get; set; } = string.Empty;
}

public class LoggedNumberedDocument
{
    public int Id { get; set; }
}

public record LoggedEvent(string Name);
