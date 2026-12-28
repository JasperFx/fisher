using JasperFx;
using JasperFx.Events;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Events;

/// <summary>
///     What a hydration failure carries, on each kind of read (fisher#811 item 4, the row reader on Weasel's
///     <c>EventRowReaderBase</c>).
/// </summary>
/// <remarks>
///     A body that will not parse is <see cref="EventDeserializationFailureException" /> carrying the row's stream and
///     tenant (marten#6003), so a single-stream projection can park the stream it belongs to and a person reading the
///     error knows which stream to look at. A stream read knows its stream without reading <c>stream_id</c> back off
///     each row, and must still name it on a failure; an across-streams read takes it from the row.
/// </remarks>
public class event_row_hydration
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DocumentStore StoreFor(TemporaryDatabase database, StreamIdentity identity)
        => DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.StreamIdentity = identity;
        });

    private static async Task CorruptBodyAsync(TemporaryDatabase database, long sequence)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "update fi_events set data = 'not json at all' where seq_id = @seq";
        command.Parameters.AddWithValue("@seq", sequence);
        (await command.ExecuteNonQueryAsync(Token)).ShouldBe(1);
    }

    [Fact]
    public async Task a_bad_body_in_a_stream_read_names_its_guid_stream_and_tenant()
    {
        using var database = TemporaryDatabase.Create("hydration-guid");
        await using var store = StoreFor(database, StreamIdentity.AsGuid);

        var streamId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(streamId, new KilnFired(900), new KilnFired(1100));
            await session.SaveChangesAsync(Token);
        }

        await CorruptBodyAsync(database, 2);

        await using var reader = store.LightweightSession();
        var ex = await Should.ThrowAsync<EventDeserializationFailureException>(
            () => reader.Events.FetchStreamAsync(streamId, token: Token));

        ex.Sequence.ShouldBe(2);
        ex.StreamId.ShouldBe(streamId);
        ex.StreamKey.ShouldBeNull();
        ex.TenantId.ShouldBe(StorageConstants.DefaultTenantId);
        ex.InnerException.ShouldBeOfType<System.Text.Json.JsonException>();
    }

    [Fact]
    public async Task a_bad_body_in_a_stream_read_names_its_string_stream()
    {
        using var database = TemporaryDatabase.Create("hydration-string");
        await using var store = StoreFor(database, StreamIdentity.AsString);

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream("kiln-7", new KilnFired(900));
            await session.SaveChangesAsync(Token);
        }

        await CorruptBodyAsync(database, 1);

        await using var reader = store.LightweightSession();
        var ex = await Should.ThrowAsync<EventDeserializationFailureException>(
            () => reader.Events.FetchStreamAsync("kiln-7", token: Token));

        ex.StreamKey.ShouldBe("kiln-7");
        ex.StreamId.ShouldBeNull();
    }

    [Fact]
    public async Task a_bad_body_in_an_across_streams_read_names_its_stream()
    {
        using var database = TemporaryDatabase.Create("hydration-raw");
        await using var store = StoreFor(database, StreamIdentity.AsGuid);

        var streamId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new KilnFired(100));
            session.Events.StartStream(streamId, new KilnFired(900));
            await session.SaveChangesAsync(Token);
        }

        await CorruptBodyAsync(database, 2);

        await using var reader = store.LightweightSession();
        var ex = await Should.ThrowAsync<EventDeserializationFailureException>(
            () => reader.Events.QueryEventsAsync(x => x.Sequence > 0, token: Token));

        ex.Sequence.ShouldBe(2);
        ex.StreamId.ShouldBe(streamId);
    }

    [Fact]
    public async Task a_stream_read_stamps_the_stream_and_the_metadata()
    {
        using var database = TemporaryDatabase.Create("hydration-stamp");
        await using var store = StoreFor(database, StreamIdentity.AsGuid);

        var streamId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(streamId, new KilnFired(900), new KilnFired(1100));
            await session.SaveChangesAsync(Token);
        }

        await using var reader = store.LightweightSession();
        var events = await reader.Events.FetchStreamAsync(streamId, token: Token);

        events.Select(x => x.Version).ShouldBe([1L, 2L]);
        events.ShouldAllBe(x => x.StreamId == streamId);
        events.ShouldAllBe(x => x.TenantId == StorageConstants.DefaultTenantId);
        events.ShouldAllBe(x => x.Id != Guid.Empty && x.Sequence > 0 && !x.IsArchived);
        events.Select(x => ((KilnFired)x.Data).Temperature).ShouldBe([900, 1100]);
    }
}
