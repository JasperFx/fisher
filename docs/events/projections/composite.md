# Composite Projections

Several projections as **ordered stages under one shard**, rebuilt together in one pass.

```cs
opts.Projections.CompositeProjectionFor("reporting", composite =>
{
    composite.Add(new OrderSummaryProjection());
    composite.Add(new SalesByCustomer());
    composite.Add(new RegionalRollup());
});
```

## What a composite buys, precisely

**Ordered execution in one batch, and one rebuild pass.** That is the whole of it, and the boundary is
worth stating because the natural assumption is wrong:

::: danger
**A later stage cannot read an earlier stage's writes with `LoadAsync`.** The whole composite commits
as one batch, so nothing an earlier stage queued is in the database yet.

JasperFx's mechanism for sharing across stages is the **aggregate cache**, which aggregation
projections participate in and a bare `IProjection` does not — the cache is compacted once at the
composite boundary rather than per stage, precisely so downstream stages can read upstream in-flight
entities.
:::

## Composites are always asynchronous

A stage boundary only means something inside a daemon batch. An inline composite would be a boundary
with nothing on either side of it.

## Event type registration

The child projections' event types are registered on the event graph by `CompositeProjectionFor`, not
by each child.

::: tip
A child inside a composite is never registered on its own, and would otherwise contribute nothing to
what the store knows how to deserialize.
:::

## Rebuild teardown

This is the part with a sharp edge, and it is the same edge flat tables and EF Core-backed projections
each have:

::: danger
**A member held by the composite has to be asked what it publishes**, or a rebuild replays onto its
surviving rows while the progression rows are deleted anyway.

A projection deriving from `ProjectionBase` has its options and published types adopted
automatically. A **raw `IProjection` that is not a `ProjectionBase` declares nothing, and the composite
cannot invent it** — say so explicitly:

```cs
composite.Add(projection, options => options.DeleteViewTypeOnTeardown<MyView>());
```
:::

Or let the projection say it itself, by implementing `IPublishesTypes` (documents) or `IPublishesTables`
(tables no document type maps to) from `JasperFx.Events.Projections`:

<!-- snippet: sample_bare_projection_implementing_ipublishestypes -->
<a id='snippet-sample_bare_projection_implementing_ipublishestypes'></a>
```cs
public class CleaningScheduleProjection : Fisher.Projections.IProjection, IPublishesTypes
{
    // What this projection writes. A rebuild clears these documents first, wherever the projection is
    // registered: on its own, or as a member of a composite.
    public IEnumerable<Type> PublishedTypes() => [typeof(CleaningSchedule)];

    public async Task ApplyAsync(IDocumentSession operations, IReadOnlyList<IEvent> events,
        CancellationToken cancellation)
    {
        foreach (var stream in events.Where(x => x.Data is RoomCleaned).GroupBy(x => x.StreamId))
        {
            var schedule = await operations.LoadAsync<CleaningSchedule>(stream.Key, cancellation)
                           ?? new CleaningSchedule { Id = stream.Key };

            schedule.Visits += stream.Count();
            operations.Store(schedule);
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/composite_samples.cs#L43-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bare_projection_implementing_ipublishestypes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Registered as a member, it needs no teardown rule:

<!-- snippet: sample_composite_member_names_what_it_writes -->
<a id='snippet-sample_composite_member_names_what_it_writes'></a>
```cs
var store = DocumentStore.For(options =>
{
    options.ConnectionString = connectionString;

    options.Projections.CompositeProjectionFor("reporting", composite =>
    {
        // CleaningScheduleProjection implements IPublishesTypes, so a rebuild of "reporting" deletes every
        // CleaningSchedule before it replays. No teardown rule is needed at registration.
        composite.Add(new CleaningScheduleProjection());
    });
});
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/composite_samples.cs#L18-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_composite_member_names_what_it_writes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info fisher#811
Up to Fisher 2.4.0 ([fisher#811](https://github.com/JasperFx/fisher/issues/811)) `IPublishesTypes` and
`IPublishesTables` were read for a bare projection registered on its own and **ignored for a member of a
composite**, so a composite rebuild replayed onto that member's rows and double counted anything that
accumulates. Fisher now uses JasperFx's shared composite wrapper, as Marten does
([marten#6475](https://github.com/JasperFx/marten/pull/6475)). In the same change a flat table projection
works as a composite member (its table is created and cleared on rebuild), and an
`options.DeleteDataInTableOnTeardown("table")` rule is honoured; Fisher used to ignore it.
:::

The composite's **own** options are its own, so this works too:

```cs
opts.Projections.CompositeProjectionFor("reporting", composite =>
{
    composite.Options.DeleteViewTypeOnTeardown<ExtraView>();
    composite.Add(new OrderSummaryProjection());
});
```

::: warning
`Name` and `Version` are deliberately **not** adopted from a member. They compose the member's shard
identity, and changing them orphans every progression row already written.
:::

::: warning
**An ordinary rebuild test cannot catch any of this.** A replay rewrites every row it can still
produce, so a surviving row is invisible except where the replay *cannot* recreate it. Plant one
against an id no event mentions.
:::

## Keeping members that didn't change {#keeping-members-that-didn-t-change}

By default, bumping a composite's `Version` replays every member, including the ones whose code didn't
change. Each member takes the composite's version, so each one gets a new progression row and, for an
aggregation, a new table. On a big composite that means rebuilding a large read model because a small
one next to it changed.

Turn on `KeepUnchangedMembers` (Fisher 2.1, fisher#109) and each member runs under its own version
instead. When you deploy a change, bump the composite's version **and** the version of each member you
changed:

<!-- snippet: sample_fisher_composite_keep_unchanged_members -->
<a id='snippet-sample_fisher_composite_keep_unchanged_members'></a>
```cs
options.Projections.CompositeProjectionFor(CompositeName, composite =>
{
    // Bump the composite's version and the version of each member you changed...
    composite.Version = compositeVersion;
    composite.Add(new KeptStableTallyProjection());
    composite.Add(new KeptChangingTallyProjection { Version = changingVersion });

    // ...and the members whose version didn't change keep their documents and their progress
    composite.KeepUnchangedMembers = keepUnchangedMembers;
});
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Projections/composite_keep_unchanged_members.cs#L45-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_composite_keep_unchanged_members' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The composite then replays from the start:

- A member you changed has a new version, so it starts from nothing, in a document table of its own.
- A member whose version didn't change still has its progression row. It skips the replay up to that
  row, and its documents stay exactly as they are. Once the replay passes that row, it is an ordinary
  member again.

A rebuild right after a bump works the same way: the teardown asks JasperFx's
`CompositeProjection.MembersToTearDownAsync` which members to clear, and leaves each kept member's
documents and progression row alone. A rebuild with no bump is a repair, so it still rebuilds every
member. To force a member to rebuild, bump its version.

Two limits:

- **One stage only.** A member in a later stage reads what the earlier stages produce as they replay,
  and a kept member wouldn't produce anything. A composite with more than one stage replays and tears
  down every member, its members take the composite's version as before, and the daemon logs a warning
  saying so.
- **No member may enrich itself from another member's stored documents.** A kept member's documents
  are already at their latest state while the changed members replay, so an enrichment that reads them
  would read the future. Turning the setting on is your statement that no member does this. Fisher
  cannot check it, and getting it wrong gives a wrong read model, not an error.

## Document mappings

A document a bare `IProjection` stores still needs a registered mapping, since Fisher only creates
tables for types the schema has mapped. That is the ordinary on-demand rule, not a composite quirk.

## When to use one

- Two projections must run in a fixed order over each batch.
- Several projections should rebuild together, so they are never mutually inconsistent.
- You want one shard's worth of progression bookkeeping rather than N.

When the stages are genuinely independent, separate projections are simpler — and they can then fall
behind independently, which is usually a feature.

## What it does not give you

- A transaction boundary between stages. There is one transaction.
- Database visibility between stages. See above.
- Any inline behaviour.

## Tag-grouped members

Members grouped by a DCB tag (`IdentityFromTag()` projections, [single tag projections](/events/projections/single-tag-projections)
and `[AggregateByTag]` snapshots) receive their events from Fisher 2.1 on, when the composite started reading the stored
tags back. Before that they built nothing.
