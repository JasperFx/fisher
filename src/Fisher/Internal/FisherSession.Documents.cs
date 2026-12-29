using System.Linq.Expressions;
using System.Reflection;
using Fisher.Storage;
using Fisher.Storage.ClosedShape;
using JasperFx;
using Weasel.Core;
using Weasel.Core.SqlGeneration;

namespace Fisher.Internal;

/// <summary>
///     The document half of the session: store, load, and delete.
/// </summary>
internal partial class FisherSession
{
    /// <summary>
    ///     Queue a document to be written on the next <c>SaveChangesAsync</c>, inserting or updating
    ///     as needed.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The write is queued now but the document is not serialized until the batch runs, so
    ///         mutating it after this call and before the commit still takes effect. That matches
    ///         Marten, and it is why storing the same document twice is harmless rather than a
    ///         duplicate write.
    ///     </para>
    ///     <para>
    ///         The storage assigns an identity if the document has none; the flavors record the
    ///         document, and queueing the operation is this session's job because
    ///         <c>IStorageSession</c> has no queue of its own.
    ///     </para>
    /// </remarks>
    public void Store<T>(T document) where T : notnull
        => StoreWithRevision(document, revision: null, ignoreConcurrencyViolation: false);

    /// <summary>
    ///     Store a document and require the stored row's revision to be below
    ///     <paramref name="revision" /> — the readable alternative to a Guid version guard.
    /// </summary>
    /// <remarks>
    ///     Fails the unit of work with a <c>ConcurrencyException</c> when the row has already moved to
    ///     that revision or beyond. The document type has to be configured for numeric revisions, by
    ///     implementing <see cref="JasperFx.IRevisioned" /> or through
    ///     <c>Schema.For&lt;T&gt;().UseNumericRevisions()</c>; on any other type the revision is
    ///     recorded on the document where there is a member to record it on, and then ignored, because
    ///     there is no column to guard against.
    /// </remarks>
    public void Store<T>(T document, int revision) where T : notnull
        => StoreWithRevision(document, revision, ignoreConcurrencyViolation: false);

    /// <summary>
    ///     Store a document at an explicit revision. Marten spells the same operation this way.
    /// </summary>
    /// <inheritdoc cref="Store{T}(T,int)" path="/remarks" />
    public void UpdateRevision<T>(T document, int revision) where T : notnull
        => StoreWithRevision(document, revision, ignoreConcurrencyViolation: false);

    /// <summary>
    ///     Store a document at an explicit revision, ignoring a revision miss rather than failing the
    ///     unit of work.
    /// </summary>
    /// <remarks>
    ///     The "last writer loses quietly" variant: a stale write is dropped and everything else in the
    ///     unit of work still commits. Marten's <c>TryUpdateRevision</c>.
    /// </remarks>
    public void TryUpdateRevision<T>(T document, int revision) where T : notnull
        => StoreWithRevision(document, revision, ignoreConcurrencyViolation: true);

    /// <summary>
    ///     Queue a document write, carrying the expected revision onto the operation that will guard on
    ///     it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>The expected revision is a parameter, not something read back off the document</b>
    ///         (fisher#228). It used to be the latter, which meant both halves of the mechanism were
    ///         gated on the document implementing <see cref="JasperFx.IRevisioned" /> — so a type that
    ///         opted in through <c>Schema.For&lt;T&gt;().UseNumericRevisions()</c> had its supplied
    ///         revision dropped on the floor and its operation guarded on <c>0</c>, which means auto.
    ///         The two routes into numeric revisions are documented as equivalent and only the
    ///         interface one worked; <c>TryUpdateRevision</c> for such a type dropped nothing, so a
    ///         stale write landed silently — the exact lost update the guard exists to prevent.
    ///     </para>
    ///     <para>
    ///         The mode is read off the <em>operation</em> rather than off the mapping, since only the
    ///         numeric operations implement <see cref="Weasel.Storage.IRevisionedOperation" />. That is
    ///         the one source that cannot disagree with the statement actually being built — a mapping
    ///         lookup would be a second answer to the same question.
    ///     </para>
    ///     <para>
    ///         <see cref="Weasel.Storage.IRevisionedOperation.Revision" /> drives both the SET and the
    ///         guard in the shared numeric operations, so passing it is what makes
    ///         <c>UpdateRevision(doc, 7)</c> store 7 <em>and</em> refuse a backwards write. Zero means
    ///         auto — increment whatever is stored — which is what a plain <c>Store</c> passes, and
    ///         what an <see cref="JasperFx.IRevisioned" /> document that has never been written
    ///         carries.
    ///     </para>
    ///     <para>
    ///         An explicit revision is still copied onto <see cref="JasperFx.IRevisioned.Version" />
    ///         where the document has one, so the member and the guard cannot disagree about what this
    ///         write expects.
    ///     </para>
    /// </remarks>
    private void StoreWithRevision<T>(T document, int? revision, bool ignoreConcurrencyViolation)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        if (revision.HasValue && document is JasperFx.IRevisioned carried)
        {
            carried.Version = revision.Value;
        }

        var storage = StorageFor<T>();
        SeedExpectedVersion(storage, document);

        var operation = storage.Upsert(document, this, TenantId);

        if (operation is Weasel.Storage.IRevisionedOperation revisioned)
        {
            revisioned.IgnoreConcurrencyViolation = ignoreConcurrencyViolation;
        }

        QueueOperation(CaptureExpectedRevision(operation, document, revision));
    }

    /// <summary>
    ///     Carry the expected revision onto the operation that is about to write the document.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <paramref name="revision" /> is the caller's explicit expectation where there was one,
    ///         and null where the caller simply stored. Null falls back to whatever
    ///         <see cref="JasperFx.IRevisioned.Version" /> the document carries, and to zero — auto,
    ///         increment whatever is stored — for a document with no such member. That fallback is the
    ///         whole of what <see cref="Insert{T}" /> and <see cref="Update{T}" /> need, neither having
    ///         an explicit-revision overload.
    ///     </para>
    ///     <para>
    ///         <b>Reading the caller's value off the document instead was fisher#228</b>: it made both
    ///         halves of the mechanism conditional on the document implementing
    ///         <see cref="JasperFx.IRevisioned" />, so a type that opted in through
    ///         <c>Schema.For&lt;T&gt;().UseNumericRevisions()</c> guarded on zero and a stale write
    ///         landed silently.
    ///     </para>
    ///     <para>
    ///         A no-op for every other concurrency mode: only the numeric operations implement
    ///         <see cref="Weasel.Storage.IRevisionedOperation" />, which is also why the mode is read
    ///         off the operation rather than off the mapping — that is the one source which cannot
    ///         disagree with the statement being built.
    ///     </para>
    /// </remarks>
    /// <summary>
    ///     Seed the session's expected version for this write from the version the document itself
    ///     carries, so a guarded write can cross a session boundary (fisher#245).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Without this, Fisher's Guid optimistic concurrency worked only inside one session.</b>
    ///         The guard is fed from <see cref="IStorageSession.Versions" /> — what <em>this</em> session
    ///         read — so a document loaded in one session and stored through another had no entry and
    ///         failed its guard every time. It refused stale writes correctly and refused legitimate ones
    ///         too, which is the whole workflow the feature exists for: load in one request, save in the
    ///         next.
    ///     </para>
    ///     <para>
    ///         <b>This is Marten's <c>storeEntity</c>, and deliberately so</b> — same dispatch, same
    ///         guard on the default value, same two call sites (<c>Store</c> and <c>Update</c>, never
    ///         <c>Insert</c>, which writes a new row and has no stored version to be checked against).
    ///     </para>
    ///     <para>
    ///         <b>The <see cref="Guid.Empty" /> condition is carried for parity and is not observable —
    ///         measured, not assumed.</b> It is what a document that has never been stored carries, and
    ///         the obvious worry is that seeding it would guard a first insert against a version no row
    ///         has. It does not: removing the condition changes no outcome in either direction. A blank
    ///         version over a missing row inserts either way, and a blank version over an existing row
    ///         raises <c>ConcurrencyException</c> either way, because an expectation of
    ///         <c>Guid.Empty</c> matches no stored version. It stays because Marten's dispatch has it
    ///         and because recording an expectation that means "none" is worth avoiding — but no test
    ///         here pins it, deliberately, rather than a test being written that would pass with it
    ///         gone.
    ///     </para>
    ///     <para>
    ///         The numeric half needs nothing here: <see cref="CaptureExpectedRevision" /> already reads
    ///         the document, which is why revisions crossed sessions while Guid versions did not. There
    ///         is no mapped-revision route to miss either — <c>DocumentMetadataExpression&lt;T&gt;</c>
    ///         exposes no <c>Revision</c>, so <see cref="JasperFx.IRevisioned" /> is the only way to
    ///         declare one.
    ///     </para>
    /// </remarks>
    private void SeedExpectedVersion<T>(Weasel.Storage.IDocumentStorage<T> storage, T document)
        where T : notnull
    {
        if (storage.MappedVersionFor(document) is Guid version && version != Guid.Empty)
        {
            storage.Store(this, document, version);
            return;
        }

        storage.Store(this, document);
    }

    /// <summary>
    ///     Store <paramref name="document" /> the way a projection stores its snapshot — for
    ///     <c>Advanced.RebuildSingleStreamAsync</c>, which rebuilds one outside the daemon.
    /// </summary>
    /// <remarks>
    ///     A numeric-revisioned <see cref="JasperFx.IRevisioned" /> document is overwritten carrying the
    ///     stream version the fold stamped on it (fisher#369). An ordinary <c>Store</c> would guard that
    ///     revision against the stored one with the strictly-greater rule, and since fisher#369 the stored
    ///     one IS the stream version — so repairing an intact row would be a <c>ConcurrencyException</c>.
    ///     Everything else goes through <c>Store</c> unchanged.
    /// </remarks>
    internal void StoreProjected<T>(T document) where T : notnull
    {
        var storage = StorageFor<T>();
        var revision = Projections.ProjectedWrites.RevisionCarriedBy(document);

        if (!storage.UseNumericRevisions || revision <= 0)
        {
            Store(document);
            return;
        }

        QueueOperation(Projections.ProjectedWrites.For(storage, document, TenantId, revision));
    }

    private static Weasel.Storage.IStorageOperation CaptureExpectedRevision(
        Weasel.Storage.IStorageOperation operation, object document, int? revision = null)
    {
        if (operation is Weasel.Storage.IRevisionedOperation revisioned)
        {
            revisioned.Revision =
                revision ?? (document is JasperFx.IRevisioned carried ? carried.Version : 0);
        }

        return operation;
    }

    private Linq.FisherQueryProvider? _queryProvider;

    /// <summary>
    ///     Start a LINQ query over a document type.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The provider is cached per session because it holds the session, and the session's
    ///         single connection is what lets a query inside a unit of work see that unit of work's
    ///         own writes.
    ///     </para>
    ///     <para>
    ///         Built through <c>LazilyCreate</c> rather than by <c>??=</c>, because the async daemon
    ///         drives one session from several threads and a projection slice that reads before it
    ///         writes — marten#4667's shape — comes through here. Two providers is not merely
    ///         wasteful: since fisher#179 a provider holds the cached config-only halves of query
    ///         construction, so a discarded one silently halves that cache.
    ///     </para>
    /// </remarks>
    public IQueryable<T> Query<T>() where T : notnull
        => new Linq.FisherQueryable<T>(
            LazilyCreate(ref _queryProvider, () => new Linq.FisherQueryProvider(this)));

    /// <inheritdoc cref="Store{T}" />
    public void Store<T>(params T[] documents) where T : notnull
    {
        foreach (var document in documents)
        {
            Store(document);
        }
    }

    /// <summary>
    ///     Queue a document to be inserted, failing on the next <c>SaveChangesAsync</c> if a row with
    ///     the same identity already exists.
    /// </summary>
    public void Insert<T>(T document) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        var storage = StorageFor<T>();
        storage.Store(this, document);

        QueueOperation(CaptureExpectedRevision(storage.Insert(document, this, TenantId), document));
    }

    /// <summary>
    ///     Queue a document to be updated, failing on the next <c>SaveChangesAsync</c> if no row with
    ///     that identity exists.
    /// </summary>
    public void Update<T>(T document) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        var storage = StorageFor<T>();
        SeedExpectedVersion(storage, document);

        QueueOperation(CaptureExpectedRevision(storage.Update(document, this, TenantId), document));
    }

    /// <summary>
    ///     Queue a document for deletion. Whether that removes the row or flags it is the mapping's
    ///     <c>DeleteStyle</c>; the storage answers with the right operation either way.
    /// </summary>
    /// <remarks>
    ///     Ejected from the identity map in both cases: a soft-deleted document is invisible to every
    ///     read, so a session that kept handing back the instance it just deleted would be the only
    ///     place it still existed.
    /// </remarks>
    public void Delete<T>(T document) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        var storage = StorageFor<T>();
        QueueOperation(storage.DeleteForDocument(document, TenantId));
        storage.Eject(this, document);
    }

    /// <summary>
    ///     Queue the document with this identity for deletion, whether or not it is loaded.
    /// </summary>
    public void Delete<T>(Guid id) where T : notnull => DeleteById<T, Guid>(id, hard: false);

    /// <inheritdoc cref="Delete{T}(Guid)" />
    public void Delete<T>(string id) where T : notnull => DeleteById<T, string>(id, hard: false);

    /// <inheritdoc cref="Delete{T}(Guid)" />
    public void Delete<T>(int id) where T : notnull => DeleteById<T, int>(id, hard: false);

    /// <inheritdoc cref="Delete{T}(Guid)" />
    public void Delete<T>(long id) where T : notnull => DeleteById<T, long>(id, hard: false);

    /// <summary>
    ///     Queue a document to be removed outright, even if its type is soft-deleted.
    /// </summary>
    public void HardDelete<T>(T document) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        var storage = StorageFor<T>();
        QueueOperation(storage.HardDeleteForDocument(document, TenantId));
        storage.Eject(this, document);
    }

    /// <inheritdoc cref="HardDelete{T}(T)" />
    public void HardDelete<T>(Guid id) where T : notnull => DeleteById<T, Guid>(id, hard: true);

    /// <inheritdoc cref="HardDelete{T}(T)" />
    public void HardDelete<T>(string id) where T : notnull => DeleteById<T, string>(id, hard: true);

    /// <inheritdoc cref="HardDelete{T}(T)" />
    public void HardDelete<T>(int id) where T : notnull => DeleteById<T, int>(id, hard: true);

    /// <inheritdoc cref="HardDelete{T}(T)" />
    public void HardDelete<T>(long id) where T : notnull => DeleteById<T, long>(id, hard: true);

    private void DeleteById<T, TId>(TId id, bool hard) where T : notnull where TId : notnull
    {
        if (StorageFor<T>() is not Weasel.Storage.IDocumentStorage<T, TId> storage)
        {
            DeleteByCoercedId<T>(id, hard);
            return;
        }

        QueueOperation(hard ? storage.HardDeleteForId(id, TenantId) : storage.DeleteForId(id, TenantId));
        storage.EjectById(this, id);

        // Both, and they are not the same thing: the map decides what a later load hands back, the
        // tracker decides what the next commit writes. A tracker left behind would detect the deleted
        // document as unchanged, which is harmless, or as changed if the caller mutates it — and then
        // resurrect the row the caller just deleted.
        storage.RemoveDirtyTracker(this, id);
    }

    /// <summary>
    ///     A delete by an id whose type is not the one the storage is keyed on: the raw value of a strong-typed id, or
    ///     an <c>int</c> for a <c>long</c>-keyed document (fisher#809).
    /// </summary>
    /// <remarks>
    ///     A strong-typed id's storage is keyed by the wrapper, so <c>Delete&lt;T&gt;(Guid)</c> used to fail its cast
    ///     to <c>IDocumentStorage&lt;T, Guid&gt;</c> with an <see cref="InvalidCastException" /> before anything was
    ///     queued. The id is brought to the storage's own type the way <c>LoadAsync&lt;T&gt;(object)</c> brings it,
    ///     and the identity map and the change tracker are handed that same key: the map is keyed by the wrapper, so
    ///     ejecting the raw value would leave the deleted instance in it.
    /// </remarks>
    private void DeleteByCoercedId<T>(object id, bool hard) where T : notnull
    {
        var key = CoerceIdentity<T>(Options.Schema.MappingFor(typeof(T)).IdType, id, "delete");
        var storage = StorageFor<T>();

        QueueOperation(((IFisherDocumentStorage)storage).DeleteForObjectId(key, TenantId, hard));
        storage.EjectById(this, key);
        storage.RemoveDirtyTracker(this, key);
    }

    // ---- ejection (fisher#31) ----

    /// <summary>
    ///     Remove a document from this session entirely: out of the identity map, out of the change
    ///     trackers, and out of the queued writes it has not committed yet.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Worth having with or without an identity map, because of the third clause: without it
    ///         there is no way to unqueue one document's write once <c>Store</c> has been called. The
    ///         match is by <b>reference</b>, so ejecting one instance does not unqueue a different
    ///         instance of the same document — which is the whole distinction the identity map exists
    ///         to make.
    ///     </para>
    ///     <para>
    ///         An eject does not touch the database, so a document already committed stays committed.
    ///     </para>
    /// </remarks>
    public void Eject<T>(T document) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        StorageFor<T>().Eject(this, document);

        RemoveOperations(operation => operation is Weasel.Storage.IDocumentStorageOperation stored
                                      && ReferenceEquals(stored.Document, document));

        RemoveChangeTrackers(tracker => ReferenceEquals(tracker.Document, document));
    }

    /// <summary>
    ///     Take a document out of this session's identity map only, leaving its queued writes and its change
    ///     tracker alone.
    /// </summary>
    /// <remarks>
    ///     marten#6513: what <c>ProjectLatest</c> does with the tracked Inline document it folded onto, matching
    ///     Marten's <c>EjectFoldedInstance</c>, which calls only <c>storage.Eject</c>. A <c>Store()</c> of that document
    ///     still pending stays queued, and the inline projection's write at the commit lands after it. In a
    ///     dirty-tracked session the change tracker stays too, as Marten's does; the change trackers are swept before
    ///     the inline projection runs, so whatever they detect is overwritten the same way.
    /// </remarks>
    internal void LetGoOfTrackedDocument<T>(T document) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(document);

        StorageFor<T>().Eject(this, document);
    }

    /// <summary>
    ///     The <typeparamref name="T" /> this session's identity map already holds under <paramref name="id" />, or
    ///     null. Never reads the database.
    /// </summary>
    /// <remarks>
    ///     marten#6507: <c>ProjectLatest</c> of an Inline aggregate folds the pending events onto the snapshot document
    ///     the session tracks, as Marten does, and then lets go of it (<see cref="LetGoOfTrackedDocument{T}" />). A raw
    ///     stream id is coerced to the document's id type the way <see cref="LoadAsync{T}(object,CancellationToken)" />
    ///     coerces it, so a strong-typed aggregate is found by its stream's Guid. An id the document cannot be keyed by
    ///     finds nothing. Every entry of the map is searched, because a hierarchy keys its map by the base type.
    /// </remarks>
    internal T? TrackedDocument<T>(object id) where T : class
    {
        if (SessionOptions.Tracking == DocumentTracking.None || _itemMap is null || _itemMap.Count == 0
            || !Options.Schema.HasMappingFor(typeof(T)))
        {
            return null;
        }

        var idType = Options.Schema.MappingFor(typeof(T)).IdType;
        object key;
        try
        {
            key = CoerceIdentity<T>(idType, id);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        foreach (var raw in _itemMap.Values)
        {
            if (raw is System.Collections.IDictionary entries && entries.Contains(key) && entries[key] is T document)
            {
                return document;
            }
        }

        return null;
    }

    /// <inheritdoc cref="Eject{T}" />
    /// <remarks>
    ///     <para>
    ///         The identity map is keyed by the type its storage was resolved for, which for a document
    ///         hierarchy is the <em>base</em> — every sub-class shares one table and one map. So this
    ///         cannot simply drop the entry under <paramref name="type" />: ejecting one sub-class has
    ///         to leave its siblings mapped. Entries are therefore tested individually against the type
    ///         wherever the map's own key is not exactly it, which handles a hierarchy without knowing
    ///         it is one.
    ///     </para>
    /// </remarks>
    public void EjectAllOfType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        foreach (var (mapped, raw) in ItemMap.ToArray())
        {
            if (mapped == type)
            {
                ItemMap.Remove(mapped);
                continue;
            }

            if (raw is not System.Collections.IDictionary entries)
            {
                continue;
            }

            foreach (var key in entries.Keys.Cast<object>().Where(x => type.IsInstanceOfType(entries[x])).ToArray())
            {
                entries.Remove(key);
            }
        }

        RemoveOperations(operation => operation is Weasel.Storage.IDocumentStorageOperation stored
                                      && type.IsInstanceOfType(stored.Document));

        RemoveChangeTrackers(tracker => type.IsInstanceOfType(tracker.Document));
    }

    /// <summary>
    ///     Drop every queued operation — document writes, deletions, raw SQL, appended events and the
    ///     DCB boundaries guarding them — without touching the identity map.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The identity map deliberately survives, as it does on Marten: this abandons a unit of
    ///         work, not the session's knowledge of what it has read.
    ///     </para>
    ///     <para>
    ///         <b>The change trackers do not survive</b>, which looks like an exception to that and is
    ///         not: a tracker is a queued write that has not been asked for yet. Leaving them would make
    ///         "drop every pending change" write the loaded documents anyway at the next commit.
    ///     </para>
    ///     <para>
    ///         Pending DCB boundaries go too. A boundary asserts that no matching event has landed since
    ///         it was read, and it is only meaningful as a guard on the appends being dropped here —
    ///         keeping it would fail a later commit on behalf of a unit of work that no longer exists.
    ///     </para>
    /// </remarks>
    public void EjectAllPendingChanges()
    {
        TakePendingOperations();
        Events.ClearPendingStreams();
        ClearBoundaries();
        _changeTrackers?.Clear();
    }

    /// <summary>
    ///     Queue every document matching the predicate for deletion, without loading any of them.
    /// </summary>
    public void DeleteWhere<T>(Expression<Func<T, bool>> predicate) where T : notnull
    {
        var storage = StorageFor<T>();
        var fisher = (IFisherDocumentStorage)storage;

        // A soft delete guards on is_deleted = 0 for the same reason the by-id form does: deleting an
        // already-deleted document must not move its deleted_at forward.
        QueueOperation(new DocumentWhereOperation(storage.DeleteFragment, typeof(T),
            ParsePredicate(predicate), TenantArgument(fisher), GuardFor(fisher, SoftDelete.NotDeletedSql),
            OperationRole.Deletion));
    }

    /// <inheritdoc cref="DeleteWhere{T}" />
    public void HardDeleteWhere<T>(Expression<Func<T, bool>> predicate) where T : notnull
    {
        var storage = StorageFor<T>();

        QueueOperation(new DocumentWhereOperation(storage.HardDeleteFragment, typeof(T),
            ParsePredicate(predicate), TenantArgument((IFisherDocumentStorage)storage), guard: null,
            OperationRole.Deletion));
    }

    /// <summary>
    ///     Bring every soft-deleted document matching the predicate back.
    /// </summary>
    public void UndoDeleteWhere<T>(Expression<Func<T, bool>> predicate) where T : notnull
    {
        var storage = StorageFor<T>();
        var fisher = (IFisherDocumentStorage)storage;

        if (fisher.DeleteStyle != DeleteStyle.SoftDelete)
        {
            throw new InvalidOperationException(
                $"'{typeof(T).Name}' is not configured for soft deletes, so a delete removed the row "
                + "and there is nothing to undo. Mark it with [SoftDeleted], implement ISoftDeleted, or "
                + "call StoreOptions.Schema.For<T>().SoftDeleted().");
        }

        // Guarded on the rows that are actually deleted, so an undelete never touches a live row's
        // last_modified or races a concurrent write to one.
        QueueOperation(new DocumentWhereOperation(fisher.UndeleteFragment!, typeof(T),
            ParsePredicate(predicate), TenantArgument(fisher), SoftDelete.DeletedSql,
            OperationRole.Update));
    }

    /// <summary>
    ///     Translate a criteria-based operation's predicate through the same LINQ layer
    ///     <c>Query&lt;T&gt;()</c> uses, so the two agree about what a predicate means.
    /// </summary>
    private ISqlFragment ParsePredicate<T>(Expression<Func<T, bool>> predicate) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(predicate);

        var mapping = Options.Schema.For<T>().Mapping;

        var parsed = new Linq.Parsing.WhereClauseParser(new Linq.Members.MemberFactory(Options, mapping))
            .Parse(predicate.Body);

        // fisher#790 (DocumentHierarchyCompliance): a sub-class shares its hierarchy's table, so a criteria
        // operation on it narrows to the sub-class's rows exactly as Query<TSubClass>() does. DeleteWhere<TSubClass>
        // used to reach every matching row of the hierarchy.
        var root = Options.Schema.MappingFor(typeof(T));
        if (root.IsHierarchy && typeof(T) != root.DocumentType)
        {
            return new Linq.SqlGeneration.CompoundWhereFragment("and", parsed,
                new Linq.SqlGeneration.LiteralSqlFragment(Storage.DocumentHierarchy.FilterSqlFor(root, typeof(T))));
        }

        return parsed;
    }

    /// <summary>The tenant to scope by, or null on a single-tenant table that has no column for it.</summary>
    private string? TenantArgument(IFisherDocumentStorage storage) => storage.IsConjoined ? TenantId : null;

    private static string? GuardFor(IFisherDocumentStorage storage, string guard)
        => storage.DeleteStyle == DeleteStyle.SoftDelete ? guard : null;

    /// <summary>
    ///     Load a document by its identity, or null when there is none.
    /// </summary>
    public Task<T?> LoadAsync<T>(Guid id, CancellationToken token = default) where T : notnull
        => LoadByIdAsync<T, Guid>(id, token);

    /// <inheritdoc cref="LoadAsync{T}(Guid,CancellationToken)" />
    public Task<T?> LoadAsync<T>(string id, CancellationToken token = default) where T : notnull
        => LoadByIdAsync<T, string>(id, token);

    /// <inheritdoc cref="LoadAsync{T}(Guid,CancellationToken)" />
    public Task<T?> LoadAsync<T>(int id, CancellationToken token = default) where T : notnull
        => LoadByIdAsync<T, int>(id, token);

    /// <inheritdoc cref="LoadAsync{T}(Guid,CancellationToken)" />
    public Task<T?> LoadAsync<T>(long id, CancellationToken token = default) where T : notnull
        => LoadByIdAsync<T, long>(id, token);

    /// <inheritdoc cref="IDocumentSession.LoadAsync{T,TId}" />
    public Task<T?> LoadAsync<T, TId>(TId id, CancellationToken token = default)
        where T : notnull where TId : notnull
        => LoadByIdAsync<T, TId>(id, token);

    /// <inheritdoc cref="IQuerySession.LoadAsync{T}(object,CancellationToken)" />
    public Task<T?> LoadAsync<T>(object id, CancellationToken token = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(id);

        var idType = Options.Schema.MappingFor(typeof(T)).IdType;

        return LoadByUntypedIdAsync<T>(idType, CoerceIdentity<T>(idType, id), token);
    }

    /// <summary>
    ///     Bring a loosely-typed identity to the exact type this document's storage is keyed on.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Three shapes, and the first is by far the common one — a caller holding the document's
    ///         real identity in an <c>object</c>-typed local, which is what the contract's own member is
    ///         for. The wrapper case is what makes a strong-typed identity reachable from a raw stream
    ///         id, and it is the one an implementation that assumed a wrapper would get backwards.
    ///     </para>
    ///     <para>
    ///         <b>The numeric case is a real convenience rather than a courtesy.</b> An untyped integer
    ///         literal is an <c>int</c>, so <c>LoadAsync&lt;Order&gt;((object)1)</c> against a
    ///         <c>long</c>-keyed document would otherwise be refused for a difference the caller cannot
    ///         see. It is deliberately narrow — integral widening only, through the identity types
    ///         Fisher actually supports — rather than a general <c>Convert.ChangeType</c>, which would
    ///         happily turn the string "12" into an id and hide a genuine mistake.
    ///     </para>
    /// </remarks>
    private object CoerceIdentity<T>(Type idType, object id, string verb = "load") where T : notnull
    {
        if (idType.IsInstanceOfType(id))
        {
            return id;
        }

        // A raw value for a wrapper-keyed document. StrongTypedId is what knows how to build one, and
        // going through it is what keeps this agreeing with how the identity was discovered.
        if (Storage.StrongTypedId.TryResolve(idType, out var valueType)
            && valueType.SimpleType.IsInstanceOfType(id))
        {
            return valueType.Ctor is not null
                ? valueType.Ctor.Invoke([id])
                : valueType.Builder!.Invoke(null, [id])!;
        }

        if (id is int or long && (idType == typeof(int) || idType == typeof(long)))
        {
            return Convert.ChangeType(id, idType);
        }

        throw new InvalidOperationException(
            $"Cannot {verb} a {typeof(T).FullName} by an identity of type {id.GetType().FullName}: the "
            + $"document is keyed on {idType.FullName}.");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, Type), MethodInfo>
        LoadByUntypedId = new();

    /// <summary>
    ///     Dispatch to <see cref="LoadByIdAsync{T,TId}" /> for an identity type only known at runtime.
    /// </summary>
    /// <remarks>
    ///     The closed method is cached per <c>(document, identity)</c> pair, because the reflection is
    ///     the only thing this overload costs over a typed one and it is the same pair every time.
    /// </remarks>
    private Task<T?> LoadByUntypedIdAsync<T>(Type idType, object id, CancellationToken token)
        where T : notnull
    {
        var method = LoadByUntypedId.GetOrAdd((typeof(T), idType), static key =>
            typeof(FisherSession)
                .GetMethod(nameof(LoadByIdAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(key.Item1, key.Item2));

        return (Task<T?>)method.Invoke(this, [id, token])!;
    }

    private async Task<T?> LoadByIdAsync<T, TId>(TId id, CancellationToken token)
        where T : notnull where TId : notnull
    {
        await EnsureDocumentTableForReadAsync(typeof(T), token).ConfigureAwait(false);

        if (readsAcrossTenantScope<T>())
        {
            return await Linq.QueryableExtensions
                .FirstOrDefaultAsync(Query<T>().Where(ByIdPredicate<T, TId>(id)), token).ConfigureAwait(false);
        }

        return await ((Weasel.Storage.IDocumentStorage<T, TId>)StorageFor<T>())
            .LoadAsync(id, this, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Load several documents by identity. Missing ids are simply absent from the result, which is
    ///     therefore not necessarily as long as the input.
    /// </summary>
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(params Guid[] ids) where T : notnull
        => LoadManyByIdAsync<T, Guid>(ids, CancellationToken.None);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(params string[] ids) where T : notnull
        => LoadManyByIdAsync<T, string>(ids, CancellationToken.None);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(params int[] ids) where T : notnull
        => LoadManyByIdAsync<T, int>(ids, CancellationToken.None);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(params long[] ids) where T : notnull
        => LoadManyByIdAsync<T, long>(ids, CancellationToken.None);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params Guid[] ids) where T : notnull
        => LoadManyByIdAsync<T, Guid>(ids, token);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params string[] ids) where T : notnull
        => LoadManyByIdAsync<T, string>(ids, token);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params int[] ids) where T : notnull
        => LoadManyByIdAsync<T, int>(ids, token);

    /// <inheritdoc cref="LoadManyAsync{T}(Guid[])" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T>(CancellationToken token, params long[] ids) where T : notnull
        => LoadManyByIdAsync<T, long>(ids, token);

    /// <inheritdoc cref="IDocumentSession.LoadManyAsync{T,TId}" />
    public Task<IReadOnlyList<T>> LoadManyAsync<T, TId>(TId[] ids, CancellationToken token = default)
        where T : notnull where TId : notnull
        => LoadManyByIdAsync<T, TId>(ids, token);

    /// <remarks>
    ///     jasperfx#930. ⚠️ Fisher's own <c>LoadManyAsync</c> overloads take a <c>params</c> array, which
    ///     does not implement the contract's <c>IEnumerable</c> members — so without these two the call
    ///     binds to the default, which is correct and loads one id at a time. That is the
    ///     non-covariance near-miss <c>Events</c> and <c>PendingStreams</c> carry, one member over:
    ///     delete these and Fisher still compiles and still passes, just N statements slower. Repeats
    ///     are collapsed here because the contract says so and the <c>json_each</c> match would
    ///     otherwise hand the same row back once per repeat.
    /// </remarks>
    Task<IReadOnlyList<T>> JasperFx.Events.Documents.IDocumentReadOperations.LoadManyAsync<T>(IEnumerable<Guid> ids, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return LoadManyByIdAsync<T, Guid>(ids.Distinct().ToArray(), token);
    }

    /// <inheritdoc cref="JasperFx.Events.Documents.IDocumentReadOperations.LoadManyAsync{T}(IEnumerable{Guid},CancellationToken)" />
    Task<IReadOnlyList<T>> JasperFx.Events.Documents.IDocumentReadOperations.LoadManyAsync<T>(IEnumerable<string> ids, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return LoadManyByIdAsync<T, string>(ids.Distinct().ToArray(), token);
    }

    private async Task<IReadOnlyList<T>> LoadManyByIdAsync<T, TId>(TId[] ids, CancellationToken token)
        where T : notnull where TId : notnull
    {
        await EnsureDocumentTableForReadAsync(typeof(T), token).ConfigureAwait(false);

        // No ids, no statement. Fisher's own storages used to short-circuit this; Weasel's lightweight
        // base (fisher#465) does not, so the guard lives here, where the empty array arrives.
        if (ids.Length == 0)
        {
            return Array.Empty<T>();
        }

        if (readsAcrossTenantScope<T>())
        {
            return await Linq.QueryableExtensions
                .ToListAsync(Query<T>().Where(ByIdsPredicate<T, TId>(ids)), token).ConfigureAwait(false);
        }

        return await ((Weasel.Storage.IDocumentStorage<T, TId>)StorageFor<T>())
            .LoadManyAsync(ids, this, token).ConfigureAwait(false);
    }

    // ---- existence, plans and diagnostics (fisher#37) ----

    public Task<bool> CheckExistsAsync<T>(Guid id, CancellationToken token = default) where T : notnull
        => CheckExistsAsync<T, Guid>(id, token);

    public Task<bool> CheckExistsAsync<T>(string id, CancellationToken token = default) where T : notnull
        => CheckExistsAsync<T, string>(id, token);

    public Task<bool> CheckExistsAsync<T>(int id, CancellationToken token = default) where T : notnull
        => CheckExistsAsync<T, int>(id, token);

    public Task<bool> CheckExistsAsync<T>(long id, CancellationToken token = default) where T : notnull
        => CheckExistsAsync<T, long>(id, token);

    /// <remarks>
    ///     Routed through the same LINQ path <c>Query&lt;T&gt;()</c> uses rather than through a
    ///     hand-written <c>select 1 from … where id = ?</c>. That is what makes it carry the tenant
    ///     filter, the soft-delete filter and a hierarchy discriminator without any of them being
    ///     restated here — the three implicit filters fisher#51 established have to be applied in one
    ///     place, and this is a fourth caller that would otherwise have to remember all of them.
    /// </remarks>
    private Task<bool> CheckExistsAsync<T, TId>(TId id, CancellationToken token)
        where T : notnull where TId : notnull
        => Linq.QueryableExtensions.AnyAsync(Query<T>().Where(ByIdPredicate<T, TId>(id)), token);

    /// <summary>
    ///     fisher#665: whether a load by id of <typeparamref name="T" /> reads across this session's tenant
    ///     scope rather than its own tenant.
    /// </summary>
    /// <remarks>
    ///     The closed-shape load SQL is fixed to one tenant, so such a load goes through LINQ with an id
    ///     predicate instead. That gives it the same tenant, soft-delete and hierarchy filters a query gets,
    ///     as <see cref="CheckExistsAsync{T,TId}" /> already does. If two tenants in one file share an id,
    ///     <c>LoadAsync</c> returns one of them, as Marten's does.
    /// </remarks>
    private bool readsAcrossTenantScope<T>() where T : notnull
        => TenantScope is not null && Options.Schema.MappingFor(typeof(T)).IsConjoined;

    /// <summary>
    ///     <c>x =&gt; ids.Contains(x.Id)</c>, for the identity member as <see cref="ByIdPredicate{T,TId}" />
    ///     builds it. A large set binds as one JSON array (fisher#372), as <c>LoadManyAsync</c> does.
    /// </summary>
    private System.Linq.Expressions.Expression<Func<T, bool>> ByIdsPredicate<T, TId>(TId[] ids)
        where T : notnull where TId : notnull
    {
        var mapping = Options.Schema.MappingFor(typeof(T));
        var parameter = System.Linq.Expressions.Expression.Parameter(typeof(T), "x");
        var idMember = System.Linq.Expressions.Expression.PropertyOrField(parameter, mapping.IdMember.Name);

        // The closed method straight from the delegate, so nothing is made generic at runtime.
        var contains = ((Func<IEnumerable<TId>, TId, bool>)Enumerable.Contains).Method;
        System.Linq.Expressions.Expression member = idMember.Type == typeof(TId)
            ? idMember
            : System.Linq.Expressions.Expression.Convert(idMember, typeof(TId));

        return System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(
            System.Linq.Expressions.Expression.Call(contains,
                System.Linq.Expressions.Expression.Constant(ids, typeof(IEnumerable<TId>)), member),
            parameter);
    }

    /// <summary>
    ///     <c>x =&gt; x.Id == id</c>, built for whichever member the mapping calls the identity.
    /// </summary>
    private System.Linq.Expressions.Expression<Func<T, bool>> ByIdPredicate<T, TId>(TId id)
        where T : notnull where TId : notnull
    {
        var mapping = Options.Schema.MappingFor(typeof(T));
        var parameter = System.Linq.Expressions.Expression.Parameter(typeof(T), "x");
        var idMember = System.Linq.Expressions.Expression.PropertyOrField(parameter, mapping.IdMember.Name);

        return System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(
            System.Linq.Expressions.Expression.Equal(idMember,
                System.Linq.Expressions.Expression.Constant(id, idMember.Type)),
            parameter);
    }

    public Task<string?> LoadJsonAsync<T>(Guid id, CancellationToken token = default) where T : notnull
        => LoadJsonAsync<T, Guid>(id, token);

    public Task<string?> LoadJsonAsync<T>(string id, CancellationToken token = default) where T : notnull
        => LoadJsonAsync<T, string>(id, token);

    public Task<string?> LoadJsonAsync<T>(int id, CancellationToken token = default) where T : notnull
        => LoadJsonAsync<T, int>(id, token);

    public Task<string?> LoadJsonAsync<T>(long id, CancellationToken token = default) where T : notnull
        => LoadJsonAsync<T, long>(id, token);

    /// <remarks>
    ///     Through the LINQ path for the same reason <see cref="CheckExistsAsync{T,TId}" /> is: it
    ///     inherits the tenant, soft-delete and hierarchy filters rather than restating them.
    /// </remarks>
    private async Task<string?> LoadJsonAsync<T, TId>(TId id, CancellationToken token)
        where T : notnull where TId : notnull
    {
        var rows = await ((Linq.FisherQueryProvider)Query<T>().Provider)
            .JsonRowsAsync<T>(Query<T>().Where(ByIdPredicate<T, TId>(id)).Expression, "data", 1, token)
            .ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    // ---- patching (fisher#35) ----

    public JasperFx.Events.IPatchExpression<T> Patch<T>(Guid id) where T : notnull => PatchById<T, Guid>(id);

    public JasperFx.Events.IPatchExpression<T> Patch<T>(string id) where T : notnull => PatchById<T, string>(id);

    public JasperFx.Events.IPatchExpression<T> Patch<T>(int id) where T : notnull => PatchById<T, int>(id);

    public JasperFx.Events.IPatchExpression<T> Patch<T>(long id) where T : notnull => PatchById<T, long>(id);

    public JasperFx.Events.IPatchExpression<T> Patch<T>(Expression<Func<T, bool>> predicate) where T : notnull
        => PatchWhere<T>(ParsePredicate(predicate));

    private JasperFx.Events.IPatchExpression<T> PatchById<T, TId>(TId id)
        where T : notnull where TId : notnull
        => PatchWhere<T>(new Linq.SqlGeneration.ComparisonFilter("id",
            "=", Storage.SqliteStorageDialect<TId>.ToDatabaseValue(id)));

    private JasperFx.Events.IPatchExpression<T> PatchWhere<T>(Weasel.Core.SqlGeneration.ISqlFragment where)
        where T : notnull
    {
        var mapping = Options.Schema.MappingFor(typeof(T));
        var operation = new Patching.PatchOperation(mapping, where,
            mapping.IsConjoined ? TenantId : null);

        QueueOperation(operation);

        return new Patching.PatchExpression<T>(
            new Linq.Members.MemberFactory(Options, mapping), FisherSerializer, operation);
    }

    public Task<T> QueryByPlanAsync<T>(Batching.IQueryPlan<T> plan, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return plan.Fetch(this, token);
    }

    public string ToSql<T>(IQueryable<T> queryable) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(queryable);

        return queryable.Provider is Linq.FisherQueryProvider provider
            ? provider.ToSql<T>(queryable.Expression)
            : throw new InvalidOperationException(
                "ToSql only works on a query created by this session's Query<T>().");
    }
}
