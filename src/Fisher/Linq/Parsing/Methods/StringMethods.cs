using System.Linq.Expressions;
using Fisher.Linq.Members;
using Fisher.Linq.SqlGeneration;
using Weasel.Core.SqlGeneration;

namespace Fisher.Linq.Parsing.Methods;

/// <summary>
///     Shared helpers for the string predicate parsers.
/// </summary>
/// <remarks>
///     <para>
///         <strong>These are built on <c>instr</c> and <c>substr</c>, not <c>LIKE</c>, and that is the
///         central SQLite decision in this file.</strong> Polecat translates
///         <c>Contains</c>/<c>StartsWith</c>/<c>EndsWith</c> to <c>LIKE</c> patterns. On SQLite that
///         would be wrong twice over, both verified against 3.51:
///     </para>
///     <list type="number">
///         <item>
///             <description>
///                 <c>LIKE</c> is case-<em>insensitive</em> for ASCII by default, while <c>=</c> is
///                 case-<em>sensitive</em>. A LIKE-based <c>Contains("frodo")</c> would match
///                 <c>"Frodo"</c> on the very same data where <c>== "frodo"</c> does not — an
///                 internally inconsistent query surface, and not what .NET's ordinal
///                 <see cref="string.Contains(string)" /> means.
///             </description>
///         </item>
///         <item>
///             <description>
///                 <c>_</c> and <c>%</c> are <c>LIKE</c> wildcards, so a literal needle containing
///                 either has to be escaped. Polecat's <c>[_]</c> bracket escaping is T-SQL-only;
///                 SQLite needs an <c>ESCAPE</c> clause. This is the same trap CLAUDE.md already
///                 records for the document cleaner's table matching. <c>instr</c> takes its needle
///                 literally and sidesteps it entirely.
///             </description>
///         </item>
///     </list>
///     <para>
///         An explicit <see cref="StringComparison" /> of <c>OrdinalIgnoreCase</c> is honoured by
///         lowering both sides — the needle client-side, the column with <c>lower()</c>.
///     </para>
/// </remarks>
internal static class StringMethods
{
    /// <summary>
    ///     Resolves the member a string method was called on, rejecting calls on anything that is not a
    ///     document member.
    /// </summary>
    internal static IQueryableMember MemberOf(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        // fisher#639: n.StartsWith("a") inside x.Names.Any(n => ...), on the element itself.
        if (expression.Object is ParameterExpression parameter
            && memberFactory.ResolveParameter(parameter) is { } element)
        {
            return element;
        }

        // fisher#666: x.Names[0].StartsWith("a"), on an element of an array or list.
        if (expression.Object is { } indexed && IndexedAccess.IsIndex(indexed))
        {
            return memberFactory.ResolveIndexed(indexed);
        }

        // fisher#804: a chain, x.Name.Trim().ToLower() or x.Name.ToLower().StartsWith("a"). The inner call is one
        // of the string transforms (lower, upper, trim), which renders as a function over its own receiver, so the
        // outer method applies to that rendering as it would to a bare member: lower(trim(locator)). Only the
        // transforms: any other inner call still has to be a predicate's whole operand.
        if (expression.Object is MethodCallExpression inner && IsTransform(inner)
            && MethodCallParserRegistry.FindParser(inner)?.Parse(memberFactory, inner) is SqlFunctionLocator function)
        {
            return new QueryableMember(function.FullLocator, typeof(string));
        }

        if (expression.Object is not MemberExpression member)
        {
            throw new BadLinqExpressionException(
                $"'{expression.Method.Name}' is only supported when called on a document member.");
        }

        return memberFactory.ResolveMember(member);
    }

    /// <summary>
    ///     <c>ToLower</c>, <c>ToUpper</c>, <c>Trim</c> and their variants with no arguments: the string methods that
    ///     return the receiver transformed, so another string method can be called on the result (fisher#804).
    /// </summary>
    private static bool IsTransform(MethodCallExpression call)
        => call.Method.DeclaringType == typeof(string)
           && call.Arguments.Count == 0
           && call.Method.Name is "ToLower" or "ToLowerInvariant" or "ToUpper" or "ToUpperInvariant" or "Trim"
               or "TrimStart" or "TrimEnd";

    /// <summary>
    ///     The needle, as a string. Null is rejected: SQL's three-valued logic would quietly drop every
    ///     row rather than throw the way the CLR method would.
    /// </summary>
    internal static string NeedleOf(MethodCallExpression expression, int index = 0)
    {
        var value = WhereClauseParser.ExtractValue(expression.Arguments[index]);

        return value as string
               ?? throw new BadLinqExpressionException(
                   $"'{expression.Method.Name}' requires a non-null string argument.");
    }

    /// <summary>
    ///     Whether an explicit <see cref="StringComparison" /> argument asks for case insensitivity.
    /// </summary>
    internal static bool IsCaseInsensitive(MethodCallExpression expression)
    {
        foreach (var argument in expression.Arguments)
        {
            if (argument.Type != typeof(StringComparison))
            {
                continue;
            }

            var comparison = (StringComparison)WhereClauseParser.ExtractValue(argument)!;
            return comparison is StringComparison.OrdinalIgnoreCase
                or StringComparison.CurrentCultureIgnoreCase
                or StringComparison.InvariantCultureIgnoreCase;
        }

        return false;
    }

    /// <summary>
    ///     Folds the locator and needle to lower case together, or leaves both alone.
    /// </summary>
    internal static (string Locator, string Needle) Fold(string locator, string needle, bool caseInsensitive)
        => caseInsensitive
            ? ($"lower({locator})", needle.ToLowerInvariant())
            : (locator, needle);
}

/// <summary>
///     <c>x.Name.Contains("value")</c> → <c>instr(locator, @p0) &gt; 0</c>.
/// </summary>
internal class StringContains : IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
        => expression.Method.Name == "Contains"
           && expression.Method.DeclaringType == typeof(string)
           && expression.Arguments.Count >= 1
           && expression.Arguments[0].Type == typeof(string);

    public ISqlFragment Parse(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        var member = StringMethods.MemberOf(memberFactory, expression);
        var (locator, needle) = StringMethods.Fold(member.RawLocator,
            StringMethods.NeedleOf(expression), StringMethods.IsCaseInsensitive(expression));

        return new InstrFilter(locator, needle, ">", 0);
    }
}

/// <summary>
///     <c>x.Name.StartsWith("value")</c> → <c>instr(locator, @p0) = 1</c>.
/// </summary>
/// <remarks>
///     An empty needle gives <c>instr = 1</c>, so <c>StartsWith("")</c> is true — which is what .NET
///     says too. Verified rather than assumed.
/// </remarks>
internal class StringStartsWith : IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
        => expression.Method.Name == "StartsWith"
           && expression.Method.DeclaringType == typeof(string)
           && expression.Arguments.Count >= 1
           && expression.Arguments[0].Type == typeof(string);

    public ISqlFragment Parse(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        var member = StringMethods.MemberOf(memberFactory, expression);
        var (locator, needle) = StringMethods.Fold(member.RawLocator,
            StringMethods.NeedleOf(expression), StringMethods.IsCaseInsensitive(expression));

        return new InstrFilter(locator, needle, "=", 1);
    }
}

/// <summary>
///     <c>x.Name.EndsWith("value")</c> → <c>substr(locator, -5) = @p0</c>.
/// </summary>
/// <remarks>
///     The offset is the needle's length negated, computed here rather than as <c>-length(?)</c> in
///     SQL — the needle is a constant at translation time, so this binds one parameter instead of two.
///     An empty needle is special-cased to <c>1=1</c>: <c>substr(x, 0)</c> returns the whole string, so
///     the generated form would say false where .NET's <c>EndsWith("")</c> says true.
/// </remarks>
internal class StringEndsWith : IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
        => expression.Method.Name == "EndsWith"
           && expression.Method.DeclaringType == typeof(string)
           && expression.Arguments.Count >= 1
           && expression.Arguments[0].Type == typeof(string);

    public ISqlFragment Parse(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        var member = StringMethods.MemberOf(memberFactory, expression);
        var (locator, needle) = StringMethods.Fold(member.RawLocator,
            StringMethods.NeedleOf(expression), StringMethods.IsCaseInsensitive(expression));

        if (needle.Length == 0)
        {
            return new WhereFragment("1=1");
        }

        return new ComparisonFilter($"substr({locator}, -{needle.Length})", "=", needle);
    }
}

/// <summary>
///     <c>x.Name.Equals("value")</c>, including the <see cref="StringComparison" /> overload.
/// </summary>
internal class StringEquals : IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
        => expression.Method.Name == "Equals"
           && expression.Method.DeclaringType == typeof(string)
           && expression.Object is MemberExpression or ParameterExpression
           && expression.Arguments.Count >= 1
           && expression.Arguments[0].Type == typeof(string);

    public ISqlFragment Parse(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        var member = StringMethods.MemberOf(memberFactory, expression);
        var (locator, needle) = StringMethods.Fold(member.RawLocator,
            StringMethods.NeedleOf(expression), StringMethods.IsCaseInsensitive(expression));

        return new ComparisonFilter(locator, "=", needle);
    }
}

/// <summary>
///     <c>string.IsNullOrEmpty(x.Name)</c> → <c>locator is null or locator = ''</c>.
/// </summary>
internal class StringIsNullOrEmpty : IMethodCallParser
{
    /// <summary>
    ///     Every character <see cref="char.IsWhiteSpace(char)" /> accepts, as a SQL expression.
    ///     <c>a_value_of_any_white_space_character_matches</c> walks all of <see cref="char" /> against it.
    /// </summary>
    private const string WhiteSpaceCharacters =
        "char(9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288)";

    public bool Matches(MethodCallExpression expression)
        => expression.Method.Name is "IsNullOrEmpty" or "IsNullOrWhiteSpace"
           && expression.Method.DeclaringType == typeof(string)
           && expression.Arguments.Count == 1;

    public ISqlFragment Parse(IMemberResolver memberFactory, MethodCallExpression expression)
    {
        if (expression.Arguments[0] is not MemberExpression memberExpression)
        {
            throw new BadLinqExpressionException(
                $"'{expression.Method.Name}' is only supported over a document member.");
        }

        var member = memberFactory.ResolveMember(memberExpression);

        // IsNullOrWhiteSpace additionally folds away surrounding whitespace. SQLite's one-argument trim()
        // strips spaces and nothing else, so a value holding only tabs or line breaks would count as
        // having content (fisher#484, marten#5759). The set is spelled out to mean what the method means.
        var locator = expression.Method.Name == "IsNullOrWhiteSpace"
            ? $"trim({member.RawLocator}, {WhiteSpaceCharacters})"
            : member.RawLocator;

        return new WhereFragment($"({locator} is null or {locator} = '')");
    }
}
