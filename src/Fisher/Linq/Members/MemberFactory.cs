using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fisher.Linq.SqlGeneration;
using Fisher.Serialization;
using Fisher.Storage;
using Weasel.Core;
using Weasel.Core.SqlGeneration;
using Weasel.Storage;

namespace Fisher.Linq.Members;

/// <summary>
///     Resolves C# member expressions to the SQL locators Fisher queries documents through.
/// </summary>
/// <remarks>
///     <para>
///         The SQLite counterpart of Polecat's <c>MemberFactory</c>, and markedly smaller. Everything
///         Polecat needs for <c>CAST</c>/<c>RETURNING</c> selection — <c>SqlTypeMap</c>,
///         <c>BuildTypedLocator</c>, <c>SupportsReturning</c>, the native-json-type switch — has no
///         analogue here, because <c>json_extract</c> returns a JSON number as INTEGER or REAL and a
///         JSON string as TEXT without being asked. Index-aware locator rewriting <em>is</em> present,
///         as the one line of <see cref="ResolveMember(MemberInfo[])" /> that swaps in a
///         <see cref="DuplicatedMember" />.
///     </para>
///     <para>
///         The JSON path must be built with the <em>serializer's</em> naming policy, not the CLR member
///         name. Fisher defaults to camelCase (see <see cref="Serializer.DefaultOptions" />), so a
///         <c>Name</c> property lives at <c>$.name</c> and a path built from the member name alone
///         would match nothing.
///     </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
    Justification = "Class-level: reflects over document property/field members to resolve JSON paths. Document types and their property graph are preserved at the LINQ registration boundary on the caller side, per the AOT publishing guide.")]
internal class MemberFactory : IMemberResolver
{
    private readonly JsonNamingPolicy? _namingPolicy;
    private readonly JsonSerializerOptions _serializerOptions;
    private readonly EnumStorage _enumStorage;
    private readonly IReadOnlyDictionary<Type, JasperFx.Core.Reflection.ValueTypeInfo> _valueTypes;
    private readonly DocumentMapping? _mapping;
    private readonly bool _hasIdentityColumn;
    private readonly string _qualifier;
    private readonly string _dataExpression;
    private readonly int _collectionDepth;

    // marten#6335, Fisher 2.2: an unregistered strong-typed value member is read at its inner value, which needs the
    // store's own System.Text.Json options to know how the wrapper is written. Off under a custom serializer.
    private readonly bool _readsUnregisteredWrappers;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, UnregisteredWrapper?> _unregisteredWrappers = new();

    private sealed record UnregisteredWrapper(JasperFx.Core.Reflection.ValueTypeInfo Info, string? InnerKey);

    /// <param name="options">The store's options — serializer naming policy and enum storage.</param>
    /// <param name="mapping">The document the members belong to.</param>
    /// <param name="tableAlias">
    ///     The table alias every locator is qualified with, or null for the unqualified form.
    /// </param>
    /// <remarks>
    ///     <b>The alias belongs here rather than being applied to a finished locator</b> (fisher#25). A
    ///     join needs <c>json_extract(outer_t.data, '$.x')</c>, and the alias goes on <c>data</c> —
    ///     inside the call — not on the <c>json_extract</c> result. Rewriting the rendered string
    ///     afterwards, which is Polecat's answer, produces valid SQL that reads the wrong table's column
    ///     when a pattern matches something it should not; building it qualified from the start cannot.
    /// </remarks>
    public MemberFactory(StoreOptions options, DocumentMapping mapping, string? tableAlias = null)
        : this(options, mapping, true, tableAlias)
    {
    }

    /// <summary>
    ///     A factory with no document mapping behind it — for JSON that is not a document.
    /// </summary>
    /// <remarks>
    ///     <b>An event body is the case (fisher#41).</b> It is a JSON document in a column called
    ///     <c>data</c>, so every locator applies verbatim, but it has no mapping: no identity member
    ///     (most event types have none, and <c>DocumentMapping</c> refuses a type without one) and no
    ///     duplicated fields. Both of those are the only things the mapping is consulted for, so
    ///     leaving it out is the whole difference.
    ///     <para>
    ///         Not having an identity is load-bearing rather than incidental: <c>fi_events.id</c> is the
    ///         <em>event's</em> identity, so resolving a body member called <c>Id</c> to it would compare
    ///         against the wrong column and return rows rather than an error.
    ///     </para>
    /// </remarks>
    public MemberFactory(StoreOptions options) : this(options, null, false, null)
    {
    }

    private MemberFactory(StoreOptions options, DocumentMapping? mapping, bool hasIdentityColumn,
        string? tableAlias)
    {
        _mapping = mapping;
        _hasIdentityColumn = hasIdentityColumn;
        _qualifier = tableAlias is null ? "" : tableAlias + ".";
        _dataExpression = _qualifier + "data";
        _collectionDepth = 0;
        _enumStorage = options.Serializer.EnumStorage;

        // fisher#356: a registered wrapper is a primitive in the JSON only when the store's serializer
        // is the System.Text.Json one that took the converter. A custom serializer writes whatever it
        // writes, so its wrappers stay objects and are not unwrapped here.
        _valueTypes = options.Serializer is Weasel.Core.SystemTextJsonSerializer
            ? options.RegisteredValueTypes
            : new Dictionary<Type, JasperFx.Core.Reflection.ValueTypeInfo>();

        if (options.Serializer is Serializer serializer)
        {
            _serializerOptions = serializer.Options;
            _namingPolicy = serializer.Options.PropertyNamingPolicy;
            _readsUnregisteredWrappers = true;
        }
        else
        {
            // A custom ISerializer does not expose its options. camelCase is the documented default,
            // so assume it rather than the identity policy — guessing wrong here yields a path that
            // silently matches nothing.
            _serializerOptions = Serializer.DefaultOptions();
            _namingPolicy = JsonNamingPolicy.CamelCase;
        }
    }

    /// <summary>
    ///     A factory resolving members of a collection <em>element</em> rather than of the document —
    ///     the JSON value a <c>json_each</c> row exposes as <c>each_N.value</c>.
    /// </summary>
    /// <remarks>
    ///     No mapping and no identity column, for the same reasons the event-body constructor has
    ///     neither: an element type has no identity row and no duplicated fields. The depth is what
    ///     keeps nested <c>json_each</c> aliases distinct — a collection member resolved by this
    ///     factory aliases itself one level deeper.
    /// </remarks>
    private MemberFactory(MemberFactory parent, string dataExpression, int collectionDepth)
    {
        _mapping = null;
        _hasIdentityColumn = false;
        _qualifier = "";
        _dataExpression = dataExpression;
        _collectionDepth = collectionDepth;
        _enumStorage = parent._enumStorage;
        _serializerOptions = parent._serializerOptions;
        _namingPolicy = parent._namingPolicy;
        _valueTypes = parent._valueTypes;
        _readsUnregisteredWrappers = parent._readsUnregisteredWrappers;
    }

    internal MemberFactory CreateElementFactory(string dataExpression, int collectionDepth)
        => new(this, dataExpression, collectionDepth);

    public IQueryableMember ResolveMember(MemberExpression expression)
    {
        // fisher#466: a union's Value has no single SQL type. It is only meaningful under a type test or
        // a cast to one of its cases, which the parsers recognise before they get here.
        if (UnionMemberAccess.TryMatchValueAccess(expression, out var bareUnion))
        {
            throw new BadLinqExpressionException(UnionMemberAccess.RefuseBareValue(bareUnion));
        }

        // fisher#591: a chain that does not start at the lambda's parameter is a static member, a
        // captured local or something else the caller closed over. Its value is the same for every row,
        // and walking it as a path would read whatever document member happens to share its name.
        if (!IsRootedAtParameter(expression))
        {
            throw new BadLinqExpressionException(RefuseUnrooted(expression));
        }

        // The identity lives in its own column, not in the JSON body.
        if (expression.Expression is ParameterExpression && IsIdentityMember(expression.Member))
        {
            return new IdMember(_mapping!.IdType, _qualifier);
        }

        // Port of marten#6351: a binary document's payload is in the binary_data column, never in the JSON
        if (expression.Expression is ParameterExpression && _mapping is { StoresBinaryData: true }
            && expression.Member.Name == nameof(JasperFx.IBinaryDocument.BinaryData)
            && expression.Type == typeof(byte[]))
        {
            return new BinaryDataMember(_qualifier);
        }

        // fisher#356: `x.OrderId.Value` names the primitive a wrapper holds. Once the wrapper is a
        // primitive in the JSON there is no `.value` key to extract, so the chain resolves to the
        // wrapper member's own column, compared as the inner type. An identity's wrapper resolves the
        // same way whether or not it was registered, because the id column holds the inner value either
        // way.
        if (expression.Expression is MemberExpression wrapped
            && WrapperFor(wrapped) is { } info
            && expression.Member.Name == info.ValueProperty.Name)
        {
            return ResolveMember(wrapped) switch
            {
                ValueTypeMember member => member.Inner,
                IdMember => new IdMember(info.SimpleType, _qualifier),
                var other => other
            };
        }

        // marten#6419: a dictionary is stored as a JSON object, so its Keys, Values or Count would otherwise be read as
        // keys of that object named "keys", "values" and "count", which no dictionary holds: every row was silently
        // filtered out. Count in a comparison is translated before this (WhereClauseParser.TryParseCollectionCount).
        if (expression.Expression is MemberExpression dictionary && CollectionMember.IsDictionaryType(dictionary.Type))
        {
            throw new BadLinqExpressionException(
                $"Fisher cannot translate '{expression}': '{dictionary.Member.Name}' is a dictionary, stored as a JSON "
                + $"object, and its {expression.Member.Name} has no translation. A comparison of its Count "
                + "(x.Tags.Count > 0) is translated.");
        }

        if (expression.Expression is MemberExpression owner)
        {
            // Nullable<T>.Value is the member itself: the JSON holds the value or nothing.
            if (expression.Member.Name == nameof(Nullable<int>.Value)
                && Nullable.GetUnderlyingType(owner.Type) is not null)
            {
                return ResolveMember(owner);
            }

            if (ScalarMemberAccess.IsScalar(owner.Type))
            {
                return ScalarMemberAccess.Resolve(expression, ResolveMember(owner));
            }
        }

        // fisher#666: a member of an element, x.Items[0].Name or x.Names[0].Length. The same three rules as
        // a member's member above, with the element as the owner.
        if (expression.Expression is { } element && IndexedAccess.IsIndex(element))
        {
            if (expression.Member.Name == nameof(Nullable<int>.Value)
                && Nullable.GetUnderlyingType(element.Type) is not null)
            {
                return ResolveIndexed(element);
            }

            if (_valueTypes.TryGetValue(Nullable.GetUnderlyingType(element.Type) ?? element.Type, out var elementWrapper)
                && expression.Member.Name == elementWrapper.ValueProperty.Name)
            {
                var wrappedElement = ResolveIndexed(element);
                return wrappedElement is ValueTypeMember elementValue ? elementValue.Inner : wrappedElement;
            }

            if (ScalarMemberAccess.IsScalar(element.Type))
            {
                return ScalarMemberAccess.Resolve(expression, ResolveIndexed(element));
            }
        }

        // fisher#466: ((Card)x.Payment.Value).Last4, read through a cast to one of a union's cases.
        if (TryResolveCaseMember(expression, out var caseMember))
        {
            return caseMember;
        }

        // fisher#666: anything else reached through an index is a path with the index in it.
        if (IndexedAccess.ContainsIndex(expression))
        {
            return CreateIndexedMember(expression);
        }

        return ResolveMember(ChainOf(expression));
    }

    private bool TryResolveCaseMember(MemberExpression expression, out IQueryableMember member)
    {
        member = null!;
        var chain = new List<MemberInfo>();
        MemberExpression? current = expression;

        while (current?.Expression != null)
        {
            chain.Insert(0, current.Member);

            if (UnionMemberAccess.TryMatchCaseConversion(current.Expression, out var unionMember, out var caseType))
            {
                member = ResolveUnionCase(unionMember, caseType, chain.ToArray());
                return true;
            }

            current = current.Expression as MemberExpression;
        }

        return false;
    }

    /// <inheritdoc />
    public IQueryableMember ResolveUnionCase(MemberExpression unionMember, Type caseType)
        => ResolveUnionCase(unionMember, caseType, []);

    /// <summary>
    ///     A member of one case of a union-typed document member (fisher#466), or the case itself when it
    ///     is a primitive.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         ⚠️ <b>The locator carries the case's type test</b>, as
    ///         <c>(case when &lt;test&gt; then json_extract(...) end)</c>. A case member lives at the plain
    ///         path <c>member.caseMember</c> because System.Text.Json writes the bare case, so without the
    ///         test <c>((Deposited)x.Last.Value).Amount &gt; 5</c> would also match a <c>Withdrawn</c> row
    ///         carrying an <c>amount</c>. A row holding another case reads the member as NULL, so it matches
    ///         no comparison, and only a null test.
    ///     </para>
    ///     <para>
    ///         The member is then typed by <see cref="CreateScalarMember" /> like any other, so a timestamp
    ///         inside a case still compares through <c>strftime</c>, an enum by its storage, and a decimal
    ///         as a number.
    ///     </para>
    /// </remarks>
    private IQueryableMember ResolveUnionCase(MemberExpression unionMember, Type caseType, MemberInfo[] caseChain)
    {
        var unionType = unionMember.Type;
        var segments = UnionPathSegments(unionMember);
        var memberType = caseChain.Length == 0 ? caseType : GetMemberType(caseChain[^1]);
        var described = caseChain.Length == 0
            ? $"({caseType.Name}){unionMember}.Value"
            : $"(({caseType.Name}){unionMember}.Value).{string.Join(".", caseChain.Select(x => x.Name))}";
        var test = UnionCaseTestFor(unionType, caseType, described);

        if (caseChain.Length == 0 && test.Kind is UnionCaseJsonKind.Object or UnionCaseJsonKind.Array)
        {
            throw new BadLinqExpressionException(
                $"Cannot translate '{described}' as a value: the {caseType.Name} case is a JSON "
                + $"{test.Kind.ToString().ToLowerInvariant()}. Test for the case with '{unionMember}.Value is "
                + $"{caseType.Name}', or compare a member of it.");
        }

        if (UnionMemberAccess.IsUnionTyped(memberType))
        {
            throw new BadLinqExpressionException(
                $"Cannot translate '{described}': it is itself a union. Querying a union nested inside "
                + "another union's case is not supported.");
        }

        if (memberType != typeof(string) && CollectionMember.TryGetElementType(memberType, out _))
        {
            throw new BadLinqExpressionException(
                $"Cannot translate '{described}': a collection inside a union case is not supported, because "
                + "its elements would be read without the case's type test. Test the case and query a scalar "
                + "member of it, or load the documents and filter in memory.");
        }

        var typeTest = SqliteUnionSqlDialect.Instance.TypeTest(_dataExpression, segments, test);
        var path = ("$." + string.Join(".", segments.Concat(caseChain.Select(GetJsonPropertyName))))
            .Replace("'", "''");

        return CreateScalarMember($"(case when {typeTest} then json_extract({_dataExpression}, '{path}') end)",
            memberType, $"(case when {typeTest} then {_dataExpression} -> '{path}' end)");
    }

    /// <inheritdoc />
    public ISqlFragment ResolveUnionTypeTest(MemberExpression unionMember, Type? caseType)
    {
        var segments = UnionPathSegments(unionMember);

        // The default union: System.Text.Json writes it as null, and a missing key is the same answer
        // here as everywhere else in Fisher's LINQ.
        if (caseType == null)
        {
            var path = ("$." + string.Join(".", segments)).Replace("'", "''");
            return new WhereFragment($"coalesce(json_type({_dataExpression}, '{path}'), 'null') = 'null'");
        }

        var test = UnionCaseTestFor(unionMember.Type, caseType, $"{unionMember}.Value is {caseType.Name}");
        return ((IUnionSqlDialect)SqliteUnionSqlDialect.Instance).TypeTestFragment(_dataExpression, segments, test);
    }

    /// <summary>
    ///     How one case of a union is recognised in its stored JSON, by Weasel's shared <see cref="UnionShape" /> (Q12,
    ///     weasel#978): the rules Marten and Polecat use. A case the stored JSON cannot tell from another, a type that is
    ///     no case, and the cases beside a nested union, a dictionary or a custom converter are refused by name.
    /// </summary>
    /// <remarks>
    ///     The shape is cached per serializer options instance. Weasel describes the cases through a read-only copy of
    ///     the store's options, so a query never makes them read-only (polecat#1295).
    /// </remarks>
    private UnionCaseTest UnionCaseTestFor(Type unionType, Type caseType, string described)
        => UnionShape.For(unionType, _serializerOptions, _enumStorage == EnumStorage.AsString)
            .TestFor(caseType, refusal => new BadLinqExpressionException($"Cannot translate '{described}' to SQL: {refusal}"));

    /// <summary>
    ///     fisher#782: the <c>$.path</c> of a whole union-typed member, for a patch that sets the union. A patch has a
    ///     fixed path for the member even though a query has no single SQL type for its value.
    /// </summary>
    internal string UnionMemberPath(MemberExpression unionMember)
        => "$." + string.Join(".", UnionPathSegments(unionMember));

    /// <summary>
    ///     The serialized JSON path of a union-typed member, one segment per property. A
    ///     <see cref="Nullable{T}" />'s <c>Value</c> is the member itself, as it is everywhere else.
    /// </summary>
    private List<string> UnionPathSegments(MemberExpression unionMember)
    {
        var segments = new List<string>();
        Expression? current = unionMember;

        while (current is MemberExpression member)
        {
            if (member.Member.Name == nameof(Nullable<int>.Value)
                && member.Expression is MemberExpression nullable
                && Nullable.GetUnderlyingType(nullable.Type) != null)
            {
                current = nullable;
                continue;
            }

            segments.Insert(0, GetJsonPropertyName(member.Member));

            if (member.Expression is ParameterExpression)
            {
                return segments;
            }

            if (member.Expression != null
                && UnionMemberAccess.TryMatchCaseConversion(member.Expression, out _, out _))
            {
                throw new BadLinqExpressionException(
                    $"Cannot translate '{unionMember}': it is a union inside another union's case. Querying a "
                    + "nested union is not supported.");
            }

            current = member.Expression;
        }

        throw new BadLinqExpressionException(
            $"Cannot translate '{unionMember}': a union member has to be a member of the document.");
    }

    /// <summary>
    ///     Resolve a member chain that arrived as reflection rather than as an expression — the shape a
    ///     duplicated field is registered in, and how the table definition asks for the expression its
    ///     generated column is derived from.
    /// </summary>
    /// <remarks>
    ///     Both entry points converge here so that a duplicated column's generated expression and the
    ///     locator it replaces are produced by the same code. If they were built separately, a change to
    ///     the JSON path or to a member type's wrapping would silently make the column hold something
    ///     the query no longer looks for — and the query would simply return nothing.
    /// </remarks>
    /// <inheritdoc />
    public DocumentMapping? Mapping => _mapping;

    /// <inheritdoc />
    public string TableQualifier => _qualifier;

    public IQueryableMember ResolveMember(MemberInfo[] chain)
    {
        // fisher#466: the whole union has no single SQL type; only its cases do.
        if (UnionMemberAccess.IsUnionTyped(GetMemberType(chain[^1])))
        {
            throw new BadLinqExpressionException(
                UnionMemberAccess.RefuseWholeUnion(chain[^1].Name, GetMemberType(chain[^1])));
        }

        var member = CreateMember(BuildJsonPath(chain), GetMemberType(chain[^1]));
        var duplicate = _mapping?.DuplicateFor(chain);

        // fisher#637: a duplicated collection stays a CollectionMember. Contains / Any / All / Count
        // unroll it with json_each, which needs the collection member, and the column (the array's JSON
        // text) would give an index nothing to seek on anyway. The column is still generated from this
        // member's locator, so it holds the same JSON.
        return duplicate is null || member is CollectionMember
            ? member
            : new DuplicatedMember(member, duplicate.ColumnName, _qualifier);
    }

    /// <summary>
    ///     Whether this member chain starts at a lambda parameter: the document, or a collection element
    ///     inside an <c>Any</c> (fisher#591).
    /// </summary>
    /// <remarks>
    ///     The same rule the where parser's <c>IsDocumentMember</c> applies, so the two cannot disagree
    ///     about what is a column and what is a value. A conversion is looked through, which covers a
    ///     union case's <c>((Card)x.Payment.Value)</c> and a cast of the document itself. A static member
    ///     (no instance), a captured local (a closure constant) and anything reached through a method
    ///     call or an indexer are not rooted.
    /// </remarks>
    internal static bool IsRootedAtParameter(Expression expression)
    {
        var current = expression;

        while (true)
        {
            switch (current)
            {
                case ParameterExpression:
                    return true;

                case MemberExpression { Expression: null }:
                    return false;

                case MemberExpression member:
                    current = UnionMemberAccess.ParentOf(member)!;
                    break;

                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked
                    or ExpressionType.TypeAs } unary:
                    current = unary.Operand;
                    break;

                // fisher#666: an index into an array or a list on the document is a step of the path.
                case var indexed when IndexedAccess.TryMatch(indexed, out var collection, out _):
                    current = collection;
                    break;

                default:
                    return false;
            }
        }
    }

    /// <inheritdoc />
    public IQueryableMember ResolveIndexed(Expression expression)
    {
        if (!IndexedAccess.IsIndex(expression))
        {
            throw new BadLinqExpressionException(
                $"Cannot translate '{expression}' as an index into a document's array or list.");
        }

        if (!IsRootedAtParameter(expression))
        {
            throw new BadLinqExpressionException(RefuseUnrooted(expression));
        }

        return CreateIndexedMember(expression);
    }

    /// <summary>
    ///     A member or an element reached through an index (fisher#666): one JSON path with the index in
    ///     it, typed by the CLR type of what it reaches. Never a duplicated column, since a duplicated field
    ///     is declared over a member chain and has no index in it.
    /// </summary>
    private IQueryableMember CreateIndexedMember(Expression expression)
    {
        if (UnionMemberAccess.IsUnionTyped(expression.Type))
        {
            throw new BadLinqExpressionException(
                $"Cannot translate '{expression}': it is a union ({expression.Type.Name}), which is stored as its "
                + "bare active case and has no single SQL type. Indexing into a collection of unions is not "
                + "supported.");
        }

        return CreateMember(IndexedPathOf(expression), expression.Type);
    }

    /// <summary>The JSON path of a chain of members and indexes, <c>$.items[0].name</c>.</summary>
    private string IndexedPathOf(Expression node)
    {
        switch (node)
        {
            case ParameterExpression:
                return "$";

            // Nullable<T>.Value is the member itself.
            case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable }
                when Nullable.GetUnderlyingType(nullable.Type) is not null:
                return IndexedPathOf(nullable);

            case MemberExpression { Expression: { } owner } member
                when !UnionMemberAccess.TryMatchCaseConversion(owner, out _, out _):
                return IndexedPathOf(owner) + "." + GetJsonPropertyName(member.Member);

            // Only a value stored as a JSON array has elements to index: a byte[] is a base64 string and a
            // string's ElementAt is a character, and either path would read as missing and match nothing.
            case var indexed when IndexedAccess.TryMatch(indexed, out var collection, out var index):
                if (!CollectionMember.TryGetElementType(collection.Type, out _))
                {
                    throw new BadLinqExpressionException(
                        $"Cannot translate '{indexed}': '{collection}' is a {collection.Type.Name}, which is not stored "
                        + "as a JSON array, so there is no element to index into.");
                }

                return IndexedPathOf(collection) + "[" + IndexedAccess.ValueOf(index, indexed) + "]";

            default:
                throw new BadLinqExpressionException(
                    $"Cannot translate '{node}' as part of a path through an index. A path into an element has to "
                    + "be made of members and indexes; a union case, a conversion or a method call inside it is "
                    + "not supported.");
        }
    }

    internal static string RefuseUnrooted(Expression expression)
        => $"Cannot translate '{expression}' as a member of the queried document: it is not reached from "
           + "the lambda's parameter. A static member, a captured variable or anything else the query "
           + "closes over has one value for every row, so there is no column to read. Compare a document "
           + "member against it, or compute the result in memory.";

    /// <summary>
    ///     The member access walked back to the parameter, outermost member last.
    /// </summary>
    private static MemberInfo[] ChainOf(MemberExpression expression)
    {
        var chain = new List<MemberInfo>();
        MemberExpression? current = expression;

        while (current != null)
        {
            chain.Insert(0, current.Member);

            if (current.Expression is ParameterExpression)
            {
                break;
            }

            current = current.Expression as MemberExpression;
        }

        return chain.ToArray();
    }

    /// <summary>Whether this type is a registered wrapper stored as its primitive (fisher#356).</summary>
    internal bool IsPrimitiveWrapper(Type type)
        => _valueTypes.ContainsKey(Nullable.GetUnderlyingType(type) ?? type);

    private JasperFx.Core.Reflection.ValueTypeInfo? WrapperFor(MemberExpression expression)
    {
        var type = Nullable.GetUnderlyingType(expression.Type) ?? expression.Type;

        if (_valueTypes.TryGetValue(type, out var registered))
        {
            return registered;
        }

        if (UnregisteredWrapperFor(type) is { } unregistered)
        {
            return unregistered.Info;
        }

        return expression.Expression is ParameterExpression && IsIdentityMember(expression.Member)
               && Storage.StrongTypedId.TryResolve(type, out var identity)
            ? identity
            : null;
    }

    private bool IsIdentityMember(MemberInfo member)
        => _hasIdentityColumn && member.Name == _mapping!.IdMember.Name;

    private IQueryableMember CreateMember(string jsonPath, Type memberType)
    {
        // The path is inlined into a single-quoted SQL literal. A CLR member name cannot carry a
        // quote, but an explicit [JsonPropertyName] can — so escape embedded single quotes to keep
        // the path data rather than SQL (the marten#4911 class, where the escaped runtime value was
        // a dictionary key reaching the same position). Defence in depth here: the name is
        // compile-time configuration today, and this is what keeps a future runtime-supplied path
        // segment from inheriting a breakout. Escaped once here, so both the scalar locator and a
        // collection member's json_extract / json_each pair embed the escaped form.
        jsonPath = jsonPath.Replace("'", "''");

        // A collection member keeps the same json_extract locator every scalar member has — that is
        // what IsEmpty() and a null test read — and additionally knows how to unroll itself through
        // json_each for Contains / Any / All / Count. Detected by CLR shape, because the JSON shape
        // (an array) follows from it.
        if (CollectionMember.TryGetElementType(memberType, out var elementType))
        {
            return new CollectionMember(this, _dataExpression, jsonPath, memberType, elementType,
                _collectionDepth + 1);
        }

        // marten#6335, Fisher 2.2: a strong-typed value member nobody registered. Its comparison value arrives as the
        // wrapper, which Microsoft.Data.Sqlite cannot bind, so it is read and compared at the value it wraps: at the
        // member itself when a converter writes the bare value, one key down when System.Text.Json writes the wrapper
        // as an object, {"value": ...}.
        if (UnregisteredWrapperFor(Nullable.GetUnderlyingType(memberType) ?? memberType) is { } wrapper)
        {
            var innerPath = wrapper.InnerKey is null ? jsonPath : jsonPath + "." + wrapper.InnerKey.Replace("'", "''");
            return new ValueTypeMember(
                CreateScalarMember($"json_extract({_dataExpression}, '{innerPath}')", wrapper.Info.SimpleType,
                    $"({_dataExpression} -> '{innerPath}')"),
                memberType, wrapper.Info);
        }

        return CreateScalarMember($"json_extract({_dataExpression}, '{jsonPath}')", memberType,
            $"({_dataExpression} -> '{jsonPath}')");
    }

    /// <summary>
    ///     marten#6335, Fisher 2.2: the shape of a strong-typed value type the application did not register with
    ///     <c>RegisterValueType</c>, or null. Only a value type (a <c>record struct</c> id, say) wrapping one of the
    ///     identity primitives, and only under Fisher's own System.Text.Json serializer, whose options say whether the
    ///     wrapper is written bare (a converter, as Vogen and StronglyTypedId emit) or as an object.
    /// </summary>
    private UnregisteredWrapper? UnregisteredWrapperFor(Type type)
    {
        if (!_readsUnregisteredWrappers || !type.IsValueType || _valueTypes.ContainsKey(type)) return null;

        return _unregisteredWrappers.GetOrAdd(type, static (candidate, factory) => factory.describeWrapper(candidate),
            this);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Reads JsonTypeInfo for a document member's type from the store's own serializer options; document types and their members are preserved at registration per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Reads JsonTypeInfo for a document member's type from the store's own serializer options; document types and their members are preserved at registration per the AOT publishing guide.")]
    private UnregisteredWrapper? describeWrapper(Type type)
    {
        if (!Storage.StrongTypedId.TryResolve(type, out var info)) return null;

        try
        {
            // GetTypeInfo needs read-only options, so read through a read-only copy and leave the store's own
            // options configurable (polecat#1295)
            var typeInfo = ReadOnlyJsonOptions.For(_serializerOptions).GetTypeInfo(type);
            if (typeInfo.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object)
            {
                return new UnregisteredWrapper(info, null);
            }

            var key = typeInfo.Properties
                .FirstOrDefault(x => x.AttributeProvider is MemberInfo m && m.Name == info.ValueProperty.Name)?.Name;

            return key is null ? null : new UnregisteredWrapper(info, key);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The scalar member switch, factored out of <see cref="CreateMember" /> so a collection's
    ///     element member — whose locator is <c>each_N.value</c> rather than a <c>json_extract</c> —
    ///     goes through exactly the same typing rules as a document member of the same CLR type.
    /// </summary>
    /// <param name="jsonTextLocator">
    ///     The same member as JSON text, for a decimal aggregate (fisher#606). Null for a member that is not
    ///     read from a document's JSON, such as a collection element.
    /// </param>
    internal IQueryableMember CreateScalarMember(string locator, Type memberType, string? jsonTextLocator = null)
    {
        var underlying = Nullable.GetUnderlyingType(memberType) ?? memberType;

        // fisher#356: a registered wrapper is its primitive in the JSON, so it is typed as that
        // primitive, and only the comparison value needs unwrapping.
        if (_valueTypes.TryGetValue(underlying, out var wrapper))
        {
            return new ValueTypeMember(CreateScalarMember(locator, wrapper.SimpleType), memberType, wrapper);
        }

        if (underlying.IsEnum)
        {
            return new EnumMember(locator, underlying, _enumStorage, _namingPolicy);
        }

        if (underlying == typeof(bool))
        {
            return new QueryableMember(locator, memberType, isBoolean: true);
        }

        // A timestamp's stored text carries an un-normalised offset and a trimmed fractional part, so
        // it is compared through SQLite's date parser. DateOnly and TimeOnly have neither problem and
        // sort as written — see the two member types for why they are not one.
        if (underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset))
        {
            return new TimestampMember(locator, memberType);
        }

        if (underlying == typeof(DateOnly) || underlying == typeof(TimeOnly))
        {
            return new DateMember(locator, memberType, _serializerOptions);
        }

        return new QueryableMember(locator, memberType, jsonTextLocator: jsonTextLocator);
    }

    /// <summary>
    ///     A possibly-nested member chain rendered as <c>$.a.b.c</c>.
    /// </summary>
    private string BuildJsonPath(MemberInfo[] chain)
        => "$." + string.Join(".", chain.Select(GetJsonPropertyName));

    /// <summary>
    ///     The JSON key a member serializes to. An explicit <c>[JsonPropertyName]</c> wins verbatim —
    ///     System.Text.Json does not apply the naming policy on top of an explicit name, so neither may
    ///     the path.
    /// </summary>
    private string GetJsonPropertyName(MemberInfo member)
    {
        var attribute = member.GetCustomAttribute<JsonPropertyNameAttribute>();
        if (attribute != null)
        {
            return attribute.Name;
        }

        return _namingPolicy?.ConvertName(member.Name) ?? member.Name;
    }

    private static Type GetMemberType(MemberInfo member)
        => member switch
        {
            PropertyInfo p => p.PropertyType,
            FieldInfo f => f.FieldType,
            _ => throw new NotSupportedException($"Unsupported member type: {member.MemberType}")
        };
}
