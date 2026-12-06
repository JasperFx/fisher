# Error Reference

These pages explain the exceptions Fisher itself throws, and what to do about each one.

Each of these exceptions points at its page in two places:

- `Exception.HelpLink`
- the last line of its message, `See https://fisher.jasperfx.net/errors/...`

So the link survives into a log line or a dead letter.

| Exception | Namespace |
| --- | --- |
| [UnknownTenantException](./unknown-tenant-exception) | `Fisher.Storage` |
| [DisabledTenantException](./disabled-tenant-exception) | `Fisher.Storage` |
| [TenantMigrationException](./tenant-migration-exception) | `Fisher.Storage` |
| [UnknownNaturalKeyException](./unknown-natural-key-exception) | `Fisher.Exceptions` |

## Exceptions shared with Marten and Polecat

Fisher also throws exceptions from JasperFx and JasperFx.Events, the libraries it shares with Marten and Polecat. Those
have one page each for all three stores, in the [shared error reference](https://shared-libs.jasperfx.net/errors/):

- [ConcurrencyException](https://shared-libs.jasperfx.net/errors/concurrency-exception)
- [StreamLockedException](https://shared-libs.jasperfx.net/errors/stream-locked-exception)
- [EventStreamUnexpectedMaxEventIdException](https://shared-libs.jasperfx.net/errors/event-stream-unexpected-max-event-id-exception)
- [DcbConcurrencyException](https://shared-libs.jasperfx.net/errors/dcb-concurrency-exception)
- [ExistingStreamIdCollisionException](https://shared-libs.jasperfx.net/errors/existing-stream-id-collision-exception)
- [NonExistentStreamException](https://shared-libs.jasperfx.net/errors/non-existent-stream-exception)
- [ArchivedStreamException](https://shared-libs.jasperfx.net/errors/archived-stream-exception)
- [InvalidProjectionException](https://shared-libs.jasperfx.net/errors/invalid-projection-exception)
- [ApplyEventException](https://shared-libs.jasperfx.net/errors/apply-event-exception)
- [ProgressionProgressOutOfOrderException](https://shared-libs.jasperfx.net/errors/progression-progress-out-of-order-exception)
- [UnknownEventTypeException](https://shared-libs.jasperfx.net/errors/unknown-event-type-exception)
- [EventDeserializationFailureException](https://shared-libs.jasperfx.net/errors/event-deserialization-failure-exception)

`JasperFx.BadLinqExpressionException`, which Fisher's LINQ provider throws for a query it can't translate, is shared
too. The message names the expression Fisher couldn't translate and the ways to express it anyway.

The `JFXEVT` build diagnostics from the event source generator Fisher bundles are listed on the shared
[Build Diagnostics](https://shared-libs.jasperfx.net/codegen/diagnostics) page.
