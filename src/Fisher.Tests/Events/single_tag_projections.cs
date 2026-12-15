using Fisher.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Events.SingleTag;

#region sample_fisher_single_tag_projection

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

#endregion

#region sample_fisher_single_tag_projection_keyed_by_the_tag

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

#endregion

#region sample_fisher_aggregate_by_tag_document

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

#endregion

[AggregateByTag(typeof(RoomNumber))]
public class RoomLog
{
    public int Cleanings { get; set; }

    public static RoomLog Create(RoomBooked e) => new();

    public void Apply(RoomCleaned e) => Cleanings++;
}

/// <summary>
///     jasperfx#1420 (Marten 10.2 / Polecat 6.2 parity): Fisher's <see cref="SingleTagProjection{TDoc,TTag,TId}" />,
///     <c>[AggregateByTag]</c> documents and <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c>, beyond the shared
///     <c>SingleTagProjectionCompliance</c> suite: a projection subclass, the struct-tag identity, the Solo daemon's
///     paths, composite members and the refusals.
/// </summary>
public class single_tag_projections : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("single-tag");
    private DocumentStore? _store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DocumentStore Store => _store!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_store is not null) await _store.DisposeAsync();
        _database.Dispose();
    }

    private DocumentStore build(Action<StoreOptions> configure)
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.EnableExtendedProgressionTracking = true;
            options.Events.AddEventType<RoomBooked>();
            options.Events.AddEventType<RoomCleaned>();
            options.Events.AddEventType<RoomRetired>();
            options.Events.RegisterTagType<RoomNumber>("room");
            options.Events.RegisterTagType<SuiteNumber>("suite");
            configure(options);
        });

        return _store;
    }

    // Every event in a stream of its own: only the tag brings a room's events together
    private async Task appendAsync(object body, params int[] rooms)
    {
        await using var session = Store.LightweightSession();
        var e = session.Events.BuildEvent(body);
        foreach (var room in rooms)
        {
            e.WithTag(new RoomNumber(room));
            e.WithTag(new SuiteNumber(room));
        }

        session.Events.StartStream(Guid.NewGuid(), e);
        await session.SaveChangesAsync(Ct);
    }

    private async Task seedAsync()
    {
        await appendAsync(new RoomBooked(3), 101);
        await appendAsync(new RoomCleaned(), 101);
        await appendAsync(new RoomBooked(2), 102);
        await appendAsync(new RoomCleaned(), 101, 102);
    }

    private async Task<T?> loadAsync<T>(int id) where T : class
    {
        await using var query = Store.QuerySession();
        return await query.LoadAsync<T>(id, Ct);
    }

    private async Task corruptAsync<T>(T document) where T : notnull
    {
        await using var session = Store.LightweightSession();
        session.Store(document);
        await session.SaveChangesAsync(Ct);
    }

    // Started, caught up and stopped. Extended progression tracking records the stop, so the shard does not look
    // live afterwards.
    private async Task catchUpAsync()
    {
        using var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task an_inline_projection_subclass_folds_events_from_many_streams_by_tag()
    {
        build(options =>
        {
            #region sample_fisher_registering_a_single_tag_projection

            options.Events.RegisterTagType<RoomNumber>("room");
            options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Inline);

            #endregion
        });

        await seedAsync();

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        (await loadAsync<Room>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);

        await appendAsync(new RoomRetired(), 101);
        (await loadAsync<Room>(101)).ShouldBeNull();
        (await loadAsync<Room>(102)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_struct_tag_can_be_the_documents_identity()
    {
        build(options => options.Projections.Add(new SuiteCardProjection(), ProjectionLifecycle.Inline));

        await seedAsync();
        await appendAsync(new RoomBooked(4), 101);

        await using var query = Store.QuerySession();
        (await query.LoadAsync<SuiteCard>(new SuiteNumber(101), Ct)).ShouldNotBeNull().Nights.ShouldBe(7);
    }

    [Fact]
    public async Task an_async_projection_folds_through_the_solo_daemon()
    {
        build(options =>
        {
            #region sample_fisher_registering_an_async_single_tag_projection

            // The Solo daemon reads each event's stored RoomNumber tags back to group it
            options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Async);

            #endregion
        });

        await seedAsync();
        await catchUpAsync();

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_registers_with_snapshot()
    {
        build(options =>
        {
            #region sample_fisher_registering_an_aggregate_by_tag_document

            options.Events.RegisterTagType<RoomNumber>("room");
            options.Projections.Snapshot<Housekeeping>(SnapshotLifecycle.Inline);

            #endregion
        });

        await seedAsync();

        (await loadAsync<Housekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<Housekeeping>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    [Fact]
    public void an_aggregate_by_tag_document_without_an_identity_member_is_refused()
    {
        var refused = Should.Throw<InvalidProjectionException>(() =>
            build(options => options.Projections.Snapshot<RoomLog>(SnapshotLifecycle.Inline)));

        refused.Message.ShouldContain("no identity member");
    }

    /// <summary>
    ///     A composite loads the events once for all of its members, so it has to read the stored tags back when any
    ///     member groups by them. The composite itself never sets <c>IncludeEventTags</c>, so without that the
    ///     <c>[AggregateByTag]</c> member slices events with no tags and builds nothing (Marten 10.2, polecat#1229).
    /// </summary>
    [Fact]
    public async Task an_aggregate_by_tag_document_in_a_composite()
    {
        build(options => options.Projections.CompositeProjectionFor("rooms",
            composite => composite.Snapshot<Housekeeping>()));

        await seedAsync();
        await catchUpAsync();

        (await loadAsync<Housekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<Housekeeping>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    /// <inheritdoc cref="an_aggregate_by_tag_document_in_a_composite" />
    [Fact]
    public async Task an_identity_from_tag_member_of_a_composite()
    {
        build(options => options.Projections.CompositeProjectionFor("rooms",
            composite => composite.Add(new RoomProjection())));

        await seedAsync();
        await catchUpAsync();

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);
    }

    [Fact]
    public async Task a_single_tag_projection_and_an_aggregate_by_tag_document_in_one_composite()
    {
        build(options =>
        {
            #region sample_fisher_single_tag_projection_in_a_composite

            options.Events.RegisterTagType<RoomNumber>("room");

            // The composite reads the stored tags back for its tag-grouped members
            options.Projections.CompositeProjectionFor("rooms", composite =>
            {
                composite.Add(new RoomProjection());
                composite.Snapshot<Housekeeping>();
            });

            #endregion
        });

        #region sample_fisher_tagging_events_for_a_single_tag_projection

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

        #endregion

        await catchUpAsync();

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(1);

        (await loadAsync<Housekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    [Fact]
    public async Task rebuilding_one_tag_value_of_an_inline_projection()
    {
        build(options => options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Inline));

        await seedAsync();
        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });
        await corruptAsync(new Room { Id = 102, Nights = 99, Cleanings = 99 });

        #region sample_fisher_rebuilding_one_tag_value

        // The tag, or the int it wraps
        await Store.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101));

        #endregion

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        // Only that tag value's document
        (await loadAsync<Room>(102)).ShouldNotBeNull().Nights.ShouldBe(99);

        await Store.Advanced.RebuildSingleTagAsync<Room>(102, token: Ct);
        (await loadAsync<Room>(102)).ShouldNotBeNull().Nights.ShouldBe(2);
    }

    /// <summary>
    ///     With no daemon running the shard, the fold reads only up to the shard's committed position, so the daemon does
    ///     not apply a later event a second time when it next runs. Fails if the ceiling is dropped: the rebuilt room
    ///     would already have the 10 nights, and the catch-up would add them again.
    /// </summary>
    [Fact]
    public async Task rebuilding_an_async_projection_with_no_daemon_folds_up_to_the_committed_position()
    {
        build(options => options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Async));

        await seedAsync();
        await catchUpAsync();

        // After the shard's committed position: the daemon applies this when it next runs
        await appendAsync(new RoomBooked(10), 101);
        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });

        await Store.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101), token: Ct);

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        // And the daemon picks up from there without applying anything twice
        await catchUpAsync();

        (await loadAsync<Room>(101)).ShouldNotBeNull().Nights.ShouldBe(13);
    }

    /// <summary>
    ///     The Solo daemon this store built in this process runs the shard, so the rebuild is bound to its next batch.
    ///     The progression row was written moments ago, so the offline path would have been refused as live elsewhere;
    ///     that it succeeds is what shows it went through the daemon.
    /// </summary>
    [Fact]
    public async Task rebuilding_an_async_projection_goes_through_the_running_daemon()
    {
        build(options =>
        {
            options.Events.EnableExtendedProgressionTracking = false;
            options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Async);
        });

        await seedAsync();

        using var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);

        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });

        await Store.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101), token: Ct);

        var room = (await loadAsync<Room>(101)).ShouldNotBeNull();
        room.Nights.ShouldBe(3);
        room.Cleanings.ShouldBe(2);

        await daemon.StopAllAsync();
    }

    /// <summary>
    ///     A daemon of another store object over the same file is one this store cannot reach, which is as far as Fisher's
    ///     single-node Solo daemon goes: the rebuild is refused rather than racing it.
    /// </summary>
    [Fact]
    public async Task a_daemon_this_store_cannot_reach_makes_the_rebuild_refuse()
    {
        build(options =>
        {
            options.Events.EnableExtendedProgressionTracking = false;
            options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Async);
        });

        await seedAsync();

        await using var other = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.RegisterTagType<RoomNumber>("room");
            options.Events.RegisterTagType<SuiteNumber>("suite");
            options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Async);
        });

        using var daemon = await other.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);

        await corruptAsync(new Room { Id = 101, Nights = 99, Cleanings = 99 });

        var refused = await Should.ThrowAsync<IdentityRebuildRefusedException>(() =>
            Store.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101), token: Ct));
        refused.Reason.ShouldBe(IdentityRebuildRefusal.ShardLiveOnAnotherNode);

        (await loadAsync<Room>(101)).ShouldNotBeNull().Nights.ShouldBe(99);

        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task rebuilding_refuses_a_document_no_single_tag_projection_produces()
    {
        build(options => options.Projections.Add(new RoomProjection(), ProjectionLifecycle.Inline));

        await Should.ThrowAsync<ArgumentException>(() =>
            Store.Advanced.RebuildSingleTagAsync<Housekeeping>(new RoomNumber(101), token: Ct));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            Store.Advanced.RebuildSingleTagAsync<Room>(Guid.NewGuid(), token: Ct));
    }

    [Fact]
    public void the_event_store_says_it_rebuilds_one_tag_value()
    {
        build(_ => { });
        ((IEventStore)Store).SupportsSingleTagRebuild.ShouldBeTrue();
    }
}
