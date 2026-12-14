using System.Collections.Concurrent;
using System.Data.Common;
using JasperFx;
using Microsoft.Data.Sqlite;
using Weasel.Core.Migrations;

namespace Fisher.Tests.Schema;

/// <summary>
///     A first-use apply does not record an object as ensured unless it was created, whatever the migration
///     logger does with a failure (fisher#758).
/// </summary>
/// <remarks>
///     <para>
///         Weasel.Sqlite rethrows a failed statement only for a <see cref="DefaultMigrationLogger" />. Since
///         fisher#755 routed first-use DDL to the database's logger, a logger whose <c>OnFailure</c> returns
///         swallowed a failed <c>CREATE</c>, and Fisher then cached the document table, the event store or the
///         Hi-Lo table as ensured. Every later use failed with <c>no such table</c>, the real error gone, and
///         went on failing after the cause was removed.
///     </para>
///     <para>
///         The failure is planted with an index that already has the table's name. SQLite refuses a
///         <c>CREATE TABLE</c> over an index name even with <c>IF NOT EXISTS</c>, which covers only tables and
///         views, and Weasel's diff still reports the table missing. Each test checks both halves: the first
///         use throws the statement's own error, and once the index is gone the next use creates the table.
///         Before the fix the first half saw <c>no such table</c> and the second never recovered.
///     </para>
/// </remarks>
public class a_swallowed_first_use_failure_is_not_cached : IAsyncLifetime
{
    private const string ExistingIndexError = "there is already an index named";

    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("swallowed-first-use");
    private readonly SwallowingMigrationLogger _logger = new();
    private DocumentStore _store = null!;

    public ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<SwallowedRegisteredDocument>();
            options.MigrationLogger = _logger;
        });

        return default;
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task a_document_table_is_not_cached_as_ensured()
    {
        await blockAsync("fi_doc_swalloweddocument");

        var failure = await Should.ThrowAsync<Exception>(() => storeAsync(new SwallowedDocument { Id = "one" }));
        failure.ToString().ShouldContain(ExistingIndexError);
        _logger.Failures.ShouldNotBeEmpty();

        await unblockAsync("fi_doc_swalloweddocument");

        await storeAsync(new SwallowedDocument { Id = "two" });

        await using var query = _store.QuerySession();
        (await query.LoadAsync<SwallowedDocument>("two", Token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task the_event_store_is_not_cached_as_ensured()
    {
        await blockAsync("fi_streams");

        var failure = await Should.ThrowAsync<Exception>(startStreamAsync);
        failure.ToString().ShouldContain(ExistingIndexError);
        _logger.Failures.ShouldNotBeEmpty();

        await unblockAsync("fi_streams");

        await startStreamAsync();
    }

    [Fact]
    public async Task the_hilo_table_is_not_cached_as_ensured()
    {
        await blockAsync("fi_hilo");

        var failure = await Should.ThrowAsync<Exception>(() => storeAsync(new SwallowedNumberedDocument()));
        failure.ToString().ShouldContain(ExistingIndexError);
        _logger.Failures.ShouldNotBeEmpty();

        await unblockAsync("fi_hilo");

        var document = new SwallowedNumberedDocument();
        await storeAsync(document);
        document.Id.ShouldBeGreaterThan(0);
    }

    /// <remarks>
    ///     An explicit apply keeps Weasel's contract, so a swallowing logger still swallows there. What it must
    ///     not do is mark the objects ensured afterwards (polecat#1095's shortcut), or the first use skips the
    ///     check that would have created the table. A runtime tenant's first-use migration is this same apply.
    /// </remarks>
    [Fact]
    public async Task an_explicit_apply_a_logger_swallowed_does_not_mark_tables_ensured()
    {
        await blockAsync("fi_doc_swallowedregistereddocument");

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        _logger.Failures.ShouldNotBeEmpty();

        await unblockAsync("fi_doc_swallowedregistereddocument");

        await storeAsync(new SwallowedRegisteredDocument { Id = "one" });

        await using var query = _store.QuerySession();
        (await query.LoadAsync<SwallowedRegisteredDocument>("one", Token)).ShouldNotBeNull();
    }

    private async Task storeAsync<T>(T document) where T : notnull
    {
        await using var session = _store.LightweightSession();
        session.Store(document);
        await session.SaveChangesAsync(Token);
    }

    private async Task startStreamAsync()
    {
        await using var session = _store.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new SwallowedEvent("a"));
        await session.SaveChangesAsync(Token);
    }

    private Task blockAsync(string tableName)
        => executeAsync($"create table if not exists blocker (x); create index \"{tableName}\" on blocker (x);");

    private Task unblockAsync(string tableName) => executeAsync($"drop index \"{tableName}\";");

    private async Task executeAsync(string sql)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(Token);

        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class SwallowingMigrationLogger : IMigrationLogger
    {
        public ConcurrentQueue<Exception> Failures { get; } = new();

        public void SchemaChange(string sql)
        {
        }

        public void OnFailure(DbCommand command, Exception ex) => Failures.Enqueue(ex);
    }
}

public class SwallowedDocument
{
    public string Id { get; set; } = string.Empty;
}

public class SwallowedRegisteredDocument
{
    public string Id { get; set; } = string.Empty;
}

public class SwallowedNumberedDocument
{
    public int Id { get; set; }
}

public record SwallowedEvent(string Name);
