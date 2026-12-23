# Multi-Tenancy

Fisher supports the two tenancy styles its siblings do, and one of them is a substantially better fit
here than on either of them.

| Style | What it means |
| :--- | :--- |
| **Single** | No tenancy. The default. |
| **Conjoined** | One set of tables with a `tenant_id` column. |
| **Database per tenant** | One SQLite **file** per tenant. |

## Conjoined tenancy

Documents opt in per type, or by policy:

```cs
opts.Schema.For<Order>().MultiTenanted();
opts.Policies.AllDocumentsAreMultiTenanted();
```

Events opt in for the whole store:

```cs
opts.Events.TenancyStyle = TenancyStyle.Conjoined;
```

::: warning
`TenancyStyle.Conjoined` must be set **before the schema is created**. The streams and events tables
read it when they build their columns and their primary key, so it is a schema decision rather than a
runtime one. Set it inside the `DocumentStore.For` / `AddFisher` lambda, ahead of any migration.
:::

::: warning Conjoined events need conjoined aggregate documents
With conjoined events, **every document an aggregation projection writes must be conjoined too**, and
Fisher refuses to build the store otherwise, with "Tenancy storage style mismatch". Two tenants may use
the same stream id. A single-tenant snapshot keyed on that id alone would hold one row for both, and
each tenant's projection would silently overwrite the other's. Mark the document with
`MultiTenanted()` or `[MultiTenanted]`, or use `Policies.AllDocumentsAreMultiTenanted()`. A multi-stream
projection that deliberately groups across tenants says so with `TenancyGrouping.AcrossTenants`.
Marten applies the same rule.
:::

Then open a session for a tenant:

```cs
await using var session = store.LightweightSession("acme");
```

Every read and every write is scoped to that tenant. The scoping is applied as a **statement-level
pass**, not by wrapping each caller predicate — see
[Tenant scoping in LINQ](/documents/multi-tenancy#how-the-filter-is-applied) for why that distinction
was worth a bug.

### Writing across tenants

**This is where SQLite's single-writer model is the advantage rather than the constraint.** One
`SaveChangesAsync` can write several tenants' rows in one transaction:

```cs
await using var session = store.LightweightSession("acme");

session.Store(new Order { /* … */ });                      // acme's
session.ForTenant("globex").Store(new Order { /* … */ });  // globex's

await session.SaveChangesAsync();                          // one transaction
```

The alternative is a session and a transaction per tenant, which on one file means taking the write
lock N times in sequence and leaves a part-written admin operation if the process dies between two of
them. See [Multi-Tenanted Documents](/documents/multi-tenancy#writing-across-tenants).

### Which tenants have rows of a type

`FisherDatabase.ListTenantIdsForAsync<T>()` lists the distinct tenant ids with at least one row of a conjoined document
type in that database, soft-deleted rows included, in ordinal order. `ExistingTableForAsync<T>()` answers the type's
table name, or null. Both read the catalog first and **never create the table**, so a diagnostics read leaves the file as
it was (Fisher 2.1, for Wolverine's saga diagnostics):

```cs
var table = await store.Database.ExistingTableForAsync<OrderSaga>();      // null until something stored one
var tenants = await store.Database.ListTenantIdsForAsync<OrderSaga>();     // ["acme", "globex"]
```

A type that is not conjoined has no tenant column, so it lists nothing; under a database per tenant, the file's tenants
are `database.TenantIdsSnapshot`.

## Database per tenant

**Arguably SQLite's best tenancy story rather than its worst.** The usual objection —
database-per-tenant is heavyweight to provision — inverts here: a tenant is a *file*. Creating one is
a file plus a migration, deleting one is deleting a file, backing one up is copying it, and one
tenant's data cannot leak into another's because there is no shared table to leak through.

It also answers the sharpest structural constraint. Under conjoined tenancy every tenant contends for
one write lock; under file-per-tenant they write concurrently. **That makes it a performance feature
as much as an isolation one**, which is not true on either sibling.

### A fixed set of tenants

```cs
opts.MultiTenantedDatabases(tenants =>
{
    // The convention: one file per tenant in a directory
    tenants.InDirectory("/var/lib/app/tenants")
           .AddTenants("acme", "globex", "initech");

    // Or name a connection string explicitly
    tenants.AddTenant("special", "Data Source=/mnt/fast/special.db");
});
```

::: tip
`StoreOptions.ConnectionString` becomes **optional** under this tenancy, because there is no
store-level file — a store-level connection string would be a database nothing writes to.
:::

### Sharding: several tenants per file

Two tenants naming the same connection string share a file. Combined with conjoined tenancy, that is
**sharded** tenancy — a pool of files with tenants co-located in each — and it is the middle ground
between one file for everyone and one file each.

```cs
opts.Events.TenancyStyle = TenancyStyle.Conjoined;

opts.MultiTenantedDatabases(tenants => tenants
    .AddTenant("acme", "Data Source=/var/lib/app/shard-one.db")
    .AddTenant("globex", "Data Source=/var/lib/app/shard-one.db")
    .AddTenant("initech", "Data Source=/var/lib/app/shard-two.db"));
```

Fisher builds **one database per file**, not per tenant, so `AllDatabases()` reports the files there
are, co-located tenants share one connection pool, and a shared file reports no `TenantId` of its own
— a file holding two tenants' data cannot honestly say whose it is.

::: warning
**Conjoined tenancy is what makes this safe, and Fisher refuses the store without it.** Two tenants
sharing a file with no `tenant_id` column to be told apart by are not two tenants — they are one
tenant with two names, writing the same rows. So a shared file requires
`options.Events.TenancyStyle = TenancyStyle.Conjoined` *and* `MultiTenanted()` on every document type,
and a store that says otherwise fails to build with the tenants and the file named.

The event-store half is required **even for a store that never appends an event**: the event tables
are created by every migration, and an append does not need its event type registered, so "does this
store use events" has no honest answer at configuration time. One line and an unused column is the
price of a rule that cannot guess wrong.

A document type nothing registered at configuration time is caught the first time it is read or
written, which is the first moment it exists at all.
:::

::: tip
The trade against one file per tenant is the one SQLite always poses: tenants sharing a file share its
**write lock**. Sharding buys you fewer files to back up and fewer connection pools, at the cost of
serialising the writers inside each shard.
:::

### Tenants that appear at runtime

Provisioning a tenant is cheap enough to do on first use, which makes "a tenant appears without a
restart" a reasonable offer rather than an operational event:

```cs
// Any tenant id resolves to <directory>/<id>.db, whether the file exists yet or not.
opts.MultiTenantedDatabasesInDirectory("/var/lib/app/tenants");

// Or push your own set
opts.MultiTenantedDatabasesFrom(new MyTenantSource());
```

Implement `ITenantSource` to drive it from your own tenants table:

```cs
public sealed record TenantRegistration(string TenantId, string ConnectionString, bool IsActive = true);

public interface ITenantSource
{
    bool TryFind(string tenantId, out TenantRegistration registration);
    ValueTask<IReadOnlyList<TenantRegistration>> AllAsync(CancellationToken token = default);

    // Optional. Call it when a tenant stops being routable, so the tenancy drops its cached database.
    Action<string>? OnTenantRevoked { get => null; set { } }
}
```

::: tip
`TryFind` is synchronous and `AllAsync` is not, for a reason: the hot path — resolving a tenant while
opening a session — has to answer without I/O, which the directory convention manages trivially.
Enumerating every tenant is a startup and daemon concern, where an `await` is available.
:::

::: warning Two runtime tenants in one file follow the sharding rules
A source can name the same file for two tenants, and the rules from
[sharding](#sharding-several-tenants-per-file) apply to them exactly as they do to configured tenants:
the events must be conjoined and every document type `MultiTenanted()`. The file is compared as SQLite
opens it, so `./tenants/acme.db` and `tenants/acme.db` are one file. New in 2.0, Fisher checks at two
points:

- **When the store is built**, for the tenants it already knows: every tenant of an
  `InMemoryTenantSource`, and a registry's seeded tenants. The store fails to build with the same
  message as the static case.
- **Whenever a tenant is resolved or refreshed** after that, including the rows of a registry's
  control table. A tenant that would share a file in a store not set up for it is refused with the
  same exception and message, and never gets a database. The tenant already using the file keeps
  working. A refresh registers every other tenant first and then throws, so a host fails to start, and
  the daemon's tenant poll logs the refusal until the registration is fixed.

A suspended or removed tenant stops counting until it is resolved again.

Tenants sharing a file share **one database**, as configured tenants do: `AllDatabases()` lists the file
once, it has one connection pool and one projection daemon, and it reports no `TenantId` of its own.
Suspending, removing or forgetting one of its tenants leaves the database to the others, and it is
disposed when the last of them goes.
:::

### Tenant ids under the directory convention

Because the directory convention turns a tenant id into a **file name**, Fisher constrains what an id
may be. Letters, digits, `.`, `_` and `-`, at most 200 characters:

```cs
store.LightweightSession("acme");        // fine
store.LightweightSession("acme-co");     // fine
store.LightweightSession("acme.co");     // fine

store.LightweightSession("../escape");   // ArgumentException
store.LightweightSession("/var/tmp/x");  // ArgumentException
store.LightweightSession("has space");   // ArgumentException
store.LightweightSession("CON");         // ArgumentException — a device name on Windows
```

::: warning
**An id is refused, never cleaned up.** Stripping the unsafe characters would map two different tenant
ids onto one database file, which is precisely the failure database-per-tenant exists to make
impossible — and it would be silent. If your tenant ids come from somewhere that allows more than this
(a subdomain, a header, a customer-supplied name), map them to safe ids yourself and keep the mapping.
:::

**Keep to one spelling of each tenant id.** The file name is the id as given, so on a case-sensitive file
system `Acme` and `acme` are two files. Within one process the tenancy matches ids ignoring case and stamps
rows with the spelling it first resolved, but a `tenant_id` comparison in SQL is exact. The JasperFx
documentation's [Tenant Id Casing](https://shared-libs.jasperfx.net/configuration/tenant-id-case) explains
where each part of the stack matches case and where it doesn't.

This matters most where it is easiest to miss: **any tenant id resolves** under this convention, so
there is no registration step acting as a gate, and framework tenant-id detection commonly forwards a
header, route value or subdomain straight into `ForTenant(...)`. `MultiTenantedDatabases(...)`'s
`InDirectory(...)` convention applies the same rule, so an id cannot be accepted in configuration and
refused at runtime.

`MultiTenantedDatabasesFrom(...)` with your own `ITenantSource`, and the tenant registry below, build
connection strings rather than paths — so this rule does not apply to them, and validating what you
put in a connection string is yours.

The three supplied sources differ deliberately:

| Source | Unknown tenant id | The set is |
| :--- | :--- | :--- |
| `DirectoryTenantSource` | **Resolves it**, creating the file on first use. Enumeration reports only files that exist. | a convention |
| `InMemoryTenantSource` | **Refuses it.** For an application pushing its own tenants list. | one process's memory |
| `MasterTableTenantSource` | **Refuses it.** | a record — see below |

### The tenant registry

The durable form: one small SQLite database holding a `fi_tenants` table that names every tenant and
where its data lives. Marten's master-table tenancy, for a store whose tenants are files.

```cs
var tenants = opts.MultiTenantedDatabasesInRegistry(x =>
{
    x.ConnectionString = "Data Source=/var/lib/app/tenants.db";

    // A registry store has no store-level file, so the default tenant has to be named here — it is
    // read while the store is being built, before anything could have read the table.
    x.SeedDatabases.RegisterDefault("Data Source=/var/lib/app/tenants/main.db");
});

// …and at any time afterwards, from anywhere
await tenants.AddTenantAsync("acme", "Data Source=/var/lib/app/tenants/acme.db");
await tenants.SuspendTenantAsync("acme");
await tenants.ResumeTenantAsync("acme");
await tenants.ForgetTenantAsync("acme");
```

Reach it later through `((DynamicTenancy)store.Tenancy).Source`.

Unlike the other two, the set **survives a restart and is shared between processes** — which is the
whole reason to reach for it. A tenant added through this instance is usable by the very next
session; one added to the registry by *another* process appears on the next refresh.

::: warning
**A tenant this process has not read does not resolve.** `ITenancy.DatabaseFor` is reached from the
synchronous `OpenSession` and has no `await` to offer, so Fisher will not read the control table on
the session path — Marten answers the same question with `GetAwaiter().GetResult()` and Fisher
deliberately does not. The async daemon refreshes every minute;
`ApplyAllConfiguredChangesToDatabaseAsync`, `db-apply` and `source.RefreshAsync()` all refresh on
demand.
:::

::: tip
SQLite has no schemas, so `SchemaName` folds into the table name as it does everywhere else in
Fisher: `fi_tenants`, or `reporting_fi_tenants` under a logical schema called `reporting`. Two
logical stores can therefore share one registry file and keep separate tenant lists.
:::

Since Fisher 2.1 the control table's DDL goes to the store's `MigrationLogger` (by default Weasel's console logger), as
the rest of the store's DDL does, rather than nowhere.

**Re-adding a suspended tenant does not resume it.** The upsert corrects the connection string and
leaves the disabled flag alone, matching Marten — resuming as a side effect of correcting a
connection string would silently undo a deliberate suspension.

#### Exposing the registry to tenant administration

`MasterTableTenantSource` implements JasperFx's `IDynamicTenantSource<string>`, which store-agnostic tenant
administration, such as CritterWatch's tenant handlers and JasperFx's `DynamicTenantSources()`, resolves from the
container. Put it there with `ExposeDynamicTenantSource()` (fisher#718):

<!-- snippet: sample_fisher_expose_dynamic_tenant_source -->
<a id='snippet-sample_fisher_expose_dynamic_tenant_source'></a>
```cs
services.AddFisher(options =>
    {
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.MultiTenantedDatabasesInRegistry(x =>
        {
            x.ConnectionString = _registry.ConnectionString;
            x.SeedDatabases.RegisterDefault(ConnectionStringFor("default"));
        });
    })
    // Puts the tenant registry into the container as IDynamicTenantSource<string>
    .ExposeDynamicTenantSource();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Configuration/exposing_the_dynamic_tenant_source.cs#L64-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_expose_dynamic_tenant_source' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AddFisherStore<T>()` has the same method for an ancillary store's registry. It's an explicit call because every
`AddFisher` form builds its options when the store is first resolved, so Fisher can't tell at registration whether
the tenancy will be a registry. Resolving the source throws if the store's tenancy isn't one, rather than putting a
null into `GetServices()`. Calling it twice registers one source.

### Migration per tenant

A new tenant's file is migrated the first time a connection is opened to it — not when the tenant is
resolved, because `ITenancy.DatabaseFor` is reached from the synchronous `OpenSession` and a
migration is asynchronous.

::: tip
The result is **not cached until it succeeds**. A transient failure remembered as done would leave
the tenant permanently unusable with nothing to say why.
:::

Migrating an existing set runs **sequentially**, and reports per database:

```cs
await store.ApplyAllConfiguredChangesToDatabaseAsync();
```

A failure part way leaves mixed versions whatever it throws, so `TenantMigrationException` reports
*which* databases are current. Sequential rather than parallel because each migration takes its own
file's write lock — parallelism wins nothing on the DDL and holds N connections against a pool
ceiling that sizes one file.

### Suspending and forgetting tenants

A tenant is switched off through the **source**, which is what owns the set:

```cs
var source = new DirectoryTenantSource("/var/lib/app/tenants");
opts.MultiTenantedDatabasesFrom(source);

source.Suspend("acme");                    // DisabledTenantException on use
source.Resume("acme");
```

`InMemoryTenantSource` spells the same thing `SetActive(id, false)`, and `Remove(id)` drops it
entirely; `MasterTableTenantSource` spells them `SuspendTenantAsync` / `ResumeTenantAsync` /
`ForgetTenantAsync`, and those changes are written to the registry rather than held in memory.

::: tip
Suspending takes effect **immediately**, including for a tenant this store has already opened a
session for. That is not free — the tenancy caches a database per tenant — so a source tells it
through `ITenantSource.OnTenantRevoked`, which the tenancy sets and which every supplied source
raises.
:::

Forgetting a tenant a process is finished with — which releases its pooled connections and their file
handles — is on the tenancy:

```cs
var tenancy = (DynamicTenancy)store.Tenancy;
await tenancy.ForgetTenantAsync("acme");
```

::: warning
**Fisher suspends; it never deletes.** Deleting a tenant here means deleting a file — the cheapest
deprovisioning of any Critter Stack store, and the most irreversible — and Fisher cannot know whether
that file is backed up. Remove the file yourself.

That holds for the registry too: `ForgetTenantAsync` removes the tenant's **row**, and the `.db` file
stays exactly where it was. Re-registering the tenant finds its data again. To erase a tenant's rows
and keep the file, use `store.Advanced.DeleteAllTenantDataAsync(id)`.
:::

`DisabledTenantException` is distinct from `UnknownTenantException` on purpose: "switched off" and
"never heard of it" are different operational situations, and an application handling one should not
have to guess which it got.

`UnknownTenantException` derives from `JasperFx.MultiTenancy.UnknownTenantIdException`, the type
Marten, Polecat and Wolverine all throw for the same condition — so store-agnostic code and a
Wolverine `OnException<UnknownTenantIdException>()` policy catch it here too. The message stays
Fisher's, which names the tenants this store does know.

<Badge type="tip" text="New in 2.4" /> A session that names no tenant has no database to use, and is refused with
JasperFx's `DefaultTenantUsageDisabledException`, as Marten and Polecat refuse it. Before 2.4 it was an
`UnknownTenantException` for a tenant called `*DEFAULT*`
([fisher#796](https://github.com/JasperFx/fisher/issues/796)). A store that does register a tenant with the default
id still gets that tenant's database.

### The daemon under database-per-tenant

The [async daemon](/events/projections/async-daemon) runs **one instance per tenant database**:

```cs
var daemons = await store.BuildProjectionDaemonsAsync();   // all of them
var one = await store.BuildProjectionDaemonAsync("acme");  // one
```

`AddAsyncDaemon()` hosts them all. N daemons over N files do not contend — the same property that
makes this tenancy a performance feature. Under `DynamicMultiple` tenancy the hosted service polls
for new tenants every minute; a new tenant's *sessions* work immediately either way, since resolution
does not go through the hosted service.

::: tip
Shard names did **not** have to become (projection, tenant) pairs. `fi_event_progression` lives in
each tenant's own file, so every database already has its own high-water mark and its own progress
row per shard.
:::

### Cleaning

`ResetAllDataAsync` and the whole `IDocumentCleaner` surface loop every database. Cleaning only the
default would leave every other tenant's data behind while reporting success — and the caller most
likely to hit that is a test fixture.

### Querying every database

There is no session that spans files, so a question about every tenant (a support screen, a report)
needs a query per file. `Advanced.QueryAcrossAllDatabasesAsync` runs one query against every database
the store has, a few at a time, and flattens the results:

<!-- snippet: sample_query_across_all_databases -->
<a id='snippet-sample_query_across_all_databases'></a>
```cs
// One query session per tenant file, at most four at once, and the results flattened
var customers = await theStore.Advanced.QueryAcrossAllDatabasesAsync(
    async (session, ct) => await session.Query<Customer>().ToListAsync(ct),
    maxParallelism: 4,
    token: Token);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Configuration/query_across_all_databases.cs#L67-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_across_all_databases' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The query reads **every tenant**. With conjoined documents or events, which is what a shared file
holds, each session reads every tenant's rows in its file wherever a session would otherwise read only
its own tenant: LINQ queries, `LoadAsync`, `LoadManyAsync`, `LoadJsonAsync`, `CheckExistsAsync`, the raw
event queries, `FetchStreamAsync` and `AggregateStreamAsync`. An `AnyTenant()` or `TenantIsOneOf(...)`
in the query still applies as written. `FetchStreamStateAsync`, natural keys, DCB tag reads and a
`ForTenant(...)` scope keep to one tenant. If two tenants in one file share a document id, `LoadAsync`
returns one of them.

Name tenants to limit it. Only the files holding them are visited, and each session reads only those
tenants:

<!-- snippet: sample_query_across_some_tenants -->
<a id='snippet-sample_query_across_some_tenants'></a>
```cs
// Only the files holding green and blue are visited
var customers = await theStore.Advanced.QueryAcrossAllDatabasesAsync(
    async (session, ct) => await session.Query<Customer>().ToListAsync(ct),
    8, Token, "green", "blue");
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Configuration/query_across_all_databases.cs#L122-L127' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_across_some_tenants' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things to know:

- Results come back grouped by database, in the order the tenancy lists its files.
- An overload hands the query the `FisherDatabase` too, for work that sits beside the documents, like
  the daemon's progression.
- The first query that throws fails the whole call.
- An unknown tenant id throws `UnknownTenantException` before any file is queried. It never creates a
  tenant's file, even under the directory convention.
- No tenant ids at all is an empty result, not every tenant. A tenant list you computed that came back
  empty shouldn't turn into a read of everything.
- A single-database store runs the query once, against its one file.

This is Marten's and Polecat's method, with the same overloads, so store-agnostic code calls it the same
way on all three.

## Why not ATTACH?

`ATTACH DATABASE` would let one connection see several tenants. It is not used, because an attachment
has per-connection lifecycle to re-establish on every pooled checkout — exactly what folding the
logical schema into the table prefix exists to avoid.
