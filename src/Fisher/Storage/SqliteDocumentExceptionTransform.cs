using System.Text.RegularExpressions;
using JasperFx;
using Microsoft.Data.Sqlite;
using Weasel.Storage;

namespace Fisher.Storage;

/// <summary>
///     Translates a primary-key violation on a document table into
///     <see cref="DocumentAlreadyExistsException" /> (fisher#751), the exception Marten and Polecat throw when
///     <c>Insert()</c> meets a row that already holds the id.
/// </summary>
/// <remarks>
///     <para>
///         Plugged into the <see cref="DocumentStorageDescriptor{TDoc,TId}" /> through Weasel's
///         <see cref="IOperationExceptionTransform" /> seam, so every path that runs the shared closed-shape
///         operations through <c>OperationBatchExecutor.TryTransform</c> gets it: the session's batch, the
///         projection batch and <c>BulkInsertAsync</c> in <c>InsertsOnly</c> mode, which queues
///         <c>Insert()</c>s.
///     </para>
///     <para>
///         <b>Only the primary key, which is narrower than Marten.</b> Marten maps every unique violation on
///         the document table, a user's unique index included. Fisher has always surfaced a duplicated unique
///         field as SQLite's own exception, and that is unchanged: the match is the extended result code
///         <c>SQLITE_CONSTRAINT_PRIMARYKEY</c> (1555), not the bare <c>SQLITE_CONSTRAINT</c> (19) that every
///         constraint shares, and a unique index reports <c>SQLITE_CONSTRAINT_UNIQUE</c> (2067).
///     </para>
///     <para>
///         <b>Only an insert can raise it,</b> although the seam is handed to all four write operations: the
///         upsert and the overwrite resolve a primary-key conflict with their <c>on conflict</c> clause, and the
///         update never writes the id. The table is checked as well, by name in SQLite's message
///         (<c>UNIQUE constraint failed: fi_doc_x.id</c>, or <c>fi_doc_x.tenant_id, fi_doc_x.id</c> under
///         conjoined tenancy), so a key violated on some other table by the same statement is not claimed.
///     </para>
///     <para>
///         The provider's exception is kept as the inner exception, so the constraint SQLite named is still
///         there for whoever needs it.
///     </para>
/// </remarks>
internal sealed class SqliteDocumentExceptionTransform: IOperationExceptionTransform
{
    /// <summary>SQLITE_CONSTRAINT_PRIMARYKEY, extended result code 1555.</summary>
    internal const int SqliteConstraintPrimaryKey = 1555;

    private readonly Regex _primaryKeyColumn;

    public SqliteDocumentExceptionTransform(string tableName)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        TableName = tableName;

        // The id column of this table and no other: "fi_doc_x.id" must not match "fi_doc_xy.id" or
        // "other_fi_doc_x.id".
        _primaryKeyColumn = new Regex($@"(?<![\w$]){Regex.Escape(tableName)}\.id\b",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    /// <summary>The unqualified document table name, as SQLite's constraint message spells it.</summary>
    public string TableName { get; }

    public bool TryTransform(Exception original, string tableName, Type documentType, object id,
        out Exception? transformed)
    {
        var sqlite = original as SqliteException ?? original.InnerException as SqliteException;

        if (sqlite is { SqliteExtendedErrorCode: SqliteConstraintPrimaryKey }
            && _primaryKeyColumn.IsMatch(sqlite.Message))
        {
            transformed = new DocumentAlreadyExistsException(original, documentType, id);
            return true;
        }

        transformed = null;
        return false;
    }
}
