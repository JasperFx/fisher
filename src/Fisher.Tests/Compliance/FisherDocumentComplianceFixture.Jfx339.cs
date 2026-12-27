using System.Linq.Expressions;
using Fisher.Batching;
using Fisher.Linq.Includes;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Documents;
using Microsoft.Data.Sqlite;
using Weasel.Core;

namespace Fisher.Tests.Compliance;

/*
 * fisher#814: the capability flags and seams JasperFx 3.39 added to the document compliance fixture (jasperfx#1538 and
 * #1545). A flag left false says why, in the comment beside it.
 */
public partial class FisherDocumentComplianceFixture
{
    // ------------------------------------------------------------------ jasperfx#1522: binary documents

    /// <summary>
    ///     A LINQ comparison of a binary payload is refused: Fisher stores the bytes in a BLOB column with no
    ///     comparison to offer.
    /// </summary>
    public override bool RefusesBinaryPayloadComparisons => true;

    /// <summary><c>session.CreateBatchQuery()</c>.</summary>
    public override bool SupportsBatchedDocumentQueries => true;

    /// <inheritdoc />
    public override IComplianceDocumentBatch CreateDocumentBatch(IDocumentReadOperations session)
        => new FisherComplianceDocumentBatch(((IQuerySession)session).CreateBatchQuery());

    /// <summary><c>store.Advanced.BulkInsertAsync</c>.</summary>
    public override bool SupportsBulkInsert => true;

    /// <inheritdoc />
    public override Task BulkInsertAsync<T>(IReadOnlyCollection<T> documents, bool overwriteExisting,
        string? tenantId, CancellationToken token)
        => _store!.Advanced.BulkInsertAsync(documents,
            overwriteExisting ? BulkInsertMode.OverwriteExisting : BulkInsertMode.InsertsOnly, tenantId: tenantId,
            token: token);

    /// <summary><c>DocumentStore.IdentitySession()</c>.</summary>
    public override bool SupportsIdentityMapSessions => true;

    /// <inheritdoc />
    public override IDocumentSessionOperations IdentitySession() => _store!.IdentitySession();

    /// <summary><c>DocumentStore.DirtyTrackedSession()</c>.</summary>
    public override bool SupportsDirtyTrackedSessions => true;

    /// <inheritdoc />
    public override IDocumentSessionOperations DirtyTrackedSession() => _store!.DirtyTrackedSession();

    /// <summary><c>Query&lt;T&gt;().Include&lt;T, TIncluded&gt;(idSource, callback)</c>.</summary>
    public override bool SupportsInclude => true;

    /// <inheritdoc />
    public override async Task<IReadOnlyList<T>> QueryWithIncludeAsync<T, TIncluded>(IDocumentReadOperations session,
        Expression<Func<T, object>> idSource, Action<TIncluded> callback, CancellationToken token)
        => await session.Query<T>().Include(idSource!, callback).ToListAsync(token).ConfigureAwait(false);

    private sealed class FisherComplianceDocumentBatch(IBatchedQuery batch) : IComplianceDocumentBatch
    {
        public Task<T?> Load<T>(object id) where T : class => id switch
        {
            Guid guid => batch.Load<T>(guid),
            string key => batch.Load<T>(key),
            int number => batch.Load<T>(number),
            long number => batch.Load<T>(number),
            DateOnly date => batch.Load<T>(date),
            _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Fisher's batch loads by Guid, string, int, long or DateOnly")
        };

        public Task<IReadOnlyList<T>> LoadMany<T>(params object[] ids) where T : class => ids switch
        {
            _ when ids.All(x => x is Guid) => batch.LoadMany<T>(ids.Cast<Guid>().ToArray()),
            _ when ids.All(x => x is string) => batch.LoadMany<T>(ids.Cast<string>().ToArray()),
            _ => throw new ArgumentOutOfRangeException(nameof(ids), ids, "Fisher's batch loads many by Guid or string")
        };

        public Task<IReadOnlyList<T>> Query<T>(Expression<Func<T, bool>> filter) where T : class
            => batch.Query(session => session.Query<T>().Where(filter));

        public Task<T?> FirstOrDefault<T>(Expression<Func<T, bool>> filter) where T : class
        {
            // Queued now, so the batch carries it; read once the batch has run
            var page = batch.Query(session => session.Query<T>().Where(filter).Take(1));
            return first(page);

            static async Task<T?> first(Task<IReadOnlyList<T>> page) => (await page.ConfigureAwait(false)).FirstOrDefault();
        }

        public Task ExecuteAsync(CancellationToken token) => batch.Execute(token);
    }

    // ------------------------------------------------------------------ jasperfx#1503: version-checked deletes

    /// <summary><c>DeleteExpectedVersion</c> and <c>DeleteExpectedRevision</c>, by id and by entity.</summary>
    public override bool SupportsVersionCheckedDeletes => true;

    // SupportsExpectedVersionAssertions stays false, a gap: Fisher has no AssertExpectedVersion.

    /// <inheritdoc />
    public override void DeleteExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        => ((IDocumentSession)session).DeleteExpectedVersion<T>(id, version);

    /// <inheritdoc />
    public override void DeleteEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        => ((IDocumentSession)session).DeleteExpectedVersion(entity, version);

    /// <inheritdoc />
    public override void DeleteExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        => ((IDocumentSession)session).DeleteExpectedRevision<T>(id, revision);

    /// <inheritdoc />
    public override void DeleteEntityExpectedRevision<T>(IDocumentWriteOperations session, T entity, long revision)
        => ((IDocumentSession)session).DeleteExpectedRevision(entity, revision);

    // ------------------------------------------------------------------ jasperfx#1502: reads through ForTenant()

    /// <summary>
    ///     <c>IDocumentWriteOperations.ForTenant</c> forwards to the session's own <c>ForTenant</c> (fisher#814).
    /// </summary>
    public override bool SupportsTenantScopedWrites => true;

    /// <summary>The scope reads as its tenant, with an identity map of its own.</summary>
    public override bool SupportsTenantScopedReads => true;

    // ------------------------------------------------------------------ jasperfx#1523: indexing into arrays in LINQ

    /// <summary>An index past the end, or into a missing array, matches nothing in a <c>Where</c>.</summary>
    public override bool ReadsAnIndexPastTheEndAsMissing => true;

    /// <summary>
    ///     Q6: a <c>Select</c> of an index past the end reads the element type's default, as on Marten and Polecat. It
    ///     threw <c>IndexOutOfRangeException</c> before.
    /// </summary>
    public override bool SelectsAnIndexPastTheEndAsDefault => true;

    /// <summary>A missing element sorts first in ascending order, as SQLite sorts NULL.</summary>
    public override ComplianceMissingValueOrder MissingArrayElementsSort => ComplianceMissingValueOrder.First;

    /// <summary>Enum, timestamp and Guid elements, by index.</summary>
    public override bool SupportsIndexedEnumTimestampAndGuidElements => true;

    /// <summary><c>x.Children[0].Tags[1]</c>.</summary>
    public override bool SupportsIndexingACollectionOfAnIndexedChild => true;

    /// <summary>An index computed from the document itself is refused rather than evaluated client-side.</summary>
    public override bool RefusesAnIndexComputedFromTheDocument => true;

    // ------------------------------------------------------------------ jasperfx#1529: C# unions

    /// <summary>A union member is stored as its bare active case. The facts exist on net11.0 only.</summary>
    public override bool SupportsUnionTypes => true;

    /// <summary>An <c>UPDATE</c> of the document's <c>data</c> column.</summary>
    public override bool SupportsOverwritingStoredJson => true;

    /// <inheritdoc />
    public override async Task OverwriteStoredJsonAsync<T>(object id, string json)
    {
        var table = _store!.Options.Schema.MappingFor(typeof(T)).QuotedTableName;

        await using var connection = new SqliteConnection(_database!.ConnectionString);
        await connection.OpenAsync(Cancellation).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"update {table} set data = @json where id = @id";
        command.Parameters.AddWithValue("@json", json);
        command.Parameters.AddWithValue("@id", id is Guid guid ? guid.ToString() : id);

        var updated = await command.ExecuteNonQueryAsync(Cancellation).ConfigureAwait(false);
        if (updated != 1)
        {
            throw new InvalidOperationException($"Expected to overwrite one {typeof(T).Name} row with id {id}, but updated {updated}");
        }
    }
}
