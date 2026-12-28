using System.Linq.Expressions;
using System.Reflection;

namespace Fisher.Linq.Parsing;

/// <summary>
///     A grouping key of several document members, <c>GroupBy(x =&gt; new { x.Color, x.Name })</c> (fisher#804).
/// </summary>
/// <remarks>
///     <para>
///         The rows group by every member (<c>group by color, name</c>), <c>g.Key.Color</c> reads that member's
///         column, and a bare <c>g.Key</c> is rebuilt from all of them with the key's own constructor, so it can be
///         projected whole. Marten and Polecat translate the same shape.
///     </para>
///     <para>
///         An anonymous type, an object initializer or a value tuple, each member a document member. A computed
///         member is refused, as a computed single key is.
///     </para>
/// </remarks>
internal sealed class CompositeGroupKey
{
    /// <summary>One member of the key.</summary>
    /// <param name="GroupBy">What the rows group by.</param>
    /// <param name="ReadBack">What <c>g.Key.Member</c> selects: the same, or a decimal's exact text (fisher#609).</param>
    /// <param name="IsExactDecimal">Whether <paramref name="ReadBack" /> is that exact text.</param>
    internal sealed record Component(string GroupBy, string ReadBack, bool IsExactDecimal);

    private readonly Expression _body;
    private readonly (MemberInfo Member, Component Component)[] _components;

    private CompositeGroupKey(Expression body, (MemberInfo, Component)[] components)
    {
        _body = body;
        _components = components;
        GroupBy = string.Join(", ", components.Select(x => x.Item2.GroupBy));
    }

    /// <summary>The <c>GROUP BY</c> list.</summary>
    public string GroupBy { get; }

    /// <summary>
    ///     A composite key when <paramref name="keySelector" /> builds one, else false so the caller treats it as a
    ///     single key.
    /// </summary>
    public static bool TryCreate(LambdaExpression keySelector, Func<LambdaExpression, Expression, Component> resolve,
        out CompositeGroupKey key)
    {
        key = null!;
        var body = keySelector.Body;

        var members = new List<(MemberInfo Member, Expression Value)>();

        switch (body)
        {
            case NewExpression { Members: { Count: > 0 } named } @new:
                for (var i = 0; i < named.Count; i++)
                {
                    members.Add((named[i], @new.Arguments[i]));
                }

                break;

            case NewExpression @new when IsValueTuple(@new.Type) && @new.Arguments.Count is > 0 and < 8:
                // g.Key.Item1 reads the field ValueTuple names for the first argument.
                for (var i = 0; i < @new.Arguments.Count; i++)
                {
                    members.Add((new TupleItem(@new.Type, $"Item{i + 1}"), @new.Arguments[i]));
                }

                break;

            case MemberInitExpression { NewExpression.Arguments.Count: 0 } init
                when init.Bindings.All(x => x is MemberAssignment) && init.Bindings.Count > 0:
                members.AddRange(init.Bindings.Cast<MemberAssignment>().Select(x => (x.Member, x.Expression)));
                break;

            default:
                return false;
        }

        key = new CompositeGroupKey(body,
            members.Select(x => (x.Member, resolve(keySelector, x.Value))).ToArray());
        return true;
    }

    /// <summary>The component <c>g.Key.<paramref name="member" /></c> reads.</summary>
    public bool TryFind(MemberInfo member, out Component component)
    {
        foreach (var (candidate, value) in _components)
        {
            if (candidate == member || (candidate.Name == member.Name && candidate.DeclaringType == member.DeclaringType)
                                    || (candidate is MethodInfo getter && member is PropertyInfo property
                                                                       && property.GetMethod == getter))
            {
                component = value;
                return true;
            }
        }

        component = null!;
        return false;
    }

    /// <summary>
    ///     A bare <c>g.Key</c> in a projection: the key's own construction, each member read from the column
    ///     <paramref name="capture" /> selects for it.
    /// </summary>
    public Expression Rebuild(Func<Component, Type, Expression> capture)
    {
        switch (_body)
        {
            case NewExpression @new:
                return @new.Update(@new.Arguments.Select((argument, i) => capture(_components[i].Component, argument.Type)));

            case MemberInitExpression init:
                return init.Update(init.NewExpression, init.Bindings.Cast<MemberAssignment>().Select((binding, i) =>
                    (MemberBinding)binding.Update(capture(_components[i].Component, binding.Expression.Type))));

            default:
                throw new InvalidOperationException("A composite key is a new or an object initializer.");
        }
    }

    /// <summary>
    ///     Stands for a value tuple's <c>ItemN</c> field by name and declaring type, which is all
    ///     <see cref="TryFind" /> compares, so the field is never looked up by reflection.
    /// </summary>
    private sealed class TupleItem(Type declaringType, string name) : MemberInfo
    {
        public override Type DeclaringType => declaringType;
        public override MemberTypes MemberType => MemberTypes.Field;
        public override string Name => name;
        public override Type? ReflectedType => declaringType;
        public override object[] GetCustomAttributes(bool inherit) => [];
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => [];
        public override bool IsDefined(Type attributeType, bool inherit) => false;
    }

    private static bool IsValueTuple(Type type)
        => type.IsGenericType && type.FullName!.StartsWith("System.ValueTuple`", StringComparison.Ordinal);
}
