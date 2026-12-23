using Weasel.Core;
using Weasel.Core.SqlGeneration;

namespace Fisher.Linq.SqlGeneration;

/// <summary>
///     A fragment that knows how to negate itself (fisher#608). Since fisher#803 the negation keeps SQL's
///     three-valued answer.
/// </summary>
internal interface INegatableFragment
{
    ISqlFragment Negate();
}

/// <summary>
///     Negates a parsed predicate the way C# would evaluate <c>!(…)</c> over the same document (fisher#608).
/// </summary>
/// <remarks>
///     <para>
///         C# compares a null member as false — <c>x.N &gt; 3</c> is false when <c>x.N</c> is null — so
///         <c>!(x.N &gt; 3)</c> is true. SQL compares it as NULL, and <c>not (NULL)</c> is NULL, which a
///         WHERE drops. A plain <c>not (…)</c> therefore loses every null row under a negation.
///     </para>
///     <para>
///         A comparison against a member negates itself null-safe (<see cref="ComparisonFilter" />,
///         <see cref="WhereInFilter" />, <see cref="ModuloFilter" />). A compound is negated by De Morgan,
///         so each leaf decides for itself. Anything else, including a string method whose C# call would
///         throw on a null receiver, keeps SQL's <c>not (…)</c>.
///     </para>
/// </remarks>
internal static class SqlNegation
{
    public static ISqlFragment Negate(ISqlFragment fragment) => fragment switch
    {
        INegatableFragment negatable => negatable.Negate(),
        CompoundWhereFragment compound => new CompoundWhereFragment(
            compound.Separator.Trim() == "and" ? "or" : "and",
            Negate(compound.Children.Left), Negate(compound.Children.Right)),
        NotFragment not => not.Inner,
        _ => new NotFragment(fragment)
    };

    /// <summary>
    ///     Renders <c>left op right</c>, negated as <c>not (…)</c>, with SQL's three-valued answer for a null
    ///     operand (fisher#803): a comparison with a null member is unknown, so the row is not returned, whether
    ///     the comparison is <c>!=</c> or under a negation. This is Marten's and Polecat's semantics
    ///     (marten#6391). Fisher 2.0 to 2.3 answered as C# does (fisher#608), keeping null rows under <c>!=</c> and
    ///     a negation; write <c>x.N == null || x.N != 3</c> for that answer.
    /// </summary>
    public static void ApplyNullSafe(ICommandBuilder builder, Action<ICommandBuilder> left, string op,
        bool negated, Action<ICommandBuilder> right)
    {
        if (negated)
        {
            builder.Append("not (");
        }

        left(builder);
        builder.Append($" {op} ");
        right(builder);

        if (negated)
        {
            builder.Append(')');
        }
    }
}
