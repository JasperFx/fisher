# Dynamic Consistency Boundary

DCB lets a consistency boundary be **a set of events matching a query**, rather than one stream. It is
the answer to the modelling problem where the thing you must be consistent about does not line up with
the aggregate you chose.

::: tip
For a worked tutorial, see [Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries) on jasperfx.net.
:::

The idea is the same in every Critter Stack event store. [Dynamic Consistency Boundaries in Practice](https://jasperfx.net/news/dynamic-consistency-boundaries-in-practice) works through it with Marten and Wolverine.

## Registering a tag type

A tag type wraps one primitive value: a `Guid`, `string`, `int`, `long`, `short` or, since Fisher 2.2, a
[`DateOnly`](#dateonly-tags).

<!-- snippet: sample_dcb_tag_type_definitions -->
<a id='snippet-sample_dcb_tag_type_definitions'></a>
```cs
// A tag type wraps one primitive: a Guid, string, int, long, short or DateOnly
public record LibraryMemberId(Guid Value);

public record LibraryBookId(Guid Value);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L18-L23' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_type_definitions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register each one when configuring the store. Each registered tag type gets a table:

<!-- snippet: sample_dcb_registering_tag_types -->
<a id='snippet-sample_dcb_registering_tag_types'></a>
```cs
// One fi_event_tag_<suffix> table per tag type
opts.Events.RegisterTagType<LibraryMemberId>("member");
opts.Events.RegisterTagType<LibraryBookId>("book");
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L132-L136' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_registering_tag_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`RegisterTagType<TTag>()` without a suffix takes it from the type name. Both overloads find the tag's inner value by
reflection. In a trimmed or [Native AOT](/configuration/native-aot#dcb-tag-types) application, name the inner type and
how to read it with `RegisterTagType<TTag, TInner>(id => id.Value)` instead.

<Badge type="tip" text="New in 2.2" /> A tag type wrapping any other value is refused where it is registered, by all
three `RegisterTagType` overloads (fisher#776), rather than when the store first builds its tag table:

```text
Unsupported tag value type 'DateTime' for tag type 'Hotel.BookingMoment'. Supported types: String, Guid, Int32, Int64,
Int16, DateOnly. A tag table keeps the tag's inner value in a column of that type, so wrap one of them instead.
```

A tag type registered some other way (through `EventRegistry` itself) is refused when the store is built, and
[discovery](#discovered-tag-types) passes over a projection identity wrapping an unsupported value with a logged warning
instead of registering it. `DateTime` and `DateTimeOffset` are not supported, because the same instant has more than one
text form. The list is JasperFx's `TagValueCodec.SupportedValueTypes`, shared with Marten and Polecat.

### A day as a tag <Badge type="tip" text="New in 2.2" /> {#dateonly-tags}

A day is a natural DCB key: a room's bookings for a night, or a team's capacity for a shift. Wrap a `DateOnly`
(fisher#779):

<!-- snippet: sample_dcb_date_only_tag -->
<a id='snippet-sample_dcb_date_only_tag'></a>
```cs
// A night as a DCB tag: TEXT holding yyyy-MM-dd in fi_event_tag_night
public record struct StayNight(DateOnly Value);

public record RoomBooked(string Room);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/date_only_tags.cs#L9-L14' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_date_only_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_dcb_registering_a_date_only_tag -->
<a id='snippet-sample_dcb_registering_a_date_only_tag'></a>
```cs
o.Events.RegisterTagType<StayNight>("night");
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/date_only_tags.cs#L36-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_registering_a_date_only_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The tag table's `value` column is TEXT holding JasperFx's `TagValueCodec.Format` text, `yyyy-MM-dd`, whatever the
culture or calendar of the process that wrote it. That one form is used everywhere a tag becomes text: the DCB
consistency check's keys in `fi_dcb_tag_version`, [tag value listing](#listing-a-tag-s-values), `EventQuery.TagValues`
and `HasTag()`. Tags read back with `QueryByTagsAsync(query, includeTags: true)` go through `TagValueCodec.Parse` and come
back as the tag type. Two processes with different cultures that tag the same day lock the same key, so the consistency
check sees each other's appends. Listing a tag's values returns days in date order, and a `Prefix` of `2026-12` selects a
month.

### Tag types from projection identities {#discovered-tag-types}

A projection keyed by a strong-typed identifier makes that identifier a tag type, with no `RegisterTagType` line
(fisher#721, as Marten does). Fisher registers it when the store is built, before it creates any table:

<!-- snippet: sample_dcb_discovered_tag_type -->
<a id='snippet-sample_dcb_discovered_tag_type'></a>
```cs
// A strong-typed identity, and an aggregate keyed by it
public readonly record struct ReadingRoomId(Guid Value);

public record ReadingRoomOpened(string Name);

public record ReaderSeated(string Reader);

public class ReadingRoom
{
    public ReadingRoomId Id { get; set; }
    public string Name { get; set; } = "";
    public int Seated { get; set; }

    public static ReadingRoom Create(ReadingRoomOpened e) => new() { Name = e.Name };

    public void Apply(ReaderSeated _) => Seated++;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_tag_type_discovery.cs#L15-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_discovered_tag_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_dcb_tag_type_from_projection_identity -->
<a id='snippet-sample_dcb_tag_type_from_projection_identity'></a>
```cs
// No RegisterTagType<ReadingRoomId>(): the projection's identity becomes a tag type
opts.Projections.Snapshot<ReadingRoom>(SnapshotLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_tag_type_discovery.cs#L64-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_type_from_projection_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ReadingRoomId` is now a tag type with its own table, `fi_event_tag_reading_room_id`, the same suffix
`RegisterTagType<ReadingRoomId>()` would give it, and `AggregateByTagsAsync<ReadingRoom>()` knows the aggregate it
bounds. The rules are JasperFx's `EventRegistry.DiscoverTagTypesFrom()`, shared with Marten:

- Only aggregate projections count (`Snapshot<T>()`, a single-stream or multi-stream projection), and their identity
  has to be a wrapper around one primitive. A `Guid`, `string`, `int`, `long`, `short` or `DateOnly` identity is never a
  tag.
- An explicit `RegisterTagType` wins, whichever order you write them in, so register the type yourself to choose the
  table suffix.
- Discovery works by reflection. An identity it can't register, which can happen in a trimmed or
  [Native AOT](/configuration/native-aot#dcb-tag-types) build, is logged as a warning naming the
  `RegisterTagType<TTag, TInner>` line to add. It never stops the store.

Discovery is on by default in Fisher 2. Each discovered tag type is a table in the file, created by the ordinary
migration, and it costs an append nothing unless the event carries that tag. To have only the tag types you register,
as in Fisher 1, turn it off (`RestoreV1Defaults()` does too):

<!-- snippet: sample_dcb_turning_off_tag_type_discovery -->
<a id='snippet-sample_dcb_turning_off_tag_type_discovery'></a>
```cs
// Only the tag types registered with RegisterTagType, as in Fisher 1
opts.Events.AutoDiscoverTagTypes = false;
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_tag_type_discovery.cs#L158-L161' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_turning_off_tag_type_discovery' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<Badge type="tip" text="New in 2.2" /> Discovery also registers the type of every [`[DcbTag]` member](#dcb-tag-attribute)
on an event type registered with `AddEventType()` (jasperfx#1451), as it already did for an event type a projection
handles. So a tag type that is only ever used through `[DcbTag]` needs no `RegisterTagType()` call either. Discovery sees
the event types registered when the store is built; register the event type, or the tag type, if Fisher would otherwise
first meet the event when it is appended.

::: warning Upgrading to Fisher 2.2
An application that registers events with `AddEventType()` and has `[DcbTag]` members on them gets a new, empty
`fi_event_tag_<suffix>` table for each tag type found that way, created by the ordinary additive migration the first
time the store applies its schema. Nothing is backfilled: events already stored are not tagged by it (see
[tagging events already stored](#tagging-events-already-stored)). Under `AutoCreate.None`, generate and apply the
migration first, or turn discovery off with `opts.Events.AutoDiscoverTagTypes = false`.
:::

## Tagging events

An event can get its tags from three places. Fisher applies them in this order, wherever the event is built: an ordinary
`Append` or `StartStream`, a boundary's `AppendOne`, or an aggregate handler.

1. Tags added explicitly with `WithTag()`.
2. Members of the event marked `[DcbTag]`.
3. Tag rules, in the order they were registered.

A source never adds a tag type that an earlier source already put on the event, so an explicit `WithTag()` always wins.
This is JasperFx's shared `EventRegistry.ApplyEventTags()`, which Marten 10 applies too.

::: warning
A tag of a type that was never registered is **refused when the event is appended**, whichever source it came from, with
a message naming the `RegisterTagType` line to add. Fisher can't store or query a tag it doesn't know, so accepting it
would write nothing.
:::

### Tagging an event explicitly

<!-- snippet: sample_dcb_tagging_events -->
<a id='snippet-sample_dcb_tagging_events'></a>
```cs
var notice = session.Events.BuildEvent(new LibraryNotice("Overdue"));
notice.WithTag(_ada, _book);
session.Events.StartStream(Guid.NewGuid(), notice);
await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L197-L202' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tagging_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Tag rules {#tag-rules}

A tag rule derives a tag from the event's own data. Use one when an event names its identifiers as primitives, or when
you would rather not repeat `WithTag()` at every append:

<!-- snippet: sample_dcb_tag_rule_events -->
<a id='snippet-sample_dcb_tag_rule_events'></a>
```cs
// These name the member as a plain Guid, so a rule derives the tag
public interface ILibraryMemberEvent
{
    Guid Member { get; }
}

public record FineCharged(Guid Member, decimal Amount) : ILibraryMemberEvent;

public record FinePaid(Guid Member, decimal Amount) : ILibraryMemberEvent;
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L36-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_rule_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_dcb_tag_rules -->
<a id='snippet-sample_dcb_tag_rules'></a>
```cs
// Declared on the interface, so it reaches every event that names a member
opts.Events.TagWith<ILibraryMemberEvent>(e => new LibraryMemberId(e.Member));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L153-L156' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A rule declared on a base type or an interface reaches every event assignable to it, and several rules can contribute
different tag types to one event. Return `null` to leave an event untagged.

Give `TagWith` a second type argument, the tag type the rule produces, and it tags the event exactly the same way:

<!-- snippet: sample_dcb_typed_tag_rules -->
<a id='snippet-sample_dcb_typed_tag_rules'></a>
```cs
// The second type argument is the tag type the rule produces
opts.Events.TagWith<ILibraryMemberEvent, LibraryMemberId>(e => new LibraryMemberId(e.Member));

// A struct tag type works too, and null still leaves the event untagged
opts.Events.TagWith<FineCharged, FinedMemberId>(e =>
    e.Amount == 0m ? null : new FinedMemberId(e.Member));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L254-L261' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_typed_tag_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Prefer the typed form. An untyped rule returns `object`, so nothing outside the rule knows which tag it adds until it
runs. A typed rule declares its tag type, so `EventRegistry.TagTypesFromRules(eventType)` can list it (counting rules
declared on base types and interfaces), and an Event Model, Wolverine's `describe-event-model` for one, can report the
tag on the event the same way it reports a `[DcbTag]` member. `TagEventsBy()` below can't declare its tag types, so an
Event Model won't show the tags it adds.

`TagEventsBy()` is one store-wide rule that returns every tag an event carries, or `null` for none:

<!-- snippet: sample_dcb_tag_events_by -->
<a id='snippet-sample_dcb_tag_events_by'></a>
```cs
opts.Events.TagEventsBy(data => data switch
{
    ILibraryMemberEvent e => [new LibraryMemberId(e.Member)],
    _ => null
});
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L215-L221' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_events_by' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`opts.Events.TagRules` lists what is registered.

### Tag members with `[DcbTag]` {#dcb-tag-attribute}

An event type can declare its own tags by marking properties or fields `[DcbTag]` (from `JasperFx.Events`). The event
needs no `WithTag()` call and no rule:

<!-- snippet: sample_dcb_tag_members -->
<a id='snippet-sample_dcb_tag_members'></a>
```cs
// The event declares its own tags. No WithTag() call, no tag rule
public record BookBorrowed(
    [property: DcbTag] LibraryMemberId Member,
    [property: DcbTag] LibraryBookId Book);

public record BookReturned(
    [property: DcbTag] LibraryMemberId Member,
    [property: DcbTag] LibraryBookId Book);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L25-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_members' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- On a record's primary constructor, write `[property: DcbTag]` so the attribute lands on the property.
- The member's type is the tag type. Since Fisher 2.2, [discovery](#discovered-tag-types) registers it for an event
  type registered with `AddEventType()` or handled by a projection. Otherwise register it yourself, or the event throws
  when it's built.
- A member whose value is `null` adds no tag.
- A member declared on a base type tags the derived events too.
- Two members of one tag type both add their value.

JasperFx's source generator writes a reader for each member, so nothing reflects over the event at runtime. See
JasperFx's [DCB tags](https://shared-libs.jasperfx.net/events/dcb-tags) page for the rules the generator follows.

### Tagging events already stored

`AssignTagWhere` tags every stored event that matches a predicate over `IEvent`, in the same transaction as whatever else
the session saves:

```cs
session.Events.AssignTagWhere(e => e.EventTypeName == "item_added", basketId);
await session.SaveChangesAsync();
```

The predicate goes through the same parser `Query<T>()` uses, over `IEvent` members resolved to `fi_events` columns
rather than `json_extract` paths. It can use [`HasTag`](#has-tag-in-linq) too.

::: tip
`IEvent.Timestamp` permits **range comparison** where a document's `DateTimeOffset` member does not —
same CLR type, but `fi_events.timestamp` is Fisher's fixed-width UTC format, chosen precisely so a
string comparison is an instant comparison.
:::

## Querying by tags

Every tag read is on `session.Events`, and a plain query session has all of them, as does a document session. They are
declared on JasperFx's shared `IQueryEventStore` too (JasperFx 3.21.1), so store-agnostic code can read tags through
it.

<!-- snippet: sample_dcb_query_by_single_tag -->
<a id='snippet-sample_dcb_query_by_single_tag'></a>
```cs
var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L179-L181' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_query_by_single_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Several tags (OR)

<!-- snippet: sample_dcb_query_multiple_tags_or -->
<a id='snippet-sample_dcb_query_multiple_tags_or'></a>
```cs
// Conditions are OR'd: every event carrying either tag, each event once
var either = await query.Events.QueryByTagsAsync(
    new EventTagQuery().Or(_ada).Or(_book));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L322-L326' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_query_multiple_tags_or' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Filtering by event type

<!-- snippet: sample_dcb_query_by_event_type -->
<a id='snippet-sample_dcb_query_by_event_type'></a>
```cs
// A condition can be narrowed to one event type
var fines = await query.Events.QueryByTagsAsync(
    EventTagQuery.For(_ada).AndEventsOfType<FineCharged>());
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L330-L334' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_query_by_event_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Archived events are left out, as they are from every other event read. That applies to
`QueryByTagsAsync`, `EventsExistAsync`, `AggregateByTagsAsync` and `FetchForWritingByTags`, and to the
boundary check at commit, so archiving a stream retires its events from every boundary they matched.

Under conjoined tenancy every tag read is scoped to the session's tenant.

### Tags in a LINQ `Where()` {#has-tag-in-linq}

`HasTag(value)` (from the `Fisher` namespace) is a tag predicate that composes with the ordinary event predicates in
one `Where()`:

<!-- snippet: sample_dcb_has_tag_in_where -->
<a id='snippet-sample_dcb_has_tag_in_where'></a>
```cs
// One predicate: a tag, an event type and a time window, ANDed in one Where()
var recentFines = await session.Events.QueryEventsAsync(e =>
    e.HasTag(_ada) && e.EventTypeName == fineType && e.Timestamp > since);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L388-L392' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_has_tag_in_where' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It works wherever Fisher translates a predicate over `IEvent`: `session.Events.QueryEventsAsync(...)`,
`AssignTagWhere(...)` and `IReadOnlyEventStore.QueryRawEvents().Where(...)`. AND several `HasTag` calls with each
other and with normal predicates, or negate one with `!`. For an OR across tags, or a tag narrowed by event type, use
`EventTagQuery` with `QueryByTagsAsync`.

`HasTag` of an unregistered tag type is refused when the query is translated. It renders the same
`seq_id in (select seq_id from <tag table> where value = ?)` term as `QueryByTagsAsync`.

### Reading an event's tags back

An event read back carries no tags unless you ask for them (fisher#707, JasperFx 3.20). Ask with
`QueryByTagsAsync(query, includeTags: true)`, or with `IncludeTags = true` on an `EventQuery`:

<!-- snippet: sample_dcb_read_tags_back -->
<a id='snippet-sample_dcb_read_tags_back'></a>
```cs
var events = await session.Events.QueryByTagsAsync(query, includeTags: true);
var page = await session.Events.QueryEventsAsync(new EventQuery { IncludeTags = true });
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/dcb_samples.cs#L35-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_read_tags_back' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each returned event's `Tags` then holds **every** tag it carries, not only the one that selected it, each as the
registered tag type and its strong-typed value. An event with no tags gets an empty list, so `null` always means
"not asked for". The tags cost one more statement per registered tag type, keyed on the returned events'
sequences; a read that does not ask runs nothing extra.

### Listing a tag's values

`IEventDatabase.FetchTagValuesAsync` (fisher#709, jasperfx#1317) lists the values one tag type has, a page at a time, each
with how many live events carry it and the first and last of their sequences. It is what a by-value view of a tag
starts from: one row per course, one row per student.

<!-- snippet: sample_dcb_list_tag_values -->
<a id='snippet-sample_dcb_list_tag_values'></a>
```cs
var database = (IEventDatabase)store.Database;
var page = await database.FetchTagValuesAsync(new TagValueQuery("course") { PageSize = 50 });
var next = await database.FetchTagValuesAsync(new TagValueQuery("course") { After = page.NextAfter });
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/dcb_samples.cs#L43-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_list_tag_values' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The tag is named by its CLR name or its table suffix. Paging is by value, never by offset: each page is one range
scan over the tag table's `(value, seq_id)` key, and `NextAfter` is null once nothing follows. Values are in
SQLite's order of the stored value, so a number tag orders numerically and a Guid tag by its lowercase text.
Archived events are not counted. Under conjoined tenancy `TenantId` counts one tenant's events. `Prefix` matches
the start of the value case-insensitively for ASCII.

## Aggregating by tags

`AggregateByTagsAsync` folds every event a tag query matches into an aggregate, or returns null when none match:

<!-- snippet: sample_dcb_fisher_boundary_aggregate -->
<a id='snippet-sample_dcb_fisher_boundary_aggregate'></a>
```cs
[BoundaryAggregate]
public partial class MemberLoanLimit
{
    public int OnLoan { get; set; }
    public decimal Fines { get; set; }

    public void Apply(BookBorrowed e) => OnLoan++;

    public void Apply(BookReturned e) => OnLoan--;

    public void Apply(FineCharged e) => Fines += e.Amount;

    public void Apply(FinePaid e) => Fines -= e.Amount;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L50-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_fisher_boundary_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_dcb_aggregate_by_tags -->
<a id='snippet-sample_dcb_aggregate_by_tags'></a>
```cs
var limit = await query.Events.AggregateByTagsAsync<MemberLoanLimit>(
    new EventTagQuery().Or(_ada));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L338-L341' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_aggregate_by_tags' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`EventsExistAsync` answers whether anything matches, without reading the events:

<!-- snippet: sample_dcb_events_exist -->
<a id='snippet-sample_dcb_events_exist'></a>
```cs
var hasHistory = await query.Events.EventsExistAsync(new EventTagQuery().Or(_ada));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L347-L349' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_events_exist' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## A projected document per tag value {#projecting-by-tag}

A multi-stream projection can group events by a tag rather than by stream. `IdentityFromTag<TTag>()` sends every event
carrying that tag to the document the tag's value identifies, whichever stream the event is in. An event with two tags
of the type goes to both documents, and an untagged event to none:

<!-- snippet: sample_identity_from_tag_projection -->
<a id='snippet-sample_identity_from_tag_projection'></a>
```cs
public class MemberAccount
{
    public Guid Id { get; set; }
    public int OnLoan { get; set; }
    public decimal Fines { get; set; }
}

public partial class MemberAccountProjection : Fisher.Projections.MultiStreamProjection<MemberAccount, Guid>
{
    public MemberAccountProjection()
    {
        // Every event tagged with a LibraryMemberId goes to that member's account, whichever stream it is in.
        // The identity is the Guid inside the tag.
        IdentityFromTag<LibraryMemberId>();
    }

    public void Apply(BookBorrowed e, MemberAccount account) => account.OnLoan++;

    public void Apply(BookReturned e, MemberAccount account) => account.OnLoan--;

    public void Apply(FineCharged e, MemberAccount account) => account.Fines += e.Amount;

    public void Apply(FinePaid e, MemberAccount account) => account.Fines -= e.Amount;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L67-L92' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It groups by every tag source: explicit `WithTag()` tags, `[DcbTag]` members and tag rules alike.

- **Inline**, the projection reads the tags the events carry in memory.
- **Async**, and on a **rebuild**, the daemon reads the tags back from the tag tables, so it groups exactly as the inline
  projection did:

<!-- snippet: sample_rebuilding_an_identity_from_tag_projection -->
<a id='snippet-sample_rebuilding_an_identity_from_tag_projection'></a>
```cs
// A rebuild reads the tags back from fi_event_tag_member, so it groups exactly as the live projection did
await daemon.RebuildProjectionAsync<MemberAccountProjection>(CancellationToken.None);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L543-L546' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_an_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
The tag type must be registered, or [discovered](#discovered-tag-types) because it is the projection's own identity.
`IdentityFromTag<TTag>()` over a tag type that is neither is refused when the store starts,
with a message naming the `RegisterTagType` line to add. Without that refusal an inline projection would build
documents from tags in memory that were never stored, and an async projection or a rebuild would then silently build
nothing.
:::

The document's identity is the tag's inner value (a `Guid` above), or the tag type itself. A `record` class tag works
as the identity, as a `record struct` does.

### `SingleTagProjection` {#single-tag-projection}

When a tag's only job in the projection is to be its grouping, `SingleTagProjection<TDoc, TTag, TId>` (keyed by the value
the tag wraps) or `SingleTagProjection<TDoc, TTag>` (keyed by the tag itself) says so in the type (Fisher 2.1, the same
shape as Marten 10.2 and Polecat 6.2). It is a multi-stream projection whose constructor declares
`IdentityFromTag<TTag>()`, so everything above applies. It is the form for a tag whose events are spread over many
streams, such as a room number; a tag whose value is a stream's identity is better served by a
[stream-identity tag](#stream-identity-tags) and a single-stream projection:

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

A self-aggregating document marked `[AggregateByTag(typeof(TTag))]` and registered with `Snapshot<T>()` is the same
projection with no projection class, and `Advanced.RebuildSingleTagAsync<T>(tagValue)` rebuilds one tag value's document.
Registration, the inline and async lifecycles, [`[AggregateByTag]` documents](/events/projections/single-tag-projections#aggregate-by-tag),
composites, [rebuilding one tag value](/events/projections/single-tag-projections#rebuilding-one-tag-value) and the
limits are all in [Single Tag Projections](/events/projections/single-tag-projections).

## Writing against a boundary

`FetchForWritingByTags` folds the boundary's events into an aggregate and remembers what it read. Decide against the
aggregate, and append through the boundary:

<!-- snippet: sample_dcb_fetch_for_writing_by_tags -->
<a id='snippet-sample_dcb_fetch_for_writing_by_tags'></a>
```cs
var boundary = await session.Events.FetchForWritingByTags<MemberLoanLimit>(
    new EventTagQuery().Or(_ada));

if (boundary.Aggregate is { OnLoan: < 5, Fines: 0 })
{
    // Tagged by its [DcbTag] members, so it lands inside the boundary it was decided against
    boundary.AppendOne(new BookBorrowed(_ada, new LibraryBookId(Guid.NewGuid())));
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L467-L476' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_fetch_for_writing_by_tags' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An event appended through the boundary gets its tags from all three sources, so an event that declares `[DcbTag]`
members, or that a rule tags, lands inside the boundary it was decided against without a `WithTag()` call.

### Which stream an appended event lands on {#which-stream}

An event appended through `AppendOne()` or `AppendMany()` belongs to exactly one stream, although all of its tags are
written. The tags pick the stream, in the order they were added:

- **The first tag whose tag type was registered with `ForAggregate<T>()` names the stream.** The tag's value is the
  stream identity, and the event is appended to that stream, which is created if it doesn't exist yet with `T` as its
  aggregate type. Every event carrying the same value of that tag ends up in the same stream.
- **A tag value has to fit the store's stream identity.** With `StreamIdentity.AsString`, any value can name a stream.
  With the default Guid identity, only a `Guid` value can, so a `ForAggregate` tag type that wraps a `string`, `int` or
  `long` is passed over.
- **When no tag names a stream, the event starts a new stream of its own**, with a new id, every time it is appended.

The sample above registers its tag types without `ForAggregate`, so every `BookBorrowed` it appends starts a stream of
its own. To keep a member's loans in one stream, name the aggregate on the tag type:

<!-- snippet: sample_dcb_for_aggregate -->
<a id='snippet-sample_dcb_for_aggregate'></a>
```cs
// Boundary appends tagged with a member go to that member's stream
opts.Events.RegisterTagType<LibraryMemberId>("member").ForAggregate<MemberLoanLimit>();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_boundary_append_stream_routing.cs#L36-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_for_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ForAggregate` isn't required to read or decide by tags. `QueryByTagsAsync`, `AggregateByTagsAsync` and
`FetchForWritingByTags` find the events by their tags either way, and the commit check covers them. What changes is the
stream view: without it, nothing gathers the boundary's events into one stream, so `FetchStreamAsync`,
`AggregateStreamAsync` and single-stream projections see one event per stream. A tag type that Fisher
[discovers from a projection's identity](#discovered-tag-types) is already associated with the projected type, so it
names streams too.

#### Stream-identity tags {#stream-identity-tags}

Since Fisher 2.1 (JasperFx 3.25), a tag type can be declared a **stream identity**: its value *is* the identity of the
stream its events belong to. An event a boundary appends goes to the stream its stream-identity tag keys, ahead of any
`ForAggregate` tag, so a single-stream projection of that stream sees every event appended for it:

<!-- snippet: sample_fisher_registering_a_stream_identity_tag -->
<a id='snippet-sample_fisher_registering_a_stream_identity_tag'></a>
```cs
// Events a DCB boundary appends with a FolioId tag go to the folio's stream
options.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity();
options.Events.RegisterTagType<GuestId>("guest").AsStreamIdentity();

// A plain tag, as before
options.Events.RegisterTagType<FolioRoom>("folio_room");

// So Folio can be an ordinary snapshot of that stream
options.Projections.Snapshot<Folio>(SnapshotLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/stream_identity_tags.cs#L89-L101' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_registering_a_stream_identity_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- An event carrying two different stream-identity values is refused with `AmbiguousTagStreamException`, unless exactly
  one tag type is declared `AsStreamIdentity(primary: true)`, which then wins.
- A stream-identity tag type has to fit the store's stream identity: a string tag on a Guid store is refused when the
  store is built.
- The boundary's DCB check still guards the decision, and the stream's version still guards an aggregate writer that
  loaded the same stream with `FetchForWriting`. Under Fisher's one writer per file the two commits are serialized; the
  loser fails its own check.
- The usage descriptor reports `IsStreamIdentity` and `IsPrimaryStreamIdentity` for each tag type.

If anything matching the boundary's query changed in the meantime, `SaveChangesAsync` throws a
`DcbConcurrencyException`. Read the boundary again and decide again:

<!-- snippet: sample_dcb_handling_concurrency -->
<a id='snippet-sample_dcb_handling_concurrency'></a>
```cs
try
{
    await session.SaveChangesAsync();
}
catch (DcbConcurrencyException e)
{
    // Something matching the boundary's query was appended after it was read. Read it again and
    // decide again; e.ConflictingSequence, e.ConflictingEventType and e.ConflictingTags say what moved.
    e.ConflictingEventType.ShouldNotBeNull();
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_parity.cs#L489-L500' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_handling_concurrency' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The boundary records the highest sequence it saw. At commit, Fisher checks **inside the write
transaction, before anything is written**, that no later event matches the query — and fails the
commit if one does.

The same check fails the commit when something changed the events the boundary read without appending
(fisher#635, as on Marten): a tombstone, an archive or un-archive, an `AssignTagWhere`, or a compaction or
event replacement that touched them. Each of those moves a version per tag value in `fi_dcb_tag_version`,
for every tag on the events it touched. The boundary reads those versions before it reads the events, and
the commit compares them. A condition that names an event type is checked against that type's version, so
tombstoning a stream whose tagged events are of another type does not fail it. Appends do not move the
versions: the sequence check above already covers them.

A tombstone deletes the version of a tag no event carries any more, so the tag value does not outlive the
stream. Versions come from `fi_dcb_tag_version_sequence` and never repeat.

### What moved

`DcbConcurrencyException` says where the boundary moved, not only that it did (fisher#706, JasperFx 3.20):

- `ConflictingSequence`: the first event past the boundary's last sequence that matches its query.
- `ConflictingEventType`: that event's stored type name.
- `ConflictingTags`: the query's tag values that the conflicting events carry, all of them. For a boundary over a course and a
  student, it says whether the course moved, the student, or both.

The message carries the same values, because a dead letter or a log line keeps only the exception's type and
message. The event is read by the statement that detects the violation, so a successful commit pays nothing
for it; the tags are read only when the commit fails. A boundary that failed because a tombstone, archive,
`AssignTagWhere` or compaction changed what it read has no new event to name, so those members are null and
empty.

::: tip
Checking *after* would be checking against the session's own appends. Checking *outside* the
transaction would prove nothing, because `BEGIN IMMEDIATE` is what holds the write lock.
:::

::: tip
A boundary over an **empty result still enforces consistency**: the last-seen sequence is 0, and any
later matching event exceeds it.
:::

## Identity-less boundary aggregates

An aggregate reached only through a tag boundary is keyed to no stream, so requiring it to carry a
`Guid Id` would be asking for a member the model has no use for. Mark it `[BoundaryAggregate]` (from
`JasperFx.Events.Aggregation`) and leave the identity off:

<!-- snippet: sample_dcb_boundary_aggregate -->
<a id='snippet-sample_dcb_boundary_aggregate'></a>
```cs
[BoundaryAggregate]
public partial class ShowSeating
{
    public HashSet<string> Reserved { get; } = [];

    public void Apply(SeatReserved e) => Reserved.Add(e.Seat);

    public void Apply(SeatReleased e) => Reserved.Remove(e.Seat);
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/dcb_samples.cs#L19-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_boundary_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Keep the type `partial`: the marker is what makes JasperFx's source generator emit a dispatcher for
it, and the generator attaches that to the type. The attribute must sit on the aggregate **in its own
defining assembly** — that is the compilation the evolver is emitted into, and the assembly the
runtime scans when resolving it. A `[BoundaryAggregate]` type with no `Evolve`, `Apply` or `Create` method
to fold events with fails the build with `JFXEVT007`; see JasperFx's
[Build Diagnostics](https://shared-libs.jasperfx.net/codegen/diagnostics).

### Inferred boundary aggregates <Badge type="tip" text="New in 2.3" /> {#inferred-boundary-aggregates}

The marker isn't needed when the aggregate's own assembly uses the type as a boundary. JasperFx's source
generator (JasperFx 3.34 and later) treats an identity-less aggregate as a boundary aggregate when that
assembly calls `FetchForWritingByTags<T>()` or `AggregateByTagsAsync<T>()` with it, takes an
`IEventBoundary<T>` parameter, or uses it as a Wolverine `[DcbModel]`, `[BoundaryModel]` or
`[ReadDcbModel]`:

<!-- snippet: sample_dcb_inferred_boundary_aggregate -->
<a id='snippet-sample_dcb_inferred_boundary_aggregate'></a>
```cs
// A boundary aggregate with no [BoundaryAggregate] marker and no identity. The
// FetchForWritingByTags<TheaterSeatCount>() and AggregateByTagsAsync<TheaterSeatCount>() calls
// below, in this same assembly, are what make the source generator treat it as one.
public partial class TheaterSeatCount
{
    public int Reserved { get; set; }

    public void Apply(TheaterSeatReserved _) => Reserved++;

    public void Apply(TheaterSeatReleased _) => Reserved--;
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Events/dcb_inferred_boundary_aggregate.cs#L15-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_inferred_boundary_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Fisher asks JasperFx's `BoundaryAggregates.IsBoundaryAggregate(type)` which types those are, so an inferred
boundary aggregate is fetched exactly like one marked `[BoundaryAggregate]`. Before 2.3 Fisher looked for the
attribute alone, and an inferred one failed because it was resolved as an ordinary aggregate that needs an `Id`
([fisher#788](https://github.com/JasperFx/fisher/issues/788)).

::: warning
The marker, or a use the generator can see, is the whole opt-in, and an identity-less aggregate with
**neither** is still refused. A bare no-`Id` aggregate is far more often a forgotten identity than a
deliberate boundary aggregate, so the generator emits nothing for one and Fisher declines to resolve it —
deliberately, rather than inventing an identity that would leave the dispatcher unmatched later. The
generator only sees uses in the aggregate's **own** assembly, so a boundary aggregate used only from
another assembly still needs `[BoundaryAggregate]` (the generator's `JFXEVT022` warning points this out).
:::

::: tip
An aggregate that already has an `Id` needs no marker and is unaffected. `[BoundaryAggregate]` is only
for the identity-less case, and the `string` identity it implies is vestigial — nothing on the DCB
path reads it.
:::

::: tip
This bites late without the marker. `FetchForWritingByTags` only folds an aggregate when the query
**finds events**, so a boundary over an empty result — the ordinary "this must not exist yet"
assertion — works either way, and the failure arrives the first time the boundary actually matches
something.
:::

::: tip
`[BoundaryAggregate]` is a JasperFx marker rather than a Fisher one, so a model carrying it ports
between the stores. Fisher honoured it first, in 1.0.5; Polecat's DCB page documented it well before
its source implemented it, which Polecat closed in 5.21.0
([polecat#521](https://github.com/JasperFx/polecat/issues/521)). Against an older Polecat an
identity-less boundary aggregate still fails there.
:::

## How tag rows are stored

One `fi_event_tag_<suffix>` table per tag type, with a composite primary key **leading with `value`**.
That key is load-bearing twice over:

- a tag query filters on `value`, so leading with it makes the lookup a range scan;
- it is what lets both the append path and `AssignTagWhere` write `on conflict do nothing` instead of
  reading first — which is where **idempotency** comes from.

### Tags are written after the batch, inside its transaction

A tag row is keyed by the `seq_id` SQLite assigns on insert, which Fisher only learns from the
[trailing sequence read-back](/events/appending#how-the-append-works) — so there is nothing to write
until the appends postprocess.

::: warning
Committing tags separately would leave an event visible but untagged, and to a tag query that is
indistinguishable from an event that was never tagged.
:::

### The query shape

Each condition becomes a `seq_id in (select seq_id from <tag table> where value = ?)` subselect, OR'd
together.

::: tip
**Subselects rather than joins**, because joining several tag tables multiplies rows when one event
carries two matching tags — and the caller expects each event once.
:::

Ordering is by `seq_id`, since a tag query spans streams and version is not a global order.

### Guid tag values

Bound as lowercase canonical text, the same trap as everywhere else. Bound any other way, every lookup
returns nothing.

### DateOnly tag values <Badge type="tip" text="New in 2.2" />

Written as `TagValueCodec.Format`'s invariant `yyyy-MM-dd` TEXT and read back through `TagValueCodec.Parse`, never the
current culture's date format, which under `th-TH` or `ar-SA` would not even be the same year.

## Batched DCB reads

```cs
var batch = session.CreateBatchQuery();

var exists = batch.EventsExist(queryA);
var boundary = batch.FetchForWritingByTags<Basket>(queryB);

await batch.Execute();
```

The batch is where DCB is most useful: several boundaries opened against **one coherent view**, since
the reads run back to back on one connection with nothing interleaved.

A read-only decision needs no boundary. `batch.Events.QueryByTags(query)` and `batch.Events.AggregateByTags<T>(query)`
(also on the batch itself) read exactly as `QueryByTagsAsync` and `AggregateByTagsAsync` do, and capture nothing for
`SaveChangesAsync` to check (Fisher 2.1, as Marten's batch). They work from a query session, and an empty query is
refused when the read is declared:

```cs
var batch = session.CreateBatchQuery();

var events = batch.Events.QueryByTags(new EventTagQuery().Or<StudentId>(studentId));
var enrollment = batch.Events.AggregateByTags<StudentCourseEnrollment>(
    new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId));
var student = batch.Load<Student>(studentId.Value);

await batch.Execute();
```

::: warning
It is not a performance feature on Fisher. See [Batched Queries](/documents/querying/batched-queries)
for why, and for the failure-handling contract.
:::

## Tags and rewriting

- **Replacing an event deletes its tag rows.** A tag describes the event that was *appended*, so
  carrying it over would let a tag query return the replacement as though it were the tagged event.
- **Deleting events clears tag rows first.** `fi_event_tag_*` has a real foreign key to
  `fi_events(seq_id)` and enforcement is on, so the other order fails with `FOREIGN KEY constraint
  failed`.
- **[Compacting](/events/rewriting#stream-compacting) removes every compacted event's tags**, including
  the replaced one. Keeping the last event's tag while deleting the rest is the one outcome that is
  neither "the stream is still tagged" nor "the tagged events are gone".

## Raised events from projections

An [event-emitting async projection](/events/projections/async-daemon#event-emitting-projections)
routes its raised events through Fisher's own append operation precisely so they get the sequence
read-back — queuing bare per-event operations would silently make raised events **untaggable**.
