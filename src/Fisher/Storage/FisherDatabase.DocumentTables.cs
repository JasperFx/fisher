using JasperFx;
using JasperFx.MultiTenancy;

namespace Fisher.Storage;

/// <summary>
///     fisher#770: a document type's table in this file, and the tenants that have rows in it, read from the catalog
///     and never created.
/// </summary>
/// <remarks>
///     <para>
///         Wolverine's saga diagnostics count and sweep sagas per tenant (wolverine#6579). Under conjoined tenancy in
///         one file it has to know which tenant ids hold rows for a saga type, and it cannot ask a session for that: a
///         session would provision the table on first use (fisher#333), which a diagnostics read must not do. Marten
///         answers the same question with <c>IMartenDatabase.ExistingTableFor(Type)</c>; these are Fisher's form of it.
///     </para>
///     <para>
///         <b>Read-only.</b> Both look the table up in <c>sqlite_master</c> before touching it, so a type whose table
///         has not been created yet answers null or empty and leaves the file as it was. A sub-class in a document
///         hierarchy resolves to its hierarchy's table, as a session does.
///     </para>
/// </remarks>
public partial class FisherDatabase
{
    /// <summary>
    ///     The name of <paramref name="documentType" />'s table in this database, or null when the table does not
    ///     exist yet. Never creates it (fisher#770).
    /// </summary>
    /// <remarks>
    ///     The name is the bare SQLite table name, which is also how Fisher writes it in SQL: Fisher has no schemas, and a
    ///     <c>DatabaseSchemaName</c> folds into the table's prefix (<c>FisherTableNaming</c>).
    /// </remarks>
    public async Task<string?> ExistingTableForAsync(Type documentType, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(documentType);

        var mapping = _options.Schema.MappingFor(documentType);

        return await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await existingTableAsync(connection, mapping, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ExistingTableForAsync(Type, CancellationToken)" />
    public Task<string?> ExistingTableForAsync<T>(CancellationToken token = default) where T : notnull
        => ExistingTableForAsync(typeof(T), token);

    /// <summary>
    ///     Every tenant id with at least one row of <paramref name="documentType" /> in this database, in ordinal order.
    ///     Empty when the type's table does not exist yet, which is never created (fisher#770).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Only a conjoined document type has a tenant dimension inside a file.</b> Its table carries a
    ///         <c>tenant_id</c> column, and this reads the distinct values of it, soft-deleted rows included, since they
    ///         are still rows a sweep has to reach.
    ///     </para>
    ///     <para>
    ///         <b>A type without conjoined tenancy answers empty</b>, as Marten's saga tenancy does: its table has no tenant
    ///         column, so every row belongs to whichever tenant owns the file. Under a database per tenant that is
    ///         <see cref="Weasel.Core.Migrations.DatabaseBase{T}.TenantIdsSnapshot" />.
    ///     </para>
    /// </remarks>
    public async Task<IReadOnlyList<string>> ListTenantIdsForAsync(Type documentType,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(documentType);

        var mapping = _options.Schema.MappingFor(documentType);
        if (mapping.TenancyStyle != TenancyStyle.Conjoined)
        {
            return [];
        }

        return await _options.ResiliencePipeline.ExecuteAsync<IReadOnlyList<string>>(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);

            var table = await existingTableAsync(connection, mapping, ct).ConfigureAwait(false);
            if (table is null)
            {
                return [];
            }

            await using var command = connection.CreateCommand();
            command.CommandText =
                $"select distinct {StorageConstants.TenantIdColumn} from {mapping.QuotedTableName} " +
                $"where {StorageConstants.TenantIdColumn} is not null order by {StorageConstants.TenantIdColumn}";
            command.CommandTimeout = _options.CommandTimeout;

            var tenants = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                tenants.Add(reader.GetString(0));
            }

            return tenants;
        }, token).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ListTenantIdsForAsync(Type, CancellationToken)" />
    public Task<IReadOnlyList<string>> ListTenantIdsForAsync<T>(CancellationToken token = default) where T : notnull
        => ListTenantIdsForAsync(typeof(T), token);

    private async Task<string?> existingTableAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        DocumentMapping mapping, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "select name from sqlite_master where type = 'table' and name = $name";
        command.CommandTimeout = _options.CommandTimeout;
        command.Parameters.AddWithValue("$name", mapping.TableName.Name);

        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
    }
}
