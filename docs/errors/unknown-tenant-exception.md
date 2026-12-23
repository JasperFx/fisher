# UnknownTenantException

`Fisher.Storage.UnknownTenantException` in the `Fisher` package. It subclasses the shared
`JasperFx.MultiTenancy.UnknownTenantIdException`, so a `catch` for the shared type still catches it.

The store uses a database per tenant, and a session or a read named a tenant id the store has no database for. The
message lists the tenants it does know.

A session that names no tenant at all is a different refusal: <Badge type="tip" text="New in 2.4" /> it throws
`JasperFx.Events.DefaultTenantUsageDisabledException`. Open the session for a tenant.

Fisher refuses rather than falling back to another tenant's file. That fallback is the one failure database-per-tenant
exists to make impossible.

## What to do

- Check the tenant id's spelling and casing against the list in the message.
- A fixed set of tenants is named at configuration time under `MultiTenantedDatabases`. Add the tenant there.
- A tenant that appears at runtime has to be added to its source first: the directory convention, the tenant registry,
  or your own `ITenantSource`.

## Related

- [Database per tenant](/configuration/multitenancy#database-per-tenant)
- [DisabledTenantException](./disabled-tenant-exception)

<AiSkillCallout covers="Fisher.Storage.UnknownTenantException" />
