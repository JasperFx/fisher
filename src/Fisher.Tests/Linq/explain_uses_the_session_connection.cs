using System.Data;
using System.Text.RegularExpressions;
using Fisher.Linq;
using JasperFx;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Linq;

public class ExplainedCatch
{
    public Guid Id { get; set; }
    public string Species { get; set; } = "";
}

/// <summary>
///     marten#6283 parity check: Marten's <c>ExplainAsync()</c> opened a connection of its own, so an EXPLAIN made through a
///     session saw neither the session's settings nor its open transaction. Fisher's runs through the LINQ provider's own
///     execution path, on the session's connection and in its transaction; this pins that.
/// </summary>
/// <remarks>
///     The discriminating fact is an index created inside a caller's uncommitted transaction, which a session enlisted
///     in that transaction can see and any other connection cannot. An EXPLAIN on a connection of its own reports a scan,
///     because the index does not exist there.
/// </remarks>
public class explain_uses_the_session_connection : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("explain-session");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<ExplainedCatch>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task an_explain_in_an_enlisted_session_sees_the_callers_uncommitted_index()
    {
        // The exact expression Fisher queries Species by, so SQLite's planner can match an index on it
        string expression;
        string table;
        await using (var query = _store.QuerySession())
        {
            var before = await query.Query<ExplainedCatch>().Where(x => x.Species == "Pike").ExplainAsync(Token);
            before.UsesIndex.ShouldBeFalse();

            var found = Regex.Match(before.Sql, @"json_extract\(\s*(?:\w+\.)?data\s*,\s*'[^']+'\s*\)");
            found.Success.ShouldBeTrue(before.Sql);
            expression = Regex.Replace(found.Value, @"\w+\.data", "data");

            table = (await _store.Database.ExistingTableForAsync<ExplainedCatch>(Token)).ShouldNotBeNull();
        }

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, Token);

        await using (var ddl = connection.CreateCommand())
        {
            ddl.Transaction = transaction;
            ddl.CommandText = $"create index ix_explain_uncommitted on {table} ({expression})";
            await ddl.ExecuteNonQueryAsync(Token);
        }

        await using (var enlisted = _store.OpenSession(SessionOptions.ForTransaction(transaction)))
        {
            var plan = await enlisted.Query<ExplainedCatch>().Where(x => x.Species == "Pike").ExplainAsync(Token);

            plan.ToString().ShouldContain("ix_explain_uncommitted");
        }

        await transaction.RollbackAsync(Token);

        // Rolled back, so nothing else ever saw it
        await using var after = _store.QuerySession();
        (await after.Query<ExplainedCatch>().Where(x => x.Species == "Pike").ExplainAsync(Token))
            .ToString().ShouldNotContain("ix_explain_uncommitted");
    }
}
