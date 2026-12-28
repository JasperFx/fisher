using Weasel.Core;
using Weasel.Sqlite;
using Weasel.Storage.Flattened;

namespace Fisher.Projections.Flattened;

/// <summary>
///     SQLite's half of the shared flat-table statement builder (<see cref="FlatTableStatementBuilder" />,
///     fisher#811): the three decisions <see cref="IFlatTableSqlDialect" /> leaves to a provider.
/// </summary>
/// <remarks>
///     <para>
///         <strong>One <c>insert … on conflict … do update</c>, where Polecat emits a <c>MERGE</c> and Marten
///         generates a per-event upsert function.</strong> SQLite has had upsert syntax since 3.24, so the matched
///         and not-matched branches are two clauses of one statement rather than two statements, and a parameter
///         appearing in both branches is bound once by name instead of being duplicated.
///     </para>
///     <para>
///         <strong>The update branch names the existing value with a bare quoted column.</strong> Inside SQLite's
///         <c>DO UPDATE</c>, <c>"balance"</c> is the row's current value and <c>excluded."balance"</c> the value the
///         insert would have written, so an <c>Increment</c> written against <c>excluded</c> would be a
///         self-assignment, silently.
///     </para>
///     <para>
///         SQLite has no schemas: a logical schema is folded into the table name (<c>FisherTableNaming</c>), so a
///         table is referenced by its bare quoted name.
///     </para>
/// </remarks>
internal sealed class SqliteFlatTableDialect : InlineFlatTableSqlDialect
{
    public static readonly SqliteFlatTableDialect Instance = new();

    private SqliteFlatTableDialect()
    {
    }

    public override string QuoteIdentifier(string name) => SchemaUtils.QuoteName(name);

    public override string TableReference(DbObjectName table) => QuoteIdentifier(table.Name);

    public override string ExistingRowReference(DbObjectName table, string columnName) => QuoteIdentifier(columnName);

    // No "do nothing" branch: a Project<T> with only SetValue mappings still has assignments, because the primary
    // key alone never appears on the left of the update.
    protected override FlatTableUpsert WriteUpsert(FlatTableUpsertRequest request, FlatTableUpsertClauses clauses)
        => FlatTableUpsert.Statement($"""
                                      insert into {TableReference(request.Identifier)} ({clauses.InsertColumnList})
                                      values ({clauses.InsertValueList})
                                      on conflict ({clauses.QuotedPrimaryKey}) do update set {clauses.UpdateAssignmentList};
                                      """);
}
