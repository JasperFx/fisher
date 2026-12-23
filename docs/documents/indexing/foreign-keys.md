# Foreign Keys

A real, enforced foreign key between two document tables.

<!-- snippet: sample_documents_foreign_key -->
<a id='snippet-sample_documents_foreign_key'></a>
```cs
opts.Schema.For<Catch>()
    .ForeignKey<Angler>(x => x.AnglerId);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L197-L200' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_foreign_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With a cascade, and a column name of your own:

<!-- snippet: sample_documents_foreign_key_cascade -->
<a id='snippet-sample_documents_foreign_key_cascade'></a>
```cs
opts.Schema.For<Catch>()
    .ForeignKey<Angler>(x => x.AnglerId, CascadeAction.Cascade, columnName: "angler_id");
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/document_samples.cs#L202-L205' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_documents_foreign_key_cascade' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## SQLite supports this completely

Its reputation invites the question, so: foreign keys, `ON DELETE CASCADE` and `ON DELETE SET NULL`
are all there.

Enforcement is per-connection through `PRAGMA foreign_keys` and off by default *in the SQLite
library* — but **on for every connection Fisher opens**, because Weasel's default profile sets it. So
a document foreign key bites the moment it is declared.

## The child column is a generated column

**Declaring a foreign key duplicates the member implicitly**, and that is a real divergence from both
siblings, where the two are already separate concepts because their duplicated columns are *written*.

Here the column is generated, so folding one into the other loses nothing — and the alternative is an
error message telling you to write a `Duplicate(...)` line with no other purpose. An explicit
`Duplicate` on the same member still wins, because that call is idempotent.

The column is indexed, which SQLite wants anyway: without an index on the child column, every parent
delete scans the child table.

::: tip
Whether SQLite accepts a `VIRTUAL` generated column as a foreign key *child* was the one genuinely
uncertain thing here — a "no" would have forced a written column and reopened the whole write-path
question. It was probed against SQLite 3.50.4 before anything was built: the table is created, an
orphan insert fails, a row whose key is absent from the JSON is allowed, `ON DELETE CASCADE` works,
and `pragma_foreign_key_list` reports it.
:::

## The rules

- **The referenced side is always the other type's `id`.** SQLite requires a foreign key to reference
  a `PRIMARY KEY` or `UNIQUE` column, and a document table's identity is its primary key. Referencing
  a duplicated field would need that field's index to be `UNIQUE`.
- **A document whose member is absent or null is unconstrained**, because `json_extract` yields SQL
  NULL and SQLite exempts a NULL child. Same asymmetry as a `UNIQUE` index over an absent member.
- **The referenced table is named unqualified**, which is forced rather than chosen: SQLite's
  `REFERENCES` clause cannot be schema-qualified. Since Fisher folds its logical schema into the table
  *prefix*, the rendered name is already the whole name — so two logical stores in one file each
  reference their own table.
- **A self-reference is refused at configuration time.** Not because SQLite minds, but because the
  only shape that wants one — a tree — has no insert order that satisfies the constraint for its own
  root.

## The identity as the foreign key <Badge type="tip" text="New in 2.4" />

A document keyed by the id of the document it references, `Schema.For<Profile>().ForeignKey<Author>(x => x.Id)`, puts
the key on the `id` column itself, with no generated column. Before 2.4 that was refused at configuration, because
declaring a foreign key duplicates its member and `id` is a column Fisher owns
([fisher#797](https://github.com/JasperFx/fisher/issues/797)).

## A save is ordered by foreign key <Badge type="tip" text="New in 2.4" />

`SaveChangesAsync()` sends its document writes so a foreign key between two document tables is never violated
inside one save, as Marten does: a referenced document is written before what references it, whatever order you
called `Store` in, and deleted after what references it. Before 2.4 the writes went in the order they were queued,
so storing the child first was refused by the key ([fisher#797](https://github.com/JasperFx/fisher/issues/797)).

- Only a run of single-document writes and deletes is reordered. A patch or a `DeleteWhere` is a fence nothing is
  moved across, because it may read what an earlier write left.
- Within one table, and between tables with no foreign key either way, the order you queued stands.
- A run is left as queued when one table is both written and deleted in it, or when the keys form a cycle, which
  no order satisfies.

## Ordering matters when deleting

`DeleteAllDocumentsAsync` orders by foreign key, **referencing tables first**. The order comes from
`pragma_foreign_key_list` rather than from the store's configuration, so it is the *database's*
account of what references what: a table left behind by an earlier configuration is still enforced
even though the store no longer knows about it.

`CompletelyRemoveAllAsync` needs no ordering — SQLite does not enforce a key against a dropped table.

## Adding one to an existing table

::: warning
SQLite has no `ALTER TABLE ADD CONSTRAINT`, so adding a foreign key to a type whose table already
exists means **recreating the table**. Weasel reports that rather than attempting it.
:::

## Cascades

| `CascadeAction` | Effect |
| :--- | :--- |
| `NoAction` | The default — a parent delete fails while children exist |
| `Cascade` | Deleting the parent deletes the children |
| `SetNull` | Deleting the parent nulls the children's key |

::: tip
`SetNull` against a **generated** column cannot write the column — the value lives in `data`. Prefer
`Cascade` or `NoAction`, and handle the null-out in your own code if you need it.
:::

## Multi-tenanted documents

A `MultiTenanted()` table is keyed by `(tenant_id, id)`, so a key between two of them includes the tenant:

```cs
options.Schema.For<Warehouse>().MultiTenanted();
options.Schema.For<Pallet>().MultiTenanted().ForeignKey<Warehouse>(x => x.WarehouseId);
```

A child can only reference a parent in its own tenant, two tenants can use the same parent id, and a
cascade stays inside the tenant that deleted the parent.

| Parent | Child | |
| :--- | :--- | :--- |
| `MultiTenanted()` | `MultiTenanted()` | The key is composite on the tenant |
| Single-tenant | `MultiTenanted()` | Every tenant shares the parent |
| `MultiTenanted()` | Single-tenant | Refused when the store is built: the child has no tenant to reference |

`SetNull` and `SetDefault` are refused between two `MultiTenanted()` types too, because they would clear
`tenant_id` along with the key.
