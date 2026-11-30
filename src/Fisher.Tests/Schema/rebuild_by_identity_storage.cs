using JasperFx;
using Microsoft.Data.Sqlite;
using Weasel.Core;

namespace Fisher.Tests.Schema;

/// <summary>
///     fisher#708 / jasperfx#1321: the rebuild-by-identity storage ships with Fisher 2.0 although nothing writes it
///     yet. <c>fi_rebuild_plan</c> and <c>fi_rebuild_queue</c> are created with the event store's schema, and
///     <c>fi_event_progression</c> gains <c>mode</c> and <c>rebuild_threshold</c>, also on a file an earlier Fisher
///     shaped.
/// </summary>
public class rebuild_by_identity_storage
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DocumentStore storeFor(TemporaryDatabase database) => DocumentStore.For(o =>
    {
        o.ConnectionString = database.ConnectionString;
        o.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
    });

    private static async Task<List<(string Name, string Type, bool NotNull, string? Default, int PrimaryKey)>>
        columnsOf(TemporaryDatabase database, string table)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select name, type, \"notnull\", dflt_value, pk from pragma_table_info('{table}')";

        var columns = new List<(string, string, bool, string?, int)>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            columns.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0,
                reader.IsDBNull(3) ? null : reader.GetString(3), (int)reader.GetInt64(4)));
        }

        return columns;
    }

    private static async Task executeAsync(TemporaryDatabase database, string sql)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<long> scalarAsync(TemporaryDatabase database, string sql)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
    }

    [Fact]
    public async Task a_new_store_creates_the_plan_and_queue_tables_empty()
    {
        using var database = TemporaryDatabase.Create("rebuild-storage-new");
        await using var store = storeFor(database);

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var plan = await columnsOf(database, "fi_rebuild_plan");
        plan.Select(x => x.Name).ShouldBe(["shard_name", "tenant_id", "ceiling", "total", "completed", "failed",
            "status", "started_at", "last_page_at"]);
        plan.Where(x => x.PrimaryKey > 0).Select(x => x.Name).ShouldBe(["shard_name", "tenant_id"]);

        var queue = await columnsOf(database, "fi_rebuild_queue");
        queue.Select(x => x.Name).ShouldBe(["shard_name", "tenant_id", "ordinal", "stream_id", "status", "attempts",
            "last_error"]);
        queue.Where(x => x.PrimaryKey > 0).OrderBy(x => x.PrimaryKey).Select(x => x.Name)
            .ShouldBe(["shard_name", "tenant_id", "ordinal"]);

        var progression = await columnsOf(database, "fi_event_progression");
        var mode = progression.Single(x => x.Name == "mode");
        mode.Type.ShouldBe("TEXT");
        mode.Default.ShouldBe("'none'");
        var threshold = progression.Single(x => x.Name == "rebuild_threshold");
        threshold.Type.ShouldBe("INTEGER");
        threshold.Default.ShouldBe("0");

        (await scalarAsync(database, "select count(*) from fi_rebuild_plan")).ShouldBe(0);
        (await scalarAsync(database, "select count(*) from fi_rebuild_queue")).ShouldBe(0);

        await store.AssertDatabaseMatchesConfigurationAsync(Token);
    }

    [Fact]
    public async Task a_file_from_an_earlier_fisher_gains_the_storage_and_keeps_its_progress()
    {
        using var database = TemporaryDatabase.Create("rebuild-storage-upgrade");

        await using (var store = storeFor(database))
        {
            await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        }

        // Put the file back into the shape Fisher 1.x and 2.0.0-rc.3 leave: no rebuild tables, and a progression
        // table without the two columns, holding a shard's progress.
        await executeAsync(database, """
            drop table fi_rebuild_plan;
            drop table fi_rebuild_queue;
            alter table fi_event_progression drop column mode;
            alter table fi_event_progression drop column rebuild_threshold;
            insert into fi_event_progression (name, last_seq_id) values ('Trips:All', 42);
            """);

        (await columnsOf(database, "fi_event_progression")).ShouldNotContain(x => x.Name == "mode");

        await using (var upgraded = storeFor(database))
        {
            var migration = await upgraded.Advanced.CreateMigrationAsync(Token);
            migration.Difference.ShouldNotBe(SchemaPatchDifference.None);

            await upgraded.ApplyAllConfiguredChangesToDatabaseAsync(Token);
            await upgraded.AssertDatabaseMatchesConfigurationAsync(Token);

            (await upgraded.Advanced.CreateMigrationAsync(Token)).Difference.ShouldBe(SchemaPatchDifference.None);
        }

        (await scalarAsync(database, "select last_seq_id from fi_event_progression where name = 'Trips:All'"))
            .ShouldBe(42);
        (await scalarAsync(database,
                "select count(*) from fi_event_progression where name = 'Trips:All' and mode = 'none' and rebuild_threshold = 0"))
            .ShouldBe(1);
        (await scalarAsync(database, "select count(*) from fi_rebuild_plan")).ShouldBe(0);
        (await scalarAsync(database, "select count(*) from fi_rebuild_queue")).ShouldBe(0);
    }
}
