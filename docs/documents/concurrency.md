# Optimistic Concurrency

Two styles, and they are **alternatives**: a type carries one column or the other. Declaring both is
refused at configuration time rather than letting the storage descriptor pick one silently.

| | Column | Guard |
| :--- | :--- | :--- |
| Guid version | `guid_version` | The stored version must equal the one you loaded |
| Numeric revision | `revision` | The supplied revision must be **strictly greater** than the stored one |

## Guid versions

<!-- snippet: sample_documents_optimistic_concurrency -->
<a id='snippet-sample_documents_optimistic_concurrency'></a>
```cs
opts.Schema.For<VersionedOrder>().UseOptimisticConcurrency();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L223-L225' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_optimistic_concurrency' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or store-wide with `opts.Policies.AllDocumentsUseOptimisticConcurrency()`.

Or by implementing `IVersioned`:

<!-- snippet: sample_documents_versioned -->
<a id='snippet-sample_documents_versioned'></a>
```cs
public class VersionedOrder : JasperFx.Metadata.IVersioned
{
    public Guid Id { get; set; }
    public Guid Version { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L93-L99' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_versioned' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
`IVersioned` **turns optimistic concurrency on**, as on both siblings — with it off the column is
neither written nor read, so mapping a member onto it would mean nothing. The converse does not hold:
`UseOptimisticConcurrency()` alone maps nothing, because there is no member named.
:::

A losing write throws `ConcurrencyException` at `SaveChangesAsync`.

::: tip
How the guard is read is worth knowing: the upsert carries a `where` on the version and ends
`RETURNING id`, and when the guard does not match SQLite returns **no row** and leaves the row
untouched — which is exactly what the operation's postprocessing reads as a concurrency failure.
Verified against SQLite 3.51 before anything was built on it.
:::

## Numeric revisions

<!-- snippet: sample_documents_numeric_revisions -->
<a id='snippet-sample_documents_numeric_revisions'></a>
```cs
opts.Schema.For<RevisionedOrder>().UseNumericRevisions();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L227-L229' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_numeric_revisions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or by implementing `JasperFx.IRevisioned`:

<!-- snippet: sample_documents_revisioned -->
<a id='snippet-sample_documents_revisioned'></a>
```cs
public class RevisionedOrder : IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L101-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_revisioned' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

```cs
session.Store(doc, revision: 4);       // fails unless 4 > the stored revision
session.UpdateRevision(doc, 4);
session.TryUpdateRevision(doc, 4);     // no exception if it loses
```

`0` means **auto** — increment whatever is stored.

::: tip
**The two routes behave identically, but a DSL-configured type has no `Version` member to carry an
expectation on.** So for one of those a plain `Store(doc)` always means auto, and guarding a write
means naming the revision: `UpdateRevision(doc, 4)`. For an `IRevisioned` type the member is both the
expectation and where the new revision is written back, which is what makes `Store(doc)` guard on its
own — the sharp edge below.
:::

### The sharp edge

::: warning
The semantics are Marten's, deliberately, and they have a sharp edge. `Store` passes the document's
own `Version` as the expected revision, and the guard requires it to be **strictly greater** than the
stored one.

So re-storing an instance that still carries the revision it was written at is a
`ConcurrencyException`, **not** an increment. The way forward is `UpdateRevision(doc, Version + 1)`,
or resetting `Version` to 0 for auto.
:::

Polecat diverged to an equality rule for its own pipeline's parity; following it here would mean
writing SQL the shared operations do not describe, and would silently disagree with Marten about what
an explicit revision means.

### The revision is always read back

Even when no member is mapped to it — asymmetric with a Guid version, which is dropped from the
query-only projection.

That is on purpose: the revision you will guard the *next* write with is the one the database just
computed, so a read that withheld it would leave every explicit store guessing.

::: tip
The column is INTEGER, and that is load-bearing. A TEXT affinity would sort revision 10 below
revision 9 and turn the "must be greater" guard into nonsense.
:::

### A projected document's revision is its stream version

When a projection maintains an `IRevisioned` document, the stored revision is the version the events
put it at, as on Marten and Polecat. For a single-stream projection that is the stream version, and
for a multi-stream projection it is the last event's sequence. `LoadAsync` and a LINQ
`Select(x => x.Version)` return the same number, so you can check `(Id, Version)` to see whether a
projected document changed before loading all of it. `Advanced.RebuildSingleStreamAsync` writes the
same revision.

Fisher 1.14.0 and earlier counted writes in that column instead: one save of two events stored revision 1, while the document
body said 2.

## Deleting at an expected version <Badge type="tip" text="New in 2.5" />

`Delete()` removes a document whatever version it is at. `DeleteExpectedVersion` and `DeleteExpectedRevision`
delete it only while it is still at the version or revision you read, which closes the gap between reading a
document and deciding to delete it:

<!-- snippet: sample_fisher_delete_expected_version -->
<a id='snippet-sample_fisher_delete_expected_version'></a>
```cs
await using (var session = _store.LightweightSession())
{
    // Deletes the document only if it is still at the version that was read. Otherwise the
    // whole save fails with a ConcurrencyException and nothing is deleted
    session.DeleteExpectedVersion<GuardedNet>(doc.Id, version);

    await session.SaveChangesAsync(Token);
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documents/delete_expected_version.cs#L185-L194' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_delete_expected_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fisher_delete_expected_revision -->
<a id='snippet-sample_fisher_delete_expected_revision'></a>
```cs
await using (var session = _store.LightweightSession())
{
    // Deletes the document only while its revision still equals 1
    session.DeleteExpectedRevision<RevisedNet>(doc.Id, 1);

    await session.SaveChangesAsync(Token);
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documents/delete_expected_version.cs#L281-L289' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_delete_expected_revision' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Both take the document itself, or its id as a `Guid`, `string`, `int`, `long` or `object`. A
[strong-typed id](/documents/identity#strong-typed-identities) can be passed as the wrapper or as its value, and
an `int` is accepted for a `long` id.

- **A changed, missing or already deleted row is a failure.** `SaveChangesAsync` throws a
  `JasperFx.ConcurrencyException` and rolls back the whole unit of work, so nothing else in the save is written.
- **A revision is matched on equality**, not "at most": a later or an earlier revision both fail.
- **A soft-deleted type is soft deleted**, as its ordinary `Delete()` is. The version or revision is left as it
  was, and a row that is already marked deleted does not match, so a second soft delete fails.
- **On a conjoined table only the session's tenant's row matches.** A `ForTenant()` scope deletes in its own
  tenant.
- An identity-map or dirty-tracked session forgets the document, as it does for `Delete()`.
- `DeleteExpectedVersion` needs a type that uses Guid versions, and `DeleteExpectedRevision` one that uses numeric
  revisions. Either throws `InvalidOperationException` on a type configured the other way.

The members are on `IDocumentOperations` with default bodies that throw `NotSupportedException`, so a class
outside Fisher that implements the interface still compiles. This is the same API as Marten's and Polecat's.

## Which to use

Guid versions are the safer default and need nothing from the caller. Numeric revisions are worth it
when the revision is part of your API — an HTTP client sending `If-Match: 4` reads better than one
sending a Guid, and `Fisher.AspNetCore` can [serve an ETag from either](/documents/aspnetcore#etags).

## Event stream concurrency

Streams have their own guard. See [Appending Events](/events/appending#optimistic-concurrency), and
[exclusive writes](/events/appending#exclusive-writes) for why `AppendExclusive` holds the whole file's write lock
here rather than one stream's.
