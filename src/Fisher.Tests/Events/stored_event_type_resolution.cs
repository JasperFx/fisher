using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Fisher.Linq;

namespace Fisher.Tests.Events;

/// <summary>
///     fisher#795: how a stored event reads back when its type is not the one that wrote it. A row resolves to the
///     registered type stored under its type name first, and a row no name resolves fails the read, as in Marten and
///     Polecat.
/// </summary>
public class stored_event_type_resolution : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("stored-event-types");

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private DocumentStore StoreFor(Action<StoreOptions>? configure = null)
        => DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.Events.RegisterTagType<HarborTagId>("harbor");
            configure?.Invoke(o);
        });

    /// <summary>
    ///     The old type is still loaded in the process, so its <c>dotnet_type</c> resolves. It used to win, and the
    ///     row read back as the old type.
    /// </summary>
    [Fact]
    public async Task an_event_type_moved_to_another_namespace_reads_back_as_the_registered_type()
    {
        var streamId = Guid.NewGuid();

        await using (var before = StoreFor())
        {
            await using var session = before.LightweightSession();
            session.Events.StartStream(streamId, new BeforeTheMove.VesselBerthed("Endurance"));
            await session.SaveChangesAsync(Token);
        }

        await using var after = StoreFor(o => o.Events.AddEventType<AfterTheMove.VesselBerthed>());
        await using var query = after.QuerySession();

        var events = await query.Events.FetchStreamAsync(streamId, token: Token);
        events.Single().Data.ShouldBeOfType<AfterTheMove.VesselBerthed>().Vessel.ShouldBe("Endurance");
    }

    /// <summary>
    ///     A row neither name resolves used to be left out of the stream, so an aggregate folded without it. Every read
    ///     that hands back events now throws, and names the row.
    /// </summary>
    [Fact]
    public async Task an_event_of_an_unknown_type_fails_every_read_that_returns_it()
    {
        await using var store = StoreFor();
        var streamId = Guid.NewGuid();
        var harbor = new HarborTagId(Guid.NewGuid());

        await using (var session = store.LightweightSession())
        {
            var known = session.Events.BuildEvent(new BeforeTheMove.VesselBerthed("Known"));
            known.WithTag(harbor);
            var unknown = session.Events.BuildEvent(new BeforeTheMove.VesselBerthed("Unknown"));
            unknown.WithTag(harbor);
            session.Events.StartStream(streamId, known, unknown);
            await session.SaveChangesAsync(Token);
        }

        long sequence;
        await using (var connection = await store.Database.OpenConnectionAsync(Token))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "update fi_events set type = 'no_such_type', "
                                  + "dotnet_type = 'No.Such.Type, NoSuchAssembly' where version = 2 returning seq_id";
            sequence = (long)(await command.ExecuteScalarAsync(Token))!;
        }

        await using var query = store.QuerySession();

        var ex = await Should.ThrowAsync<UnknownEventTypeException>(() => query.Events.FetchStreamAsync(streamId, token: Token));
        ex.Message.ShouldContain("No.Such.Type");

        await Should.ThrowAsync<UnknownEventTypeException>(
            () => query.Events.QueryEventsAsync(x => x.StreamId == streamId, token: Token));
        IQueryable<IEvent> raw = ((IEventStore)store).OpenReadOnlyEventStore().QueryRawEvents()
            .Where(x => x.StreamId == streamId);
        await Should.ThrowAsync<UnknownEventTypeException>(
            async () => await JasperFx.Events.Documents.DocumentQueryableExtensions.ToListAsync(raw, Token));
        await Should.ThrowAsync<UnknownEventTypeException>(
            () => query.Events.QueryByTagsAsync(new EventTagQuery().Or(harbor), Token));
        await Should.ThrowAsync<UnknownEventTypeException>(
            async () => await query.Events.LoadAsync(await unknownEventIdAsync(store, sequence), Token));
    }

    /// <summary>
    ///     marten#6457 parity: a row written by another writer, with an alias this store never registered and no
    ///     <c>dotnet_type</c> at all (NULL or empty), is an <see cref="UnknownEventTypeException" /> naming the alias.
    ///     Marten read the NULL column eagerly and threw an <see cref="InvalidCastException" /> instead.
    /// </summary>
    [Theory]
    [InlineData("null")]
    [InlineData("empty")]
    public async Task an_unregistered_alias_with_no_dotnet_type_is_an_unknown_event_type(string dotnetType)
    {
        await using var store = StoreFor();
        var streamId = Guid.NewGuid();

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(streamId, new BeforeTheMove.VesselBerthed("Known"),
                new BeforeTheMove.VesselBerthed("Foreign"));
            await session.SaveChangesAsync(Token);
        }

        await using (var connection = await store.Database.OpenConnectionAsync(Token))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "update fi_events set type = 'trip_rerouted_by_the_jvm', dotnet_type = "
                                  + (dotnetType == "null" ? "null" : "''") + " where version = 2";
            (await command.ExecuteNonQueryAsync(Token)).ShouldBe(1);
        }

        await using var query = store.QuerySession();

        var ex = await Should.ThrowAsync<UnknownEventTypeException>(
            () => query.Events.FetchStreamAsync(streamId, token: Token));
        ex.Message.ShouldContain("trip_rerouted_by_the_jvm");

        await Should.ThrowAsync<UnknownEventTypeException>(
            () => query.Events.QueryEventsAsync(x => x.StreamId == streamId, token: Token));
    }

    private static async Task<Guid> unknownEventIdAsync(DocumentStore store, long sequence)
    {
        await using var connection = await store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select id from fi_events where seq_id = {sequence}";
        return Guid.Parse((string)(await command.ExecuteScalarAsync(Token))!);
    }

    public record HarborTagId(Guid Value);
}

public static class BeforeTheMove
{
    public record VesselBerthed(string Vessel);
}

public static class AfterTheMove
{
    public record VesselBerthed(string Vessel);
}
