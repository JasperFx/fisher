using System.Data.Common;
using System.Runtime.ExceptionServices;
using Weasel.Core.Migrations;

namespace Fisher.Storage;

/// <summary>
///     The logger a first-use apply hands Weasel: the database's own logger, except that a failed
///     statement always throws (fisher#758).
/// </summary>
/// <remarks>
///     <para>
///         Weasel.Sqlite's migrator rethrows a failed statement only when the logger is a
///         <see cref="DefaultMigrationLogger" />. Any other logger gets <c>OnFailure</c>, and outside a table
///         rebuild the migration carries on when that returns. That is Weasel's contract for an explicit
///         apply, and a logger written to collect failures relies on it. On first use it is wrong: the
///         caller goes on to record the object as ensured (the document-table cache,
///         <c>_eventStorageEnsured</c>, the Hi-Lo sequence's <c>_tableEnsured</c>), so a swallowed
///         <c>CREATE</c> turned into <c>no such table</c> on every later use, with the real error gone.
///     </para>
///     <para>
///         <b>Fatal rather than re-checked afterwards.</b> Re-reading the schema after the apply would catch the
///         same failures at the cost of a second introspection, and would still have to invent an error,
///         where this one rethrows the statement's own exception with its original stack trace. The logger
///         still sees the failure first, so an application that records failures records this one too.
///     </para>
///     <para>
///         A <see cref="DefaultMigrationLogger" /> is passed through untouched: Weasel already rethrows for it,
///         and wrapping it would hide the type Weasel checks for.
///     </para>
/// </remarks>
internal sealed class FirstUseMigrationLogger : IMigrationLogger
{
    private readonly IMigrationLogger _inner;

    private FirstUseMigrationLogger(IMigrationLogger inner) => _inner = inner;

    /// <summary>
    ///     The logger a first-use apply should use in place of <paramref name="logger" />.
    /// </summary>
    public static IMigrationLogger For(IMigrationLogger logger)
        => logger is DefaultMigrationLogger or FirstUseMigrationLogger ? logger : new FirstUseMigrationLogger(logger);

    public void SchemaChange(string sql) => _inner.SchemaChange(sql);

    public void OnFailure(DbCommand command, Exception ex)
    {
        _inner.OnFailure(command, ex);

        ExceptionDispatchInfo.Throw(ex);
    }

    public void DestructiveChange(string description) => _inner.DestructiveChange(description);

    public void WithheldDrop(string description) => _inner.WithheldDrop(description);
}
