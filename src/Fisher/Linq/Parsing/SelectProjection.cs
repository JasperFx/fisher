using System.Linq.Expressions;
using Fisher.Linq.Members;
using Fisher.Linq.SqlGeneration;

namespace Fisher.Linq.Parsing;

/// <summary>
///     A <c>Select</c> lambda, taken apart into the columns it needs and a factory that rebuilds the
///     result from them (fisher#23).
/// </summary>
/// <remarks>
///     <para>
///         This is what turns <c>Select(x =&gt; x.Name)</c> from "read every document and pick a
///         member" into "read one JSON scalar per row". Over a table of large documents that is the
///         whole cost of the query, and before this the expensive shape was the only one available —
///         Fisher refused the projection rather than answering it inefficiently, which is the right
///         refusal but leaves the caller nowhere to go.
///     </para>
///     <para>
///         The mechanism is a rewrite rather than an interpreter. Every document member reachable in
///         the lambda body is collected and replaced by an indexer into an <c>object?[]</c> of values
///         read from the row; the rewritten body is then compiled once. So the shape of the projection —
///         anonymous type, constructor, object initialiser, string concatenation, arithmetic — is
///         whatever C# already allowed, and none of it needs translating to SQL.
///     </para>
///     <para>
///         The consequence, and it is deliberate: <b>only the member accesses become columns.</b>
///         Everything around them runs in .NET, per row. <c>Select(x =&gt; x.First + " " + x.Last)</c>
///         reads two columns and concatenates client-side rather than emitting SQL concatenation.
///         That is the same answer Marten gives, and it keeps the surface honest — there is no set of
///         expressions that silently falls back to reading whole documents.
///     </para>
/// </remarks>
internal sealed class SelectProjection
{
    private readonly LambdaExpression _selector;
    private readonly IMemberResolver _members;

    private SelectProjection(LambdaExpression selector, IMemberResolver members, string[] locators,
        Type[] columnTypes, Func<object?[], object?> build, Type resultType, bool requiresFullTextJoin,
        bool isFaithful, string[] distinctKeys)
    {
        DistinctKeys = distinctKeys;
        _selector = selector;
        _members = members;
        Locators = locators;
        ColumnTypes = columnTypes;
        Build = build;
        ResultType = resultType;
        RequiresFullTextJoin = requiresFullTextJoin;
        IsFaithful = isFaithful;
    }

    /// <summary>
    ///     True when the columns ARE the values the caller sees — a member-for-member copy — so
    ///     <c>Distinct()</c> and identity ordering over the columns answer the caller's question
    ///     (fisher#590).
    /// </summary>
    public bool IsFaithful { get; }

    /// <summary>
    ///     The same projection with its integer arithmetic moved into the select list, when that makes
    ///     it faithful; null when something it computes cannot be translated (fisher#590).
    /// </summary>
    /// <remarks>
    ///     Only asked for by an operator that needs it. An ordinary projection keeps computing in .NET,
    ///     which is the boundary this class documents; the translation exists so that
    ///     <c>Select(x =&gt; x.Number % 3).Distinct()</c> can be answered rather than refused.
    /// </remarks>
    public SelectProjection? ComputedInSql()
    {
        if (IsFaithful)
        {
            return this;
        }

        var translated = Create(_selector, _members, translateArithmetic: true);
        return translated.IsFaithful ? translated : null;
    }

    /// <summary>The selector as the caller wrote it, for a refusal to name.</summary>
    public LambdaExpression Selector => _selector;

    /// <summary>The SQL locators to select, in order.</summary>
    public string[] Locators { get; }

    /// <summary>
    ///     What <c>Distinct()</c> deduplicates each column by, parallel to <see cref="Locators" />: the column
    ///     itself, except a decimal's <c>fi_decimal_key</c> (fisher#609), which compares by bytes where the
    ///     column's collation would call into .NET for every comparison.
    /// </summary>
    public string[] DistinctKeys { get; }

    /// <summary>The CLR type each column should be read as, parallel to <see cref="Locators" />.</summary>
    public Type[] ColumnTypes { get; }

    /// <summary>Rebuilds one result from one row's values.</summary>
    public Func<object?[], object?> Build { get; }

    public Type ResultType { get; }

    /// <summary>
    ///     True when the projection reads a value the FTS5 match COMPUTES — a snippet or a highlight —
    ///     which is what makes the query's full-text predicate a join rather than a sub-select
    ///     (fisher#220).
    /// </summary>
    public bool RequiresFullTextJoin { get; }

    public static SelectProjection For(LambdaExpression selector, IMemberResolver members)
        => Create(selector, members, translateArithmetic: false);

    private static SelectProjection Create(LambdaExpression selector, IMemberResolver members,
        bool translateArithmetic)
    {
        var collector = new MemberCollector(members, selector.Parameters[0], translateArithmetic);
        var body = collector.Visit(selector.Body)!;

        if (collector.Locators.Count == 0)
        {
            throw new BadLinqExpressionException(
                "A Select must project at least one document member. A projection of constants only "
                + "would read no columns, which is almost certainly not what was meant.");
        }

        var values = collector.Values;

        // Boxed to object? so one delegate type serves every projection shape; the provider casts
        // back to the result type it was asked for.
        var lambda = Expression.Lambda<Func<object?[], object?>>(
            Expression.Convert(body, typeof(object)), values);

        return new SelectProjection(
            selector,
            members,
            collector.Locators.ToArray(),
            collector.ColumnTypes.ToArray(),
            lambda.Compile(),
            selector.ReturnType,
            collector.RequiresFullTextJoin,
            ComputedColumns.IsFaithful(body, values),
            collector.DistinctKeys.ToArray());
    }

    /// <summary>
    ///     Replaces each document member access with a read from the row's value array, recording the
    ///     locator it needs.
    /// </summary>
    /// <remarks>
    ///     Members are deduplicated by locator, so <c>x =&gt; new { A = x.N, B = x.N * 2 }</c> selects
    ///     <c>n</c> once.
    /// </remarks>
    private sealed class MemberCollector : ExpressionVisitor
    {
        private readonly IMemberResolver _members;
        private readonly ParameterExpression _document;
        private readonly bool _translateArithmetic;
        private readonly Dictionary<string, int> _indexes = new();

        public MemberCollector(IMemberResolver members, ParameterExpression document, bool translateArithmetic)
        {
            _members = members;
            _document = document;
            _translateArithmetic = translateArithmetic;
        }

        /// <summary>
        ///     Integer arithmetic the select list can compute exactly as .NET would — fisher#590, and only
        ///     when <see cref="ComputedInSql" /> asked for it.
        /// </summary>
        public override Expression? Visit(Expression? node)
        {
            // fisher#800: an index into a document collection is refused when it is negative or read from the row,
            // as it is in a Where or an OrderBy. It used to be left to .NET over the selected collection.
            if (node is not null && Members.IndexedAccess.TryMatch(node, out _, out var index)
                && Members.IndexedAccess.RootOf(node) == _document)
            {
                Members.IndexedAccess.ValueOf(index, node);

                // Q6: the element is read from the database, as Marten and Polecat read it, so an index past the end
                // is the element type's default. It used to select the whole collection and index it in .NET, which
                // threw IndexOutOfRangeException.
                return CaptureMember(_members.ResolveIndexed(node), node.Type);
            }

            if (_translateArithmetic && node is not null
                && ComputedColumns.TryTranslate(node, Leaf, out var sql))
            {
                return Capture(sql, node.Type);
            }

            return base.Visit(node);
        }

        private string? Leaf(Expression node) => node switch
        {
            MemberExpression member when IsDocumentMember(member) => _members.ResolveMember(member).TypedLocator,
            ParameterExpression parameter when parameter == _document => _members.ResolveParameter(parameter)?.TypedLocator,
            _ => null
        };

        /// <summary>
        ///     The row itself, where the row is a value with a locator of its own: the element of a collection of
        ///     values that a <c>SelectMany</c> flattened, as in <c>SelectMany(x =&gt; x.Values).Select(v =&gt; v % 3)</c>.
        ///     A document parameter resolves to nothing and is left as it is.
        /// </summary>
        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node != _document || _members.ResolveParameter(node) is not { } element)
            {
                return base.VisitParameter(node);
            }

            var locator = DecimalPrecision.ColumnFor(element);

            if (!_indexes.TryGetValue(locator, out var index))
            {
                index = Locators.Count;
                _indexes[locator] = index;
                Locators.Add(locator);
                DistinctKeys.Add(DecimalPrecision.OrderingFor(element));
                ColumnTypes.Add(node.Type);
            }

            return Expression.Convert(Expression.ArrayIndex(Values, Expression.Constant(index)), node.Type);
        }

        private Expression Capture(string locator, Type type)
        {
            if (!_indexes.TryGetValue(locator, out var index))
            {
                index = Locators.Count;
                _indexes[locator] = index;
                Locators.Add(locator);
                DistinctKeys.Add(locator);
                ColumnTypes.Add(type);
            }

            return Expression.Convert(Expression.ArrayIndex(Values, Expression.Constant(index)), type);
        }

        public ParameterExpression Values { get; } = Expression.Parameter(typeof(object?[]), "values");

        public List<string> Locators { get; } = [];

        public List<Type> ColumnTypes { get; } = [];

        public List<string> DistinctKeys { get; } = [];

        /// <summary>Set when a snippet or highlight was projected -- fisher#220.</summary>
        public bool RequiresFullTextJoin { get; private set; }

        /// <summary>
        ///     <c>Snippet()</c> and <c>Highlight()</c>, which are columns without being members.
        /// </summary>
        /// <remarks>
        ///     <para>
        ///     They read a value the FTS5 match computes, so there is nothing on the document to
        ///     resolve them to -- they become a locator here the same way a member does, and the rest
        ///     of the projection machinery cannot tell the difference. That is the whole reason a
        ///     projected snippet costs so little: the rewrite already replaces arbitrary sub-expressions
        ///     with reads from the row's value array.
        ///     </para>
        ///     <para>
        ///     Marker text is captured at translation time, like every other argument the full-text
        ///     operators take. A marker that cannot be evaluated when the query is built is refused
        ///     rather than deferred.
        ///     </para>
        /// </remarks>
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType != typeof(FullTextSearchExtensions))
            {
                return base.VisitMethodCall(node);
            }

            var method = node.Method.Name;

            if (method is not ("Snippet" or "Highlight"))
            {
                throw new BadLinqExpressionException(
                    $"'{method}' filters rows and belongs in a Where, not in a Select -- it answers "
                    + "whether a document matched, which is not a value to project.");
            }

            var mapping = _members.Mapping
                          ?? throw new BadLinqExpressionException(
                              $"'{method}' can only be used against a document type.");

            var index = mapping.FullTextIndex
                        ?? throw new BadLinqExpressionException(
                            $"'{mapping.DocumentType.Name}' declares no full-text index, so there is "
                            + $"nothing for '{method}' to read.");

            var table = Weasel.Sqlite.SchemaUtils.QuoteName(
                Storage.FullText.FullTextSchema.TableNameFor(mapping).Name);

            var locator = method == "Snippet"
                ? SnippetLocator(node, table)
                : HighlightLocator(node, table, index, mapping.DocumentType.Name);

            RequiresFullTextJoin = true;

            if (!_indexes.TryGetValue(locator, out var slot))
            {
                slot = Locators.Count;
                _indexes[locator] = slot;
                Locators.Add(locator);
                DistinctKeys.Add(locator);
                ColumnTypes.Add(typeof(string));
            }

            return Expression.Convert(
                Expression.ArrayIndex(Values, Expression.Constant(slot)), node.Type);
        }

        private static string SnippetLocator(MethodCallExpression node, string table)
            => node.Arguments.Count == 1
                ? FullTextExtract.Snippet(table, FullTextExtract.BestColumn, "<b>", "</b>", "\u2026", 32)
                : FullTextExtract.Snippet(
                    table,
                    FullTextExtract.BestColumn,
                    Argument<string>(node, 1, "startMarker"),
                    Argument<string>(node, 2, "endMarker"),
                    Argument<string>(node, 3, "ellipsis"),
                    Argument<int>(node, 4, "maxTokens"));

        private static string HighlightLocator(MethodCallExpression node, string table,
            Storage.FullText.FullTextIndex index, string documentType)
        {
            var column = Argument<string>(node, 1, "column");
            var ordinal = Array.FindIndex(index.MemberNames,
                name => string.Equals(name, column, StringComparison.OrdinalIgnoreCase));

            if (ordinal < 0)
            {
                throw new BadLinqExpressionException(
                    $"'{column}' is not an indexed member of '{documentType}', so Highlight has no "
                    + $"column to read. The index covers: {string.Join(", ", index.MemberNames)}.");
            }

            return node.Arguments.Count == 2
                ? FullTextExtract.Highlight(table, ordinal, "<b>", "</b>")
                : FullTextExtract.Highlight(table, ordinal,
                    Argument<string>(node, 2, "startMarker"),
                    Argument<string>(node, 3, "endMarker"));
        }

        private static T Argument<T>(MethodCallExpression node, int position, string name)
        {
            var value = WhereClauseParser.ExtractValue(node.Arguments[position]);

            return value is T typed
                ? typed
                : throw new BadLinqExpressionException(
                    $"'{node.Method.Name}' requires a '{name}' that can be evaluated when the query "
                    + "is built.");
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            // fisher#800: a collection member's Count is the length of the stored array. It used to resolve as a
            // member called count inside the array, which is not there, so it read back as 0.
            if (node is { Member.Name: "Count", Expression: MemberExpression collection }
                && node.Type == typeof(int) && IsCollection(collection.Type) && IsDocumentMember(collection))
            {
                return CollectionLength(collection);
            }

            if (!IsDocumentMember(node))
            {
                return base.VisitMember(node);
            }

            return CaptureMember(_members.ResolveMember(node), node.Type);
        }

        private Expression CaptureMember(IQueryableMember member, Type type)
        {
            // fisher#609: a decimal is read as the number written, not as json_extract's REAL, and its
            // column is collated so a Distinct or an OrderBy over it compares it as a decimal.
            var locator = DecimalPrecision.ColumnFor(member);

            if (!_indexes.TryGetValue(locator, out var index))
            {
                index = Locators.Count;
                _indexes[locator] = index;
                Locators.Add(locator);
                DistinctKeys.Add(DecimalPrecision.OrderingFor(member));
                ColumnTypes.Add(type);
            }

            // The value arrives already converted to the member's CLR type by the provider, so this is
            // an unbox rather than a coercion.
            return Expression.Convert(
                Expression.ArrayIndex(Values, Expression.Constant(index)), type);
        }

        /// <summary>fisher#800: an array member's Length, as a collection's Count.</summary>
        protected override Expression VisitUnary(UnaryExpression node)
        {
            if (node is { NodeType: ExpressionType.ArrayLength, Operand: MemberExpression collection }
                && IsDocumentMember(collection))
            {
                return CollectionLength(collection);
            }

            return base.VisitUnary(node);
        }

        // How many entries the stored array (or a dictionary's object) holds, and 0 for an absent or null one, which is
        // how the document reads back
        private Expression CollectionLength(MemberExpression collection)
            => Capture($"(select count(*) from json_each({_members.ResolveMember(collection).RawLocator}))", typeof(int));

        private static bool IsCollection(Type type)
            => type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type);

        /// <summary>
        ///     Whether this member chain is rooted at the document parameter — as opposed to a captured
        ///     local, a static, or a member of something the caller closed over.
        /// </summary>
        /// <remarks>
        ///     A member of a union case is read through a cast of the union's Value (fisher#466), and a member of an
        ///     element through its index (Q6: <c>x.Items[7].Name</c> is a path the database reads, null past the end).
        /// </remarks>
        private bool IsDocumentMember(MemberExpression node) => Members.IndexedAccess.RootOf(node) == _document;
    }
}
