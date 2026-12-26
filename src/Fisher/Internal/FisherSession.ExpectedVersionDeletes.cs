using Fisher.Storage.ClosedShape;
using JasperFx.Core.Reflection;

namespace Fisher.Internal;

// fisher#806 (port of marten#6285): deletes that succeed only while the document is still at the Guid version or
// numeric revision the caller expects. Weasel builds, binds and checks the statement (weasel#962, through
// IDocumentStorage<T, TId>.DeleteForIdExpectedVersion / DeleteForIdExpectedRevision); Fisher supplies the table's
// columns in FisherStorageRules.BuildVersionCheckedDeleteStatement. Delete() and HardDelete() are untouched.
internal partial class FisherSession
{
    /// <inheritdoc />
    public void DeleteExpectedVersion<T>(T entity, Guid version) where T : notnull
        => QueueExpectedVersionDeletion<T>(entity, isDocument: true, version, null);

    /// <inheritdoc />
    public void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, version, null);

    /// <inheritdoc />
    public void DeleteExpectedVersion<T>(Guid id, Guid version) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, version, null);

    /// <inheritdoc />
    public void DeleteExpectedVersion<T>(string id, Guid version) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, version, null);

    /// <inheritdoc />
    public void DeleteExpectedVersion<T>(int id, Guid version) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, version, null);

    /// <inheritdoc />
    public void DeleteExpectedVersion<T>(long id, Guid version) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, version, null);

    /// <inheritdoc />
    public void DeleteExpectedRevision<T>(T entity, long revision) where T : notnull
        => QueueExpectedVersionDeletion<T>(entity, isDocument: true, null, revision);

    /// <inheritdoc />
    public void DeleteExpectedRevision<T>(object id, long revision) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, null, revision);

    /// <inheritdoc />
    public void DeleteExpectedRevision<T>(Guid id, long revision) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, null, revision);

    /// <inheritdoc />
    public void DeleteExpectedRevision<T>(string id, long revision) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, null, revision);

    /// <inheritdoc />
    public void DeleteExpectedRevision<T>(int id, long revision) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, null, revision);

    /// <inheritdoc />
    public void DeleteExpectedRevision<T>(long id, long revision) where T : notnull
        => QueueExpectedVersionDeletion<T>(id, isDocument: false, null, revision);

    /// <summary>
    ///     Queues the delete under this session's tenant (a <c>ForTenant</c> scope is a session of its own, so its
    ///     tenant) and does the bookkeeping an ordinary <c>Delete()</c> does.
    /// </summary>
    private void QueueExpectedVersionDeletion<T>(object entityOrId, bool isDocument, Guid? version, long? revision)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entityOrId);

        var mapping = Options.Schema.MappingFor(typeof(T));

        // Name the method in the message, which the storage's own refusal cannot: it is shared by every store
        if (version.HasValue && !mapping.UseOptimisticConcurrency)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use Guid optimistic concurrency, so DeleteExpectedVersion "
                + "cannot check a version. Implement IVersioned or call UseOptimisticConcurrency() for it, or call "
                + "DeleteExpectedRevision for a numerically revisioned type.");
        }

        if (revision.HasValue && !mapping.UseNumericRevisions)
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use numeric revisions, so DeleteExpectedRevision cannot "
                + "check a revision. Implement IRevisioned or call UseNumericRevisions() for it, or call "
                + "DeleteExpectedVersion for a Guid-versioned type.");
        }

        var storage = StorageFor<T>();

        // The storage's own identity type: the wrapper of a strong-typed id, and a long for an int given to a
        // long-keyed document, as Delete<T>(id) and LoadAsync<T>(object) take it (fisher#809)
        var key = isDocument
            ? storage.IdentityFor((T)entityOrId)
            : CoerceIdentity<T>(mapping.IdType, entityOrId, "delete");

        var deletion = ((IFisherDocumentStorage)storage).VersionCheckedDeletionForObjectId(key, version, revision,
            TenantId);
        if (isDocument)
        {
            deletion.Document = entityOrId;
        }

        QueueOperation(deletion);

        // As Delete() does: an identity-map session forgets the document it is deleting, and a dirty-tracked one
        // stops tracking it, keyed by the storage's own identity type
        storage.EjectById(this, key);
        storage.RemoveDirtyTracker(this, key);
    }
}
