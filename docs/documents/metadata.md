# Fisher Metadata

Fisher records metadata alongside every document. Some columns are always there, and the session
metadata columns and `created_at` are opt-in. All of them can be projected back onto members of the document.

## The columns

| Column | Always? | What it holds |
| :--- | :--- | :--- |
| `last_modified` | yes | When the row was last written, in UTC |
| `dotnet_type` | yes | Assembly-qualified .NET type name |
| `doc_type` | hierarchy | The sub-class discriminator alias |
| `guid_version` | concurrency | The Guid version |
| `revision` | concurrency | The numeric revision |
| `is_deleted`, `deleted_at` | soft delete | |
| `created_at` | opt-in | When the row was first written |
| `correlation_id` | opt-in | The session's correlation id |
| `causation_id` | opt-in | The session's causation id |
| `last_modified_by` | opt-in | The session's `CurrentUserName` (also exposed as `LastModifiedBy`) |
| `headers` | opt-in | The session's headers, as JSON |
| `tenant_id` | tenancy | |

## Enabling and disabling the optional columns

`correlation_id`, `causation_id`, `last_modified_by` and `headers` are off unless a type asks for them
(fisher#682, as Marten 10 decided in marten#6144). They cost every document write and every projection
rebuild. Turn them on for CritterWatch's document explorer filters and saved filter watches, by name, which
is also how `created_at` is enabled:

<!-- snippet: sample_documents_enable_metadata_columns -->
<a id='snippet-sample_documents_enable_metadata_columns'></a>
```cs
opts.Schema.For<AuditedOrder>().Metadata(m =>
{
    m.CreatedAt.Enabled = true;
    m.CorrelationId.Enabled = true;
    m.CausationId.Enabled = true;
    m.LastModifiedBy.Enabled = true;
    m.Headers.Enabled = true;
});
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L234-L243' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_enable_metadata_columns' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

They are filled from the session, so the same request that wrote an event and a document can be
identified from either:

```cs
session.CorrelationId = activity.RootId;
session.CausationId = activity.ParentId;
session.CurrentUserName = "jane";
session.SetHeader("region", "eu-west");
```

::: tip
<Badge type="tip" text="New in 2.4" /> **One timestamp per save.** Every document one `SaveChangesAsync()` writes,
and every patch in it, gets the same `last_modified`, and a document it inserts gets that same instant as its
`created_at`. An update keeps the `created_at` the insert wrote. Before 2.4 both were SQLite's `strftime('now')`,
fixed for one statement only, so documents saved together could be stamped a millisecond apart
([fisher#798](https://github.com/JasperFx/fisher/issues/798)). The timestamp is taken by the session, once per save,
from the application's clock; it was SQLite's clock before, which on one machine is the same clock.
:::

::: tip
`tenant_id` is read-only for a different reason: it is part of the primary key and is bound inline
ahead of the binder loop, so a write binder would be a second writer of a value that already has one.
Enabling its metadata column creates nothing — `MultiTenanted()` does that — so it decides only
whether the value is projected back onto a member.
:::

::: warning
Only the opt-in columns have an `Enabled` flag, and enabling any of the others throws. Whether
`guid_version`, `revision`, `is_deleted` and `deleted_at` exist is already decided by
`UseOptimisticConcurrency()`, `UseNumericRevisions()` and `SoftDeleted()`, and `last_modified` is
always there — so a second flag over any of them would be a knob that silently did nothing.

Turning a column **off** after the same configuration turned it on also throws. A column is created by
the migration, and dropping one that may hold data is a migration rather than a configuration flag. For
the same reason, turning a default column off for a type whose table already has it leaves the column
where it is.
:::

## Mapping metadata onto document members

Every column is written either way; mapping decides whether the value comes back out. There are three
ways to say it, each overriding the one before.

### 1. The JasperFx metadata interfaces

```cs
public class User : ISoftDeleted
{
    public Guid Id { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public class Order : IVersioned
{
    public Guid Id { get; set; }
    public Guid Version { get; set; }
}
```

A document implementing `JasperFx.Metadata.ITracked` has its `CorrelationId`, `CausationId` and
`LastModifiedBy` mapped onto the `correlation_id`, `causation_id` and `last_modified_by` columns, which
enables them. Every save writes the session's values, and a load reads them back over whatever the body
held, so the document always says which unit of work last wrote it.

::: tip
`IVersioned` **turns optimistic concurrency on**, as on both siblings. That is not a liberty: with it
off the `guid_version` column is neither written nor read, so mapping a member onto it would mean
nothing. The converse does not hold — `UseOptimisticConcurrency()` alone maps nothing, because there
is no member named.
:::

### The version guard crosses session boundaries

A mapped version member is not only read back — it is what a **guarded write in a later session**
checks against. Load in one request, save in the next, and the version the document carries is the
expectation the write is guarded on:

```cs
// Request 1
Order order;
await using (var session = store.LightweightSession())
{
    order = await session.LoadAsync<Order>(id);
}

// Request 2 — a different session, and the guard still applies
order.Status = "shipped";
await using (var session = store.LightweightSession())
{
    session.Store(order);
    await session.SaveChangesAsync();   // ConcurrencyException if somebody else moved the row
}
```

Both ways of declaring a version behave identically here, because `IVersioned.Version` is mapped onto
the same column by convention — so a member declared through `Metadata(m => m.Version.MapTo(...))` is
read exactly as the marker interface is.

::: warning
**Before Fisher 1.5.0 this threw** ([#245](https://github.com/JasperFx/fisher/issues/245)). The guard
was fed only from what the *current* session had read, so a document loaded elsewhere had no recorded
expectation and every cross-session write failed — safe about stale writes, and unusable for the
workflow optimistic concurrency exists for. If you worked around it by reloading inside the writing
session, that still works and is now unnecessary.
:::

A successful write moves the instance's own version member on, so the same instance can be stored
again without tripping its own guard. `Insert` is deliberately not guarded — it writes a new row, so
there is no stored version to check against.

The interfaces are resolved through the interface map, not by name, so an explicitly implemented
`ISoftDeleted.Deleted` is found — and a document is free to have a public `Deleted` of its own
meaning something else.

### 2. Attributes

<!-- snippet: sample_documents_metadata_attributes -->
<a id='snippet-sample_documents_metadata_attributes'></a>
```cs
public class AuditedOrder
{
    public Guid Id { get; set; }

    [VersionMetadata] public Guid Version { get; set; }
    [LastModifiedMetadata] public DateTimeOffset UpdatedAt { get; set; }
    [CreatedAtMetadata] public DateTimeOffset CreatedAt { get; set; }
    [CorrelationIdMetadata] public string? CorrelationId { get; set; }
    [CausationIdMetadata] public string? CausationId { get; set; }
    [LastModifiedByMetadata] public string? UpdatedBy { get; set; }
    [TenantIdMetadata] public string? TenantId { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L66-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_metadata_attributes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A soft-deleted type marks its flag with `[SoftDeletedMetadata]` and its timestamp with
`[SoftDeletedAtMetadata]` (both new in 2.0):

<!-- snippet: sample_documents_soft_deleted_metadata_attribute -->
<a id='snippet-sample_documents_soft_deleted_metadata_attribute'></a>
```cs
[SoftDeleted]
public class RetiredGear
{
    public Guid Id { get; set; }

    // The names Marten 10 and Polecat 6 use; [IsSoftDeletedMetadata] and [DeletedAtMetadata] still work
    [SoftDeletedMetadata] public bool Retired { get; set; }
    [SoftDeletedAtMetadata] public DateTimeOffset? RetiredAt { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L81-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_soft_deleted_metadata_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[SoftDeletedMetadata]` and `[SoftDeletedAtMetadata]` are the names Marten 10 and Polecat 6 use too, so a
document class shared between stores can carry them. The older `[IsSoftDeletedMetadata]` and
`[DeletedAtMetadata]` still work and mean exactly the same thing.

### 3. The DSL

<!-- snippet: sample_documents_map_metadata -->
<a id='snippet-sample_documents_map_metadata'></a>
```cs
opts.Schema.For<AuditedOrder>().Metadata(m =>
{
    m.Version.MapTo(x => x.Version);
    m.LastModified.MapTo(x => x.UpdatedAt);
    m.CreatedAt.MapTo(x => x.CreatedAt);
});
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L245-L252' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_map_metadata' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
**Mapping an optional column enables it.** A mapping onto a column that would not exist is
configuration that silently does nothing.
:::

Two more things:

- **Adding a mapping widens the SELECT.** A binder joins the read list only when its column is
  mapped, because an unmapped one would cost a column per row to accomplish nothing.
- **A bad mapping is refused at configuration time**, with the column named — rather than throwing
  when the document's storage is first built, a long way from the line that caused it and in a
  message about expression trees.

::: warning
`dotnet_type` cannot be mapped. Weasel's binder for it takes no member where every other binder does,
so offering a mapping would silently do nothing. That is an upstream gap rather than a Fisher
decision.
:::

## Reading metadata without mapping it

```cs
var meta = await session.MetadataForAsync(document);
// or by id
var meta = await session.MetadataForAsync<User>(id);
```

`StoredDocumentMetadata` carries every column the type has. Every optional value is **nullable**,
where Polecat's equivalent requires `CreatedAt` — here null means "the column is not on this table",
and a default `DateTimeOffset` would be indistinguishable from a real one.

::: tip
`MetadataForAsync` deliberately **ignores the soft-delete filter** (the tenant term stays). A
soft-deleted row's metadata — including when it was deleted — is exactly what a caller asking about it
wants, and no ordinary load can answer it. It is one of only two places in Fisher where going around
the implicit filters is correct; the other is bulk insert's duplicate probe.
:::

::: tip
The returned type is `Fisher.Metadata.StoredDocumentMetadata`, not `DocumentMetadata` as on both
siblings, because Fisher already has a `DocumentMetadata` one namespace away doing the opposite job —
which columns are mapped onto which members. Two same-named types with opposite jobs is a collision
only noticed by whoever imports the wrong one.
:::

## Event metadata

Events carry their own. See [Event Metadata](/events/metadata).
