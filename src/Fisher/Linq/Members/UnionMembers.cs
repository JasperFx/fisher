using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using JasperFx.Events;

namespace Fisher.Linq.Members;

/// <summary>
///     Recognises the expression-tree shapes a query over a C# 15 union member takes (fisher#466).
/// </summary>
/// <remarks>
///     <para>
///         C# refuses a union pattern inside an expression tree (<c>x.Payment is Card</c> is CS8122), so
///         the shapes a LINQ query can actually contain all go through the union's <c>Value</c>:
///     </para>
///     <list type="bullet">
///         <item><c>x.Payment.Value is Card</c>: a <see cref="TypeBinaryExpression" /> over <c>Value</c>, the type test.</item>
///         <item><c>((Card)x.Payment.Value).Last4</c>: a member read through a <c>Convert</c> of <c>Value</c>, case access.</item>
///         <item><c>(int)x.Payment.Value</c>: a primitive case read through the same <c>Convert</c>.</item>
///         <item><c>x.Payment.Value == null</c>: the default union, which System.Text.Json writes as <c>null</c>.</item>
///     </list>
///     <para>
///         Before .NET 11 no type is a union (<see cref="UnionTypes.IsUnion" /> is false), so none of
///         these shapes ever matches and nothing here needs an <c>#if</c>.
///     </para>
/// </remarks>
internal static class UnionMemberAccess
{
    /// <summary>Whether <paramref name="type" />, or the type a <see cref="Nullable{T}" /> wraps, is a union.</summary>
    internal static bool IsUnionTyped(Type type) => (Nullable.GetUnderlyingType(type) ?? type).IsUnion();

    /// <summary>
    ///     <c>x.Payment.Value</c>: the <c>Value</c> property of a union-typed member, with the union
    ///     member it reads.
    /// </summary>
    internal static bool TryMatchValueAccess(Expression expression,
        [NotNullWhen(true)] out MemberExpression? unionMember)
    {
        unionMember = null;

        if (expression is MemberExpression { Member.Name: "Value", Expression: MemberExpression owner }
            && owner.Type.IsUnion())
        {
            unionMember = owner;
            return true;
        }

        return false;
    }

    /// <summary>
    ///     <c>(Card)x.Payment.Value</c>, or <c>(x.Payment.Value as Card)</c>: a conversion of a union's <c>Value</c> to
    ///     one of its cases.
    /// </summary>
    /// <remarks>
    ///     fisher#814 (jasperfx#1529): the <c>as</c> form reads a case member exactly as the cast does, matching only
    ///     rows holding that case. It used to fall through to a plain member path that matched nothing at all. An
    ///     <c>as</c> to a nullable primitive names its underlying case.
    /// </remarks>
    internal static bool TryMatchCaseConversion(Expression expression,
        [NotNullWhen(true)] out MemberExpression? unionMember, [NotNullWhen(true)] out Type? caseType)
    {
        unionMember = null;
        caseType = null;

        if (expression is UnaryExpression
            {
                NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs
            } convert
            && TryMatchValueAccess(convert.Operand, out unionMember))
        {
            caseType = convert.NodeType == ExpressionType.TypeAs
                ? Nullable.GetUnderlyingType(convert.Type) ?? convert.Type
                : convert.Type;
            return true;
        }

        return false;
    }

    /// <summary>
    ///     The expression a member access is read from, stepping through a case conversion to the union
    ///     member behind it, so a "is this rooted at the document" walk reaches the parameter.
    /// </summary>
    internal static Expression? ParentOf(MemberExpression member)
        => TryMatchCaseConversion(member.Expression!, out var unionMember, out _)
            ? unionMember
            : member.Expression;

    internal static string RefuseBareValue(MemberExpression unionMember)
        => $"Cannot translate '{unionMember}.Value' on its own: '{unionMember.Member.Name}' is a union "
           + $"({unionMember.Type.Name}), stored as its bare active case with no discriminator, so its "
           + "Value has no single SQL type. Test the case with "
           + $"'{unionMember}.Value is <Case>', read a case with '((<Case>){unionMember}.Value).Member' "
           + $"or '(<Case>){unionMember}.Value', or test for the default union with '{unionMember}.Value == null'.";

    internal static string RefuseWholeUnion(string memberName, Type unionType)
        => $"Cannot translate the union member '{memberName}' ({unionType.Name}) as a value: it is stored as "
           + "its bare active case, which has no single SQL type to compare, order, index or select. "
           + $"Test the case with '.{memberName}.Value is <Case>' or read a member of one case with "
           + $"'((<Case>)x.{memberName}.Value).Member'. Loading the whole document reads the union as usual.";
}
