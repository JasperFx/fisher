using JasperFx.Documents;
using Microsoft.Data.Sqlite;

namespace Fisher;

/// <summary>
///     <see cref="IDocumentStoreDiagnostics.DescribeIndexUsageAsync" /> (fisher#705, jasperfx#1319): the indexes of a
///     document type's table, with the usage counters SQLite does not keep left null.
/// </summary>
/// <remarks>
///     <para>
///         <b>SQLite counts no index use.</b> There is no equivalent of <c>pg_stat_user_indexes</c> or
///         <c>sys.dm_db_index_usage_stats</c>, so <c>Scans</c>, <c>LastUsed</c> and <c>WritesSinceWindowStart</c> are null
///         — "this engine does not count them", never zero — <c>WindowStart</c> is null, and <c>Note</c> says so. What it
///         does know is each index's definition, whether it is unique or the primary key, and its size.
///     </para>
///     <para>
///         The list comes from <c>pragma_index_list</c> / <c>pragma_index_info</c> and the definition from
///         <c>sqlite_master.sql</c>; an automatic index (a primary key or <c>UNIQUE</c> constraint) has no SQL of its own,
///         so its definition is rendered from its columns. The size is <c>dbstat</c>'s page total, and null where the
///         SQLite build has no <c>dbstat</c> table.
///     </para>
///     <para>
///         A monitoring read: it never creates the table. A type whose table does not exist yet is reported with no
///         indexes and a note saying why. An unknown type is null. The default database is read; under database-per-tenant
///         every file is built from one configuration, so its indexes are every tenant's.
///     </para>
/// </remarks>
public partial class DocumentStore
{
    internal const string IndexUsageNote =
        "SQLite keeps no index usage statistics, so scans, last use and writes are not counted (null), not zero.";

    async Task<DocumentIndexUsage?> IDocumentStoreDiagnostics.DescribeIndexUsageAsync(string documentTypeName,
        CancellationToken token)
    {
        var (mapping, _) = ResolveForDiagnostics(documentTypeName);
        if (mapping is null) return null;

        await using var connection = await Database.OpenConnectionAsync(token).ConfigureAwait(false);

        var engine = "SQLite " + await ScalarAsync<string>(connection, "select sqlite_version()", token)
            .ConfigureAwait(false);

        if (!await TableExistsAsync(connection, mapping, token).ConfigureAwait(false))
        {
            return new DocumentIndexUsage(documentTypeName, engine, null,
                $"The table {mapping.TableName.Name} does not exist yet, so it has no indexes. " + IndexUsageNote, []);
        }

        var table = mapping.TableName.Name;
        var listed = new List<(string Name, bool Unique, string Origin)>();

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "select name, \"unique\", origin from pragma_index_list($table) order by name";
            command.Parameters.AddWithValue("$table", table);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                listed.Add((reader.GetString(0), reader.GetInt64(1) != 0, reader.GetString(2)));
            }
        }

        var indexes = new List<IndexUsage>(listed.Count);
        foreach (var (name, unique, origin) in listed)
        {
            var definition = await IndexDefinitionAsync(connection, table, name, unique, origin, token)
                .ConfigureAwait(false);
            var size = await IndexSizeAsync(connection, name, token).ConfigureAwait(false);

            indexes.Add(new IndexUsage(name, definition, unique, origin == "pk", size, null, null, null));
        }

        return new DocumentIndexUsage(documentTypeName, engine, null, IndexUsageNote, indexes);
    }

    private static async Task<string> IndexDefinitionAsync(SqliteConnection connection, string table, string name,
        bool unique, string origin, CancellationToken token)
    {
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "select sql from sqlite_master where type = 'index' and name = $name";
            command.Parameters.AddWithValue("$name", name);
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is string sql) return sql;
        }

        var columns = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "select name from pragma_index_info($name) order by seqno";
            command.Parameters.AddWithValue("$name", name);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                columns.Add(reader.IsDBNull(0) ? "<expression>" : reader.GetString(0));
            }
        }

        var kind = origin == "pk" ? "PRIMARY KEY" : unique ? "UNIQUE" : "INDEX";
        return $"{kind} ({string.Join(", ", columns)}) on {table}";
    }

    /// <summary>The index's size in bytes from <c>dbstat</c>, or null where this SQLite build has no <c>dbstat</c>.</summary>
    private static async Task<long?> IndexSizeAsync(SqliteConnection connection, string name, CancellationToken token)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "select sum(pgsize) from dbstat where name = $name and aggregate = 1";
            command.Parameters.AddWithValue("$name", name);
            var raw = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            return raw is null or DBNull ? null : Convert.ToInt64(raw);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static async Task<T?> ScalarAsync<T>(SqliteConnection connection, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T?)await command.ExecuteScalarAsync(token).ConfigureAwait(false);
    }
}
