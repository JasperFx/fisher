# DisabledTenantException

`Fisher.Storage.DisabledTenantException` in the `Fisher` package. It subclasses the shared
`JasperFx.MultiTenancy.DisabledTenantException`, so a `catch` for the shared type still catches it.

The tenant is registered but suspended, so the store won't open a session for it. Suspending takes effect immediately,
including for a tenant the store has already opened a connection to.

The tenant's database file is untouched. Fisher suspends tenants and never deletes their data.

## What to do

Resume the tenant through the `ITenantSource` that owns it: `Resume(...)` on an in-memory source, or
`ResumeTenantAsync(...)` on the tenant registry. Re-adding a suspended tenant doesn't resume it.

## Related

- [Suspending and forgetting tenants](/configuration/multitenancy#suspending-and-forgetting-tenants)
- [UnknownTenantException](./unknown-tenant-exception)

<AiSkillCallout covers="Fisher.Storage.DisabledTenantException" />
