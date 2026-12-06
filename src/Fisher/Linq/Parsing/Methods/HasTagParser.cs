using System.Linq.Expressions;
using Fisher.Events.Storage;
using Fisher.Linq.Members;
using Weasel.Core;
using Weasel.Core.SqlGeneration;

namespace Fisher.Linq.Parsing.Methods;

/// <summary>
///     <c>e.HasTag(value)</c> → <c>seq_id in (select seq_id from fi_event_tag_&lt;suffix&gt; where value = ?)</c>
///     (fisher#716).
/// </summary>
/// <remarks>
///     <para>
///         The same term <c>QueryByTagsAsync</c> renders for one condition, so the two spellings cannot disagree
///         about what "carries this tag" means, and the tag table's <c>(value, seq_id)</c> primary key serves it.
///         A sub-select rather than a join, for the reason the tag queries give: an event carrying two matching
///         tags must come back once.
///     </para>
///     <para>
///         No tenant term. <c>seq_id</c> is unique across tenants in one file, and the outer event query is
///         already scoped to the session's tenant.
///     </para>
///     <para>
///         Only an event query reaches a tag table, so a <c>HasTag</c> anywhere else is refused by name rather
///         than translated against a document.
///     </para>
/// </remarks>
internal sealed class HasTagParser : IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
        => expression.Method.DeclaringType == typeof(LinqExtensions)
           && expression.Method.Name == nameof(LinqExtensions.HasTag);

    public ISqlFragment Parse(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        if (memberFactory is not EventMemberFactory events)
        {
            throw new BadLinqExpressionException(
                "IEvent.HasTag<TTag>() can only be used in an event query: session.Events.QueryEventsAsync(...), "
                + "AssignTagWhere(...) or IReadOnlyEventStore.QueryRawEvents().");
        }

        var graph = events.Graph;
        var tagType = expression.Method.GetGenericArguments()[0];

        var registration = graph.FindTagType(tagType)
                           ?? throw new InvalidOperationException(
                               $"Tag type '{tagType.Name}' is not registered on this event store. Call "
                               + $"RegisterTagType<{tagType.Name}>() before querying by it.");

        var value = WhereClauseParser.ExtractValue(expression.Arguments[1])
                    ?? throw new ArgumentException("HasTag() requires a non-null tag value.", nameof(expression));

        return new HasTagFilter(graph.TagTableName(registration),
            EventTagWriter.ToDatabaseValue(registration.ExtractValue(value)));
    }

    private sealed class HasTagFilter(string tagTable, object value) : ISqlFragment
    {
        public void Apply(ICommandBuilder builder)
        {
            builder.Append("seq_id in (select seq_id from ");
            builder.Append(tagTable);
            builder.Append(" where value = ");
            builder.AppendParameter(value);
            builder.Append(')');
        }
    }
}
