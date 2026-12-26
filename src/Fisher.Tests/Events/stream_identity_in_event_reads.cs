using JasperFx;
using JasperFx.Events;

namespace Fisher.Tests.Events;

/// <summary>
///     Marten parity pins for marten#6461 and marten#6462 (JasperFx/marten#6463): the event reads choose the stream
///     filter by the store's stream identity, never by the shape of the text, and refuse the other identity's overload.
/// </summary>
/// <remarks>
///     <para>
///         marten#6461: Marten's <c>QueryEventsAsync</c> parsed <c>EventQuery.StreamId</c> as a Guid whenever it
///         could, so on a string store a stream keyed by a Guid's text was filtered on a member no event has and the
///         page came back empty. Fisher's filter asks the store's identity first, so a Guid-shaped key is still a key.
///     </para>
///     <para>
///         marten#6462: Marten's <c>FetchStreamStateAsync</c> had no identity guard, so the wrong overload answered null
///         (or an Npgsql error). Fisher asserts the identity on both overloads, and the batched read goes through them.
///     </para>
/// </remarks>
public class stream_identity_in_event_reads
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DocumentStore StoreFor(TemporaryDatabase database, StreamIdentity identity)
        => DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.StreamIdentity = identity;
        });

    [Fact]
    public async Task a_string_stream_keyed_by_a_guids_text_is_found_by_event_query()
    {
        using var database = TemporaryDatabase.Create("identity_event_query_string");
        await using var store = StoreFor(database, StreamIdentity.AsString);

        var guidText = Guid.NewGuid().ToString();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Quest>("party-1", new QuestStarted("one"), new MemberJoined("Sam"));
            session.Events.StartStream<Quest>(guidText, new QuestStarted("two"), new MemberJoined("Pip"),
                new MonsterSlain("Troll"));
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.LightweightSession();

        var plain = await query.Events.QueryEventsAsync(new EventQuery { StreamId = "party-1" }, Token);
        plain.TotalCount.ShouldBe(2);

        var byGuidText = await query.Events.QueryEventsAsync(new EventQuery { StreamId = guidText }, Token);
        byGuidText.TotalCount.ShouldBe(3);
        byGuidText.Events.ShouldAllBe(x => x.StreamKey == guidText);
    }

    [Fact]
    public async Task a_guid_store_matches_nothing_for_text_that_is_not_a_guid()
    {
        using var database = TemporaryDatabase.Create("identity_event_query_guid");
        await using var store = StoreFor(database, StreamIdentity.AsGuid);

        var id = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Quest>(id, new QuestStarted("one"));
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.LightweightSession();

        (await query.Events.QueryEventsAsync(new EventQuery { StreamId = "not-a-guid" }, Token)).TotalCount.ShouldBe(0);

        // Either casing of the stream's own id finds it
        (await query.Events.QueryEventsAsync(new EventQuery { StreamId = id.ToString().ToUpperInvariant() }, Token))
            .TotalCount.ShouldBe(1);
    }

    [Fact]
    public async Task fetch_stream_state_refuses_a_string_key_on_a_guid_store()
    {
        using var database = TemporaryDatabase.Create("identity_state_guid");
        await using var store = StoreFor(database, StreamIdentity.AsGuid);

        var id = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Quest>(id, new QuestStarted("one"));
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.LightweightSession();

        // The text of a stored stream's id is still the wrong overload, not a null
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => query.Events.FetchStreamStateAsync(id.ToString(), Token));
        ex.Message.ShouldContain("StreamIdentity.AsGuid");

        var batch = query.CreateBatchQuery();
        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            var state = batch.Events.FetchStreamState("some-key");
            await batch.Execute(Token);
            await state;
        });

        (await query.Events.FetchStreamStateAsync(id, Token)).ShouldNotBeNull().Version.ShouldBe(1);
    }

    [Fact]
    public async Task fetch_stream_state_refuses_a_guid_on_a_string_store()
    {
        using var database = TemporaryDatabase.Create("identity_state_string");
        await using var store = StoreFor(database, StreamIdentity.AsString);

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Quest>("party-1", new QuestStarted("one"));
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.LightweightSession();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => query.Events.FetchStreamStateAsync(Guid.NewGuid(), Token));
        ex.Message.ShouldContain("StreamIdentity.AsString");

        var batch = query.CreateBatchQuery();
        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            var state = batch.Events.FetchStreamState(Guid.NewGuid());
            await batch.Execute(Token);
            await state;
        });

        (await query.Events.FetchStreamStateAsync("party-1", Token)).ShouldNotBeNull().Version.ShouldBe(1);
    }
}
