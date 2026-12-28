using System.Linq.Expressions;
using System.Reflection;
using Fisher.Events;
using JasperFx.Events;
using Weasel.Core;
using Weasel.Sqlite.Tables;
using Weasel.Storage.Flattened;

namespace Fisher.Projections.Flattened;


/// <summary>
///     The column mappings for one event type, compiled into a single SQLite upsert by Weasel's shared
///     <see cref="FlatTableStatementBuilder" /> through <see cref="SqliteFlatTableDialect" /> (fisher#811).
/// </summary>
/// <remarks>
///     <para>
///         <strong>One <c>insert … on conflict … do update</c>, where Polecat emits a <c>MERGE</c> and
///         Marten generates a per-event upsert function.</strong> SQLite has had upsert syntax since
///         3.24, so the matched and not-matched branches are two clauses of one statement rather than
///         two statements — and because it is one statement, a parameter appearing in both branches is
///         bound once by name instead of being duplicated.
///     </para>
///     <para>
///         Columns are added to the table definition as they are mapped, so the table's shape is
///         whatever the mappings collectively named. A column mapped twice — by two event types, or
///         once by name and once derived from a member — resolves to the single existing column rather
///         than producing duplicate DDL.
///     </para>
/// </remarks>
public class StatementMap<TEvent> : IFlatTableEventHandler
{
    private readonly FlatTableProjection _parent;
    private readonly List<IColumnMap> _columnMaps = [];

    // One per map whose RequiresInput is true, in declaration order, which is the order the shared builder numbers
    // their parameters in (@p1..@pN; @p0 is the key).
    private readonly List<IFlatTableParameterSetter> _memberSetters = [];
    private readonly IFlatTableParameterSetter? _explicitKeySetter;
    private string? _sql;
    private IFlatTableParameterSetter[]? _setters;

    internal StatementMap(FlatTableProjection parent, MemberInfo[]? primaryKeyMembers)
    {
        _parent = parent;

        if (primaryKeyMembers is not null)
        {
            _explicitKeySetter = SqliteFlatTableValues.Setter<TEvent>(primaryKeyMembers);
        }
    }

    /// <summary>Write the member's value to a column, named after the member unless one is given.</summary>
    public Table.ColumnExpression Map<TValue>(Expression<Func<TEvent, TValue>> member, string? columnName = null)
        => add(new MemberMap(columnName ?? defaultColumnName(member), typeof(TValue)),
            SqliteFlatTableValues.Setter(member));

    /// <summary>Add the member's value to the column; a new row starts at the value itself.</summary>
    public Table.ColumnExpression Increment<TValue>(Expression<Func<TEvent, TValue>> member,
        string? columnName = null)
        => add(new IncrementMemberMap(columnName ?? defaultColumnName(member), typeof(TValue)),
            SqliteFlatTableValues.Setter(member));

    /// <summary>Subtract the member's value from the column; a new row starts at its negation.</summary>
    public Table.ColumnExpression Decrement<TValue>(Expression<Func<TEvent, TValue>> member,
        string? columnName = null)
        => add(new DecrementMemberMap(columnName ?? defaultColumnName(member), typeof(TValue)),
            SqliteFlatTableValues.Setter(member));

    /// <summary>Add one to the column; a new row starts at one.</summary>
    public Table.ColumnExpression Increment(string columnName) => add(new IncrementMap(columnName));

    /// <summary>Subtract one from the column; a new row starts at zero.</summary>
    public Table.ColumnExpression Decrement(string columnName) => add(new DecrementMap(columnName));

    /// <summary>Set the column to a fixed string.</summary>
    public Table.ColumnExpression SetValue(string columnName, string value)
        => add(new SetStringValueMap(columnName, value));

    /// <summary>Set the column to a fixed number.</summary>
    public Table.ColumnExpression SetValue(string columnName, int value) => add(new SetIntValueMap(columnName, value));

    void IFlatTableEventHandler.Compile(EventGraph events)
    {
        // With no explicit primary key source the row is keyed on the stream, which is the ordinary case and the
        // only one the compliance suite exercises.
        var keySetter = _explicitKeySetter ?? SqliteFlatTableValues.StreamSetter(events.StreamIdentity);

        _sql = FlatTableStatementBuilder.Upsert(SqliteFlatTableDialect.Instance, _parent.Table, typeof(TEvent),
            _columnMaps).Sql;
        _setters = [keySetter, .. _memberSetters];
    }

    FlatTableSqlOperation IFlatTableEventHandler.CreateOperation(IEvent e)
        => new(
            _sql ?? throw new InvalidOperationException("This flat table mapping has not been compiled."),
            e,
            _setters!,
            OperationRole.Upsert);

    private Table.ColumnExpression add(IColumnMap map, IFlatTableParameterSetter? setter = null)
    {
        _columnMaps.Add(map);

        if (setter is not null)
        {
            _memberSetters.Add(setter);
        }

        // Matched case-insensitively, so two mappings naming "Amount" and "amount" are one column rather than
        // duplicate DDL, and declared with Fisher's SQLite type map.
        var table = _parent.Table;
        var column = FlatTableStatementBuilder.ResolveColumn(table, map, SqliteFlatTableValues.ColumnType);
        return new Table.ColumnExpression(table, (TableColumn)column);
    }

    // The innermost member's name alone, snake-cased: x => x.Shipping.City maps to "city", as it always has. Weasel's
    // FlatTableMembers.DefaultColumnName joins the whole path ("shipping_city"), which would move an existing
    // projection's data to a new column, so it is deliberately not used here (Polecat made the same call).
    private static string defaultColumnName<TValue>(Expression<Func<TEvent, TValue>> member)
        => FlatTableMembers.SnakeCase(FlatTableMembers.MemberOf(member).Name);
}
