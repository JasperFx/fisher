using System.Reflection;
using Fisher.Events;
using JasperFx.Events;
using Weasel.Core;
using Weasel.Storage.Flattened;

namespace Fisher.Projections.Flattened;

/// <summary>
///     Removes a flat table's row when its event type arrives.
/// </summary>
internal sealed class EventDeleter<TEvent> : IFlatTableEventHandler
{
    private readonly FlatTableProjection _parent;
    private readonly MemberInfo[]? _primaryKeyMembers;

    private string? _sql;
    private IFlatTableParameterSetter? _primaryKeySetter;

    internal EventDeleter(FlatTableProjection parent, MemberInfo[]? primaryKeyMembers)
    {
        _parent = parent;
        _primaryKeyMembers = primaryKeyMembers;
    }

    public void Compile(EventGraph events)
    {
        _primaryKeySetter = _primaryKeyMembers is not null
            ? SqliteFlatTableValues.Setter<TEvent>(_primaryKeyMembers)
            : SqliteFlatTableValues.StreamSetter(events.StreamIdentity);

        _sql = FlatTableStatementBuilder.Delete(SqliteFlatTableDialect.Instance, _parent.Table);
    }

    public FlatTableSqlOperation CreateOperation(IEvent e)
        => new(
            _sql ?? throw new InvalidOperationException("This flat table deleter has not been compiled."),
            e,
            [_primaryKeySetter!],
            OperationRole.Deletion);
}
