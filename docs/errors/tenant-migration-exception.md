# TenantMigrationException

`Fisher.Storage.TenantMigrationException` in the `Fisher` package, an `AggregateException`.

Applying schema changes across a database-per-tenant store succeeded for some tenant databases and failed for others.
The store is now in mixed versions, which is true whatever was thrown. This exception says which databases are which:

- `Migrated` lists the databases the migration completed for.
- `Failures` maps each database it failed for to its exception, which is also in `InnerExceptions`.

## What to do

Fix the cause in each failure, then run `ApplyAllConfiguredChangesToDatabaseAsync()` again. Databases that are already
current have nothing left to apply, so a rerun only does the work that failed.

## Related

- [Migration per tenant](/configuration/multitenancy#migration-per-tenant)
- [Schema Migrations](/schema/migrations)

<AiSkillCallout covers="Fisher.Storage.TenantMigrationException" />
