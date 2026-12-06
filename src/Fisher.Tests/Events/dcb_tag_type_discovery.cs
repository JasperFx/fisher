using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events.Dcb;

/*
 * fisher#721 — tag type discovery from projection identities (JasperFx 3.21.1, jasperfx#1349). The store-neutral facts
 * are DcbTagQueryAndConsistencyCompliance's, gated by SupportsTagTypeDiscovery. What is here is Fisher's own spelling:
 * the default, the table a discovered tag type gets, an explicit registration winning, and turning it off. It is the
 * compiled source of docs/events/dcb.md's "Tag types from projection identities".
 */

#region sample_dcb_discovered_tag_type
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
#endregion

public class dcb_tag_type_discovery : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("dcb-tag-discovery");
    private readonly List<DocumentStore> _stores = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        _database.Dispose();
    }

    private async Task<DocumentStore> StoreAsync(Action<StoreOptions>? configure = null)
    {
        var store = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.AutoCreateSchemaObjects = AutoCreate.All;

            opts.Events.AddEventType<ReadingRoomOpened>();
            opts.Events.AddEventType<ReaderSeated>();

            #region sample_dcb_tag_type_from_projection_identity
            // No RegisterTagType<ReadingRoomId>(): the projection's identity becomes a tag type
            opts.Projections.Snapshot<ReadingRoom>(SnapshotLifecycle.Inline);
            #endregion

            configure?.Invoke(opts);
        });

        _stores.Add(store);
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        return store;
    }

    private static async Task OpenRoomAsync(DocumentStore store, ReadingRoomId room)
    {
        await using var session = store.LightweightSession();

        var opened = session.Events.BuildEvent(new ReadingRoomOpened("North"));
        opened.WithTag(room);
        var seated = session.Events.BuildEvent(new ReaderSeated("Ada"));
        seated.WithTag(room);
        session.Events.StartStream(room.Value, opened, seated);

        await session.SaveChangesAsync(Token);
    }

    [Fact]
    public async Task a_projection_identity_is_a_tag_type_without_registering_it()
    {
        var store = await StoreAsync();

        var registration = store.Options.EventGraph.FindTagType(typeof(ReadingRoomId));
        registration.ShouldNotBeNull();
        registration.AggregateType.ShouldBe(typeof(ReadingRoom));
        registration.SimpleType.ShouldBe(typeof(Guid));

        // The suffix an explicit RegisterTagType<ReadingRoomId>() would get
        store.Options.EventGraph.TagTableName(registration).ShouldEndWith("fi_event_tag_reading_room_id");

        var room = new ReadingRoomId(Guid.NewGuid());
        await OpenRoomAsync(store, room);

        await using var query = store.QuerySession();

        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(room), Token)).Count.ShouldBe(2);

        var aggregate = await query.Events.AggregateByTagsAsync<ReadingRoom>(new EventTagQuery().Or(room), Token);
        aggregate.ShouldNotBeNull();
        aggregate.Seated.ShouldBe(1);
    }

    /// <summary>
    ///     <c>IdentityFromTag&lt;TTag&gt;()</c> with the tag type as the projection's own identity needs no registration
    ///     either: discovery runs before the startup check that refuses an unregistered tag type.
    /// </summary>
    [Fact]
    public async Task identity_from_tag_over_the_projection_identity_needs_no_registration()
    {
        var store = await StoreAsync(opts =>
        {
            opts.Events.AddEventType<ShelfStocked>();
            opts.Projections.Add(new ShelfCountProjection(), ProjectionLifecycle.Inline);
        });

        var shelf = new ShelfTag(Guid.NewGuid());

        await using (var session = store.LightweightSession())
        {
            var stocked = session.Events.BuildEvent(new ShelfStocked(4));
            stocked.WithTag(shelf);
            session.Events.StartStream(Guid.NewGuid(), stocked);
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<ShelfCount>(shelf, Token))!.Books.ShouldBe(4);
    }

    [Fact]
    public async Task an_explicit_registration_wins_over_discovery()
    {
        var store = await StoreAsync(opts => opts.Events.RegisterTagType<ReadingRoomId>("room"));

        var registration = store.Options.EventGraph.FindTagType(typeof(ReadingRoomId));
        registration.ShouldNotBeNull();
        registration.TableSuffix.ShouldBe("room");
        store.Options.EventGraph.TagTypes.Count(x => x.TagType == typeof(ReadingRoomId)).ShouldBe(1);
    }

    [Fact]
    public async Task with_discovery_off_a_tag_of_the_projection_identity_is_refused()
    {
        var store = await StoreAsync(opts =>
        {
            #region sample_dcb_turning_off_tag_type_discovery
            // Only the tag types registered with RegisterTagType, as in Fisher 1
            opts.Events.AutoDiscoverTagTypes = false;
            #endregion
        });

        store.Options.EventGraph.FindTagType(typeof(ReadingRoomId)).ShouldBeNull();

        await using var session = store.LightweightSession();
        var opened = session.Events.BuildEvent(new ReadingRoomOpened("South"));

        var refusal = Should.Throw<Exception>(() =>
        {
            opened.WithTag(new ReadingRoomId(Guid.NewGuid()));
            session.Events.StartStream(Guid.NewGuid(), opened);
        });

        refusal.Message.ShouldContain(nameof(ReadingRoomId));
        refusal.Message.ShouldContain("RegisterTagType");
    }
}
