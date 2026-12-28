using System.Linq.Expressions;
using System.Text.Json;
using Fisher.Linq;
using Fisher.Linq.Metadata;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Documents;

namespace Fisher.Tests.Compliance;

/*
 * fisher#790: the capability flags and seams JasperFx 3.35.0 and 3.36.0 added to the document compliance fixture
 * (jasperfx#1469, #1471, #1473, #1474, #1488). A flag left false says why, in the comment beside it.
 */
public partial class FisherDocumentComplianceFixture
{
    // ------------------------------------------------------------------ jasperfx#1474: patching

    /// <summary>
    ///     Fisher's <c>Patch&lt;T&gt;</c> hands back the shared <c>IPatchExpression&lt;T&gt;</c>, including the
    ///     element-predicate overloads, which parse the predicate with the machinery a LINQ <c>Any(...)</c> uses.
    /// </summary>
    public override bool SupportsPatching => true;

    public override bool SupportsPatchingByElementPredicate => true;

    /// <summary>
    ///     JasperFx 3.37.0 (jasperfx#1498): a patch <c>Remove</c> from an absent member leaves it absent, since
    ///     fisher#802 stopped the rebuilt array falling back to <c>json_array()</c>.
    /// </summary>
    public override bool PatchRemoveLeavesAnAbsentMemberAbsent => true;

    /// <summary>
    ///     JasperFx 3.37.0 (marten#6406): the predicate form of <c>Remove</c> honours <c>RemoveFirst</c> and
    ///     <c>RemoveAll</c> like the value form, which Fisher's already did.
    /// </summary>
    public override bool PatchRemoveByPredicateHonoursRemoveAction => true;

    public override IPatchExpression<T> Patch<T>(IDocumentSessionOperations session, object id)
    {
        var operations = (IDocumentSession)session;
        return id switch
        {
            Guid guid => operations.Patch<T>(guid),
            string text => operations.Patch<T>(text),
            int number => operations.Patch<T>(number),
            long number => operations.Patch<T>(number),
            _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Fisher patches by Guid, string, int or long")
        };
    }

    public override IPatchExpression<T> PatchWhere<T>(IDocumentSessionOperations session,
        Expression<Func<T, bool>> filter)
        => ((IDocumentSession)session).Patch(filter);

    /// <summary>
    ///     Fisher's JSON is camelCased, so a member named in a patch is stored under its camelCase name.
    /// </summary>
    public override string StoredMemberName(string memberName) => JsonNamingPolicy.CamelCase.ConvertName(memberName);

    // ------------------------------------------------------------------ jasperfx#1471: identities

    /// <summary>
    ///     int, long and string strong-typed ids, the numeric ones assigned through Hi-Lo.
    /// </summary>
    public override bool SupportsStrongTypedNumericAndStringIds => true;

    public override bool SupportsNumericIdentityAssignment => true;

    // ------------------------------------------------------------------ jasperfx#1469: the write contract

    /// <summary><c>IDocumentSessionOperations.AddSaveListener</c>, explicitly on the session.</summary>
    public override bool SupportsSharedSaveListeners => true;

    /// <summary><c>IDocumentWriteOperations.AddTransactionParticipant(IDbTransactionParticipant)</c>.</summary>
    public override bool SupportsSharedTransactionParticipants => true;

    // ------------------------------------------------------------------ jasperfx#1488: foreign keys

    /// <summary>
    ///     <c>Schema.For&lt;T&gt;().ForeignKey&lt;TReferenced&gt;(x =&gt; x.Member, onDelete)</c>, replayed from
    ///     <see cref="DocumentComplianceConfig.ForeignKeys" />.
    /// </summary>
    public override bool SupportsDocumentForeignKeys => true;

    /// <summary>
    ///     False, a gap: a Fisher document foreign key always references another document type's table
    ///     (<c>DocumentForeignKey.ReferencedType</c>); there is no way to declare one to a table of your own.
    /// </summary>
    public override bool SupportsExternalTableForeignKeys => false;

    public override bool SupportsForeignKeyOnIdentity => true;

    /// <summary>
    ///     A SQLite foreign key violation (<c>SQLITE_CONSTRAINT_FOREIGNKEY</c>) reaches the caller as
    ///     Microsoft.Data.Sqlite's own exception.
    /// </summary>
    public override Type ForeignKeyViolationExceptionType => typeof(Microsoft.Data.Sqlite.SqliteException);

    // ------------------------------------------------------------------ jasperfx#1473: LINQ

    public override bool SupportsLinqTerminators => true;

    public override ComplianceLinqTerminators LinqTerminators { get; } = new FisherLinqTerminators();

    public override bool SupportsLinqLast => true;

    public override bool RefusesUntranslatableLinqExpressions => true;

    /// <summary>
    ///     SQLite compares text with the <c>BINARY</c> collation, so <c>x.Name == "Frodo"</c> does not match "frodo".
    /// </summary>
    public override bool SupportsCaseSensitiveStringComparison => true;

    public override bool SupportsStringComparisonOverloads => true;

    /// <summary>
    ///     False, a divergence, as in Marten and Polecat: <c>!=</c> and negated comparisons on nullable members
    ///     translate with SQL's three-valued logic, so a row whose member is null drops out where C# would keep it.
    /// </summary>
    public override bool LinqFollowsCSharpNullSemantics => false;

    public override bool SupportsChildCollectionOperators => true;

    public override bool SupportsLinqGroupBy => true;

    public override bool SupportsLinqJoins => true;

    public override bool SupportsDatePartMembers => true;

    public override bool ComposesRepeatedPaging => true;

    /// <summary>
    ///     False, a gap: Fisher refuses a <c>Where</c> or a predicate terminator after a <c>Select</c> (the where
    ///     parser resolves members against the document), and computes a computed projection in .NET, so it refuses
    ///     the operators over it.
    /// </summary>
    public override bool SupportsWhereAfterSelect => false;

    /// <inheritdoc cref="SupportsWhereAfterSelect" />
    public override bool SupportsWhereAfterAnonymousSelect => false;

    public override bool SupportsDistinctByOnDocuments => true;

    /// <summary>False, a gap: <c>DistinctBy</c> is refused after a <c>Select</c>; use <c>Distinct()</c>.</summary>
    public override bool SupportsDistinctByAfterSelect => false;

    /// <summary>
    ///     False, a gap: an aggregate terminator takes a document member only (<c>SumAsync is only supported over a
    ///     document member</c>), not a computed selector.
    /// </summary>
    public override bool SupportsComputedAggregateSelectors => false;

    public override bool SupportsOperatorsAfterPaging => true;

    public override bool SupportsAggregatesOverOrderedOrPagedQueries => true;

    public override bool SupportsSelectManyResultSelectors => true;

    public override bool SupportsOrderingGroupsBeforeTheSelect => true;

    public override bool SupportsCountPredicatesInHaving => true;

    public override bool SupportsAggregatesOverJoins => true;

    /// <summary>
    ///     JasperFx 3.41 (fisher#804): Fisher translates a join of a join (its chained joins, #55) rather than refusing
    ///     it as Marten and Polecat do, so the shared refusal fact skips and
    ///     <c>a_join_of_a_join_answers_every_joined_row</c> checks the rows instead.
    /// </summary>
    public override bool SupportsChainedJoins => true;

    // ------------------------------------------------------------------ jasperfx#1488: metadata

    /// <summary>
    ///     <c>Metadata(m =&gt; m.X.MapTo(x =&gt; x.Member))</c> for every column the suite names, replayed from
    ///     <see cref="DocumentComplianceConfig.MappedMetadataMembers" />.
    /// </summary>
    public override bool SupportsMappedMetadataMembers => true;

    /// <summary>
    ///     Fisher's <c>ModifiedSince</c> / <c>ModifiedBefore</c> / <c>CreatedSince</c> / <c>CreatedBefore</c> queryable
    ///     operators (the last two since fisher#798).
    /// </summary>
    public override bool SupportsMetadataTimestampQueries => true;

    public override IQueryable<T> ApplyMetadataTimestampFilter<T>(IQueryable<T> query, ComplianceTimestampFilter filter,
        DateTimeOffset instant)
        => filter switch
        {
            ComplianceTimestampFilter.ModifiedSince => query.ModifiedSince(instant),
            ComplianceTimestampFilter.ModifiedBefore => query.ModifiedBefore(instant),
            ComplianceTimestampFilter.CreatedSince => query.CreatedSince(instant),
            ComplianceTimestampFilter.CreatedBefore => query.CreatedBefore(instant),
            _ => throw new NotSupportedException($"Fisher has no {filter} operator")
        };

    /// <summary>
    ///     <c>IDocumentSession.SetHeader</c>, read back through <c>IMetadataContext.Headers</c>.
    /// </summary>
    public override bool SupportsSessionHeaders => true;

    public override void SetSessionHeader(IDocumentSessionOperations session, string key, object value)
        => ((IDocumentSession)session).SetHeader(key, value);

    private static void ReplayJfx335Declarations(StoreOptions options, DocumentComplianceConfig config)
    {
        foreach (var declaration in config.MappedMetadataMembers)
        {
            var metadata = options.Schema.MappingFor(declaration.DocumentType).Metadata;
            var column = declaration.Column switch
            {
                ComplianceMetadataColumn.LastModified => metadata.LastModified,
                ComplianceMetadataColumn.CreatedAt => metadata.CreatedAt,
                ComplianceMetadataColumn.CorrelationId => metadata.CorrelationId,
                ComplianceMetadataColumn.CausationId => metadata.CausationId,
                ComplianceMetadataColumn.LastModifiedBy => metadata.LastModifiedBy,
                ComplianceMetadataColumn.Headers => metadata.Headers,
                _ => throw new ArgumentOutOfRangeException(nameof(config), declaration.Column, null)
            };

            column.MapTo(MemberChainFor(declaration.DocumentType, declaration.MemberName)[0]);
        }

        foreach (var type in config.CreatedTimestampTypes)
        {
            options.Schema.MappingFor(type).Metadata.CreatedAt.Enable();
        }

        foreach (var declaration in config.ForeignKeys)
        {
            options.Schema.MappingFor(declaration.DocumentType).ForeignKey(
                MemberChainFor(declaration.DocumentType, declaration.MemberName), declaration.ReferencedType,
                declaration.CascadeDeletes ? Weasel.Core.CascadeAction.Cascade : Weasel.Core.CascadeAction.NoAction,
                null);
        }
    }

    /// <summary>
    ///     Fisher's own asynchronous terminators on <see cref="QueryableExtensions" />. Sum and Average go to the
    ///     provider's aggregate, which every typed overload calls.
    /// </summary>
    private sealed class FisherLinqTerminators : ComplianceLinqTerminators
    {
        public override async Task<T> FirstAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => (await QueryableExtensions.FirstAsync(queryable, token).ConfigureAwait(false))!;

        public override async Task<T> SingleAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => (await QueryableExtensions.SingleAsync(queryable, token).ConfigureAwait(false))!;

        public override Task<T?> SingleOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token)
            where T : default
            => QueryableExtensions.SingleOrDefaultAsync(queryable, token);

        public override Task<long> LongCountAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => QueryableExtensions.LongCountAsync(queryable, token);

        public override async Task<TResult> SumAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => (await providerFor(queryable)
                .AggregateAsync<TResult>(queryable.Expression, AggregateFunction.Sum, selector, token)
                .ConfigureAwait(false))!;

        public override async Task<TResult> MinAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => (await providerFor(queryable)
                .AggregateAsync<TResult>(queryable.Expression, AggregateFunction.Min, selector, token)
                .ConfigureAwait(false))!;

        public override async Task<TResult> MaxAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => (await providerFor(queryable)
                .AggregateAsync<TResult>(queryable.Expression, AggregateFunction.Max, selector, token)
                .ConfigureAwait(false))!;

        public override async Task<double> AverageAsync<T, TMember>(IQueryable<T> queryable,
            Expression<Func<T, TMember>> selector, CancellationToken token)
            => await providerFor(queryable)
                .AggregateAsync<double>(queryable.Expression, AggregateFunction.Average, selector, token)
                .ConfigureAwait(false);

        public override async Task<T> LastAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => (await QueryableExtensions.LastAsync(queryable, token).ConfigureAwait(false))!;

        public override Task<T?> LastOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token)
            where T : default
            => QueryableExtensions.LastOrDefaultAsync(queryable, token);

        private static FisherQueryProvider providerFor<T>(IQueryable<T> queryable)
            => queryable.Provider as FisherQueryProvider ?? throw new InvalidOperationException(
                "Expected a Fisher queryable from session.Query<T>()");
    }
}
