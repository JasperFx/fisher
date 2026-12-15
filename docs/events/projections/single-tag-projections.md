# Single Tag Projections

`SingleTagProjection<TDoc, TTag>` and `SingleTagProjection<TDoc, TTag, TId>` (Fisher 2.1) keep one document per value
of a [DCB tag](/events/dcb) type, whichever stream each event was appended to. A hotel room's bookings, cleanings and
repairs might each live in streams of their own, but if every one of those events is tagged with a `RoomNumber`, a
single-tag projection folds them into one `Room` document per room number.

A single-tag projection is a [multi-stream projection](/events/projections/multi-stream-projections) whose constructor
declares [`IdentityFromTag<TTag>()`](/events/dcb#projecting-by-tag) for you, and no other grouping. So it does everything
a tag-grouped multi-stream projection does: it runs inline or through the async daemon, and the daemon can find one
document's events through the tag table. On top of that, `Advanced.RebuildSingleTagAsync<T>()` rebuilds one tag value's
document from your own code. It is the same shape as Marten 10.2's and Polecat 6.2's, on the shared
`ISingleTagProjection` contract from JasperFx.

## When to use it

Pick by what the tag value is, and by how much grouping the projection needs:

| The document is one per... | Use |
| :--- | :--- |
| Value of a tag that **is** a stream's identity (it wraps a `Guid`, or a `string` on a store with `StreamIdentity.AsString`) | Register the tag with [`AsStreamIdentity()`](/events/dcb#stream-identity-tags) and project the stream with an ordinary [single-stream projection or snapshot](/events/projections/single-stream-projections) |
| Value of a tag whose events are spread over many streams | `SingleTagProjection`, or an [`[AggregateByTag]` document](#aggregate-by-tag) |
| Value of a tag, plus other grouping rules | A `MultiStreamProjection` with [`IdentityFromTag<TTag>()`](/events/dcb#projecting-by-tag) next to its other rules |
| Value found in the event body, on events that aren't tagged | A `MultiStreamProjection` with `Identity<TEvent>()` delegates |

A few more words on each:

- **A stream-identity tag** is the simpler fit when it applies. Events a DCB boundary appends with that tag land in the
  stream its value keys, so they are the stream's events, and `FetchForWriting()`, `AggregateStreamAsync()` and
  single-stream snapshots all see them. Only a tag wrapping a `Guid`, or a `string` on a string-identity store, can be a
  stream identity. `AsStreamIdentity()` on a tag wrapping an `int`, like `RoomNumber` below, throws, and the message
  points you here.
- **`SingleTagProjection`** is `IdentityFromTag<TTag>()` with the constructor boilerplate gone, and it says what the
  projection is. That matters in two places: `RebuildSingleTagAsync<T>()` only works for a single-tag projection, and
  when Fisher [discovers a tag type from a projection's identity](/events/dcb#discovered-tag-types), it doesn't give a
  single-tag projection's tag `ForAggregate()`. A room number spread over many streams doesn't name a stream.
- **`IdentityFromTag<TTag>()` on a `MultiStreamProjection`** is what to reach for when the projection needs more than the
  one tag.
- **`Identity<TEvent>()` delegates** build the same documents, but a delegate can't be run backwards to find one
  document's events, so such a projection can't [park](/events/projections/async-daemon#parking-a-failing-identity),
  replay or rebuild one identity. Grouping by a stored tag makes one document's events a lookup in the tag table.

## Defining a single tag projection

Key the document by the value the tag wraps with `SingleTagProjection<TDoc, TTag, TId>`. The projection's `Create()`,
`Apply()` and `ShouldDelete()` methods follow the same conventions as any other aggregation:

<!-- snippet: sample_fisher_single_tag_projection -->
<a id='snippet-sample_fisher_single_tag_projection'></a>
```cs
// A room's events are spread over many streams: bookings, cleanings, repairs
public record RoomNumber(int Value);

public record RoomBooked(int Nights);

public record RoomCleaned;

public record RoomRetired;

public class Room
{
    public int Id { get; set; }
    public int Nights { get; set; }
    public int Cleanings { get; set; }
}

// One Room document per RoomNumber tag value, keyed by the int the tag wraps
public partial class RoomProjection : SingleTagProjection<Room, RoomNumber, int>
{
    public Room Create(RoomBooked e) => new() { Nights = e.Nights };

    public void Apply(RoomBooked e, Room room) => room.Nights += e.Nights;

    public void Apply(RoomCleaned e, Room room) => room.Cleanings++;

    public bool ShouldDelete(RoomRetired e) => true;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L10-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the tag type, and the projection:

<!-- snippet: sample_fisher_registering_a_single_tag_projection -->
<a id='snippet-sample_fisher_registering_a_single_tag_projection'></a>
```cs
options.Events.RegisterTagType<RoomNumber>("room");
options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L181-L186' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_registering_a_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`SingleTagProjection<TDoc, TTag>` keys the document by the tag itself, for a tag that is a strong-typed identifier:

<!-- snippet: sample_fisher_single_tag_projection_keyed_by_the_tag -->
<a id='snippet-sample_fisher_single_tag_projection_keyed_by_the_tag'></a>
```cs
// A tag that is a strong-typed identifier can be the document's identity itself
public record struct SuiteNumber(int Value);

public class SuiteCard
{
    public SuiteNumber Id { get; set; }
    public int Nights { get; set; }
}

public partial class SuiteCardProjection : SingleTagProjection<SuiteCard, SuiteNumber>
{
    public SuiteCard Create(RoomBooked e) => new() { Nights = e.Nights };

    public void Apply(RoomBooked e, SuiteCard card) => card.Nights += e.Nights;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L42-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_single_tag_projection_keyed_by_the_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The document's identity has to be the tag type or the value it wraps. Anything else is refused with an
`InvalidProjectionException` when the projection is built.

## Tagging the events

The stored tags are the grouping, not the event bodies. An event reaches a room's document because it carries that
room's `RoomNumber` tag, and an event tagged with two room numbers folds into both rooms' documents:

<!-- snippet: sample_fisher_tagging_events_for_a_single_tag_projection -->
<a id='snippet-sample_fisher_tagging_events_for_a_single_tag_projection'></a>
```cs
await using var session = Store.LightweightSession();

// Each event is in a stream of its own; the RoomNumber tag says which room it is about
var booking = session.Events.BuildEvent(new RoomBooked(3));
booking.WithTag(new RoomNumber(101));
session.Events.StartStream(Guid.NewGuid(), booking);

// One cleaning round covers two rooms, so it folds into both rooms' documents
var cleaning = session.Events.BuildEvent(new RoomCleaned());
cleaning.WithTag(new RoomNumber(101), new RoomNumber(102));
session.Events.StartStream(Guid.NewGuid(), cleaning);

await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L315-L331' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_tagging_events_for_a_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Tagging at each call site is easy to forget, and an event with no tag of the projection's type reaches no document, even
when the projection has an `Apply()` method for it. Prefer [tag rules](/events/dcb#tag-rules) or
[`[DcbTag]` members](/events/dcb#dcb-tag-attribute), which tag every append of an event type in one place.

## Inline or async

A single-tag projection runs with either lifecycle:

- **Inline**, it folds the events in the append's own transaction, reading the tags the events carry in memory.
- **Async**, the Solo daemon reads each event's stored tags back from the `fi_event_tag_*` tables, so it groups the
  events exactly the way the inline projection would have:

<!-- snippet: sample_fisher_registering_an_async_single_tag_projection -->
<a id='snippet-sample_fisher_registering_an_async_single_tag_projection'></a>
```cs
// The Solo daemon reads each event's stored RoomNumber tags back to group it
options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L219-L224' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_registering_an_async_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As for any multi-stream projection on SQLite, async is usually the better choice: an inline single-tag projection turns
every append into a write to a document that other streams' appends also write to. A full `RebuildProjectionAsync()`
works as it does for any projection.

## `[AggregateByTag]` documents {#aggregate-by-tag}

A self-aggregating document can name its tag type with `[AggregateByTag]` and be registered with `Snapshot<T>()`, with
no projection class at all:

<!-- snippet: sample_fisher_aggregate_by_tag_document -->
<a id='snippet-sample_fisher_aggregate_by_tag_document'></a>
```cs
// No projection class at all: the document says which tag groups its events
[AggregateByTag(typeof(RoomNumber))]
public class Housekeeping
{
    // Fisher needs an identity member: the value the tag wraps, or the tag itself
    public int Id { get; set; }
    public int Cleanings { get; set; }

    public static Housekeeping Create(RoomBooked e) => new();

    public void Apply(RoomCleaned e) => Cleanings++;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L62-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_aggregate_by_tag_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fisher_registering_an_aggregate_by_tag_document -->
<a id='snippet-sample_fisher_registering_an_aggregate_by_tag_document'></a>
```cs
options.Events.RegisterTagType<RoomNumber>("room");
options.Projections.Snapshot<Housekeeping>(SnapshotLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L240-L245' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_registering_an_aggregate_by_tag_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Fisher builds a closed `SingleTagProjection` over the document's identity member, so the identity member has to be the
tag type or the value it wraps.

::: warning
Every Fisher document needs an identity member, so an `[AggregateByTag]` document without an `Id` (of the tag type or
the value it wraps) is refused when the store is built. The tag type is an attribute argument, not a generic one, so a
Native AOT image refuses `Snapshot<T>()` of an `[AggregateByTag]` document by name; register
`new SingleTagProjection<TDoc, TTag, TId>()` with `Projections.Add(...)` there instead.
:::

## In a composite projection

`SingleTagProjection` classes and `[AggregateByTag]` documents work as members of a
[composite projection](/events/projections/composite), which is always asynchronous. The composite reads the stored tags
back for its members whenever any of them groups by tag:

<!-- snippet: sample_fisher_single_tag_projection_in_a_composite -->
<a id='snippet-sample_fisher_single_tag_projection_in_a_composite'></a>
```cs
options.Events.RegisterTagType<RoomNumber>("room");

// The composite reads the stored tags back for its tag-grouped members
options.Projections.CompositeProjectionFor("rooms", composite =>
{
    composite.Add(new RoomProjection());
    composite.Snapshot<Housekeeping>();
});
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L301-L312' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_single_tag_projection_in_a_composite' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning Before Fisher 2.1
A composite never read the stored tags back before Fisher 2.1, so an `IdentityFromTag()` member inside a composite built
nothing. Upgrade before you put a tag-grouped projection in a composite.
:::

## Rebuilding one tag value's document {#rebuilding-one-tag-value}

`Advanced.RebuildSingleTagAsync<T>()` folds one tag value's document again from nothing, over every event in the tenant
carrying the tag value, and commits it. Pass the tag or the value it wraps:

<!-- snippet: sample_fisher_rebuilding_one_tag_value -->
<a id='snippet-sample_fisher_rebuilding_one_tag_value'></a>
```cs
// The tag, or the int it wraps
await Store.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/single_tag_projections.cs#L351-L356' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_rebuilding_one_tag_value' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The paths fit Fisher's one writer per file and single-node Solo daemon, as `RebuildSingleStreamAsync` does:

- **An inline projection** is folded here over every committed event, in one transaction.
- **An async projection whose shard this process's daemon is running** (hosted, or built with
  `BuildProjectionDaemonAsync`) is rebuilt through that daemon, bound to the shard's next batch, so the fold commits with
  the shard's progression and cannot race it.
- **An async projection whose shard looks live but is not in this process** (another store object over the same file, or
  another process, which Fisher does not support) is refused with `IdentityRebuildRefusedException`.
- **Otherwise** it is folded here, reading only up to the shard's committed position, so the daemon does not apply the
  later events a second time when it next runs.

With `Events.EnableExtendedProgressionTracking` on, a daemon records when it stops, so its shard no longer looks live
once it has stopped.

A tag value whose events fold to nothing, or to a delete, leaves no document. A document type that no single-tag
projection produces, or that two of them produce, is an `ArgumentException`, and a value that is neither the tag, the value it wraps nor the document's
identity is an `ArgumentOutOfRangeException`. `IEventStore.RebuildSingleTagAsync` is the store-agnostic form, and
`IEventStore.SupportsSingleTagRebuild` is true.

## Things to know

- **Register the tag type** with `RegisterTagType<TTag>()`. Fisher only stores tags of a registered type, and the async
  daemon and rebuilds can only group by what was stored.
- **The tag type isn't a stream.** `FetchStreamAsync()`, `AggregateStreamAsync()` and `FetchForWriting()` never see a
  room's events as one stream. To decide something against one room's events, read them through a
  [DCB boundary](/events/dcb#writing-against-a-boundary) with `FetchForWritingByTags()`.
- **Tags belong to the event's tenant.** Under conjoined tenancy the same room number in two tenants is two documents.

## See also

- [Dynamic Consistency Boundary](/events/dcb), for registering tag types, tag rules and reading by tags
- [A projected document per tag value](/events/dcb#projecting-by-tag), the `IdentityFromTag()` example in the DCB docs
- [Stream-identity tags](/events/dcb#stream-identity-tags), the contrast case
