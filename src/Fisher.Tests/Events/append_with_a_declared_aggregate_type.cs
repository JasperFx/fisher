using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Events;

/// <summary>
///     A plain <c>Append</c> whose <see cref="StreamAction.AggregateType" /> is set starts a missing stream and
///     records that type on the stream row, the same row a <c>StartStream&lt;T&gt;</c> writes (fisher#774).
/// </summary>
/// <remarks>
///     <para>
///         This is the shape of Wolverine's store-agnostic <c>Storage.AppendEvents&lt;T&gt;(id, events)</c>: it
///         calls <c>Append</c> and sets <c>AggregateType = typeof(T)</c> on the action it gets back, and it
///         promises to start the stream when it does not exist yet. Marten refused that shape under
///         <c>UseMandatoryStreamTypeDeclaration</c> (marten#6325).
///     </para>
///     <para>
///         Fisher has no mandatory stream type declaration: <c>StartStreamCore</c> accepts a null aggregate
///         type and <c>Append</c> starts any missing stream. So there is no guard to relax here, and these
///         facts pin the parity instead, across every setting that changes how a stream row is written:
///         Guid and string stream identity, single and conjoined tenancy, and an inline snapshot of the
///         declared type. Fisher has only the Quick append mode, so there is no Rich variant to cover.
///     </para>
/// </remarks>
public class append_with_a_declared_aggregate_type
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Tenant = "north";

    private static async Task<(TemporaryDatabase database, DocumentStore store)> StoreFor(string name,
        StreamIdentity identity, TenancyStyle tenancy, Action<StoreOptions>? configure = null)
    {
        var database = TemporaryDatabase.Create(name);

        var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.StreamIdentity = identity;
            options.Events.TenancyStyle = tenancy;
            configure?.Invoke(options);
        });

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        return (database, store);
    }

    private static async Task DisposeAsync(TemporaryDatabase database, DocumentStore store)
    {
        await store.DisposeAsync();
        database.Dispose();
    }

    private static IDocumentSession SessionFor(DocumentStore store, TenancyStyle tenancy)
        => tenancy == TenancyStyle.Conjoined ? store.LightweightSession(Tenant) : store.LightweightSession();

    // ---- Guid identity ----

    [Theory]
    [InlineData(TenancyStyle.Single)]
    [InlineData(TenancyStyle.Conjoined)]
    public async Task an_append_with_an_aggregate_type_starts_a_missing_guid_stream_with_that_type(
        TenancyStyle tenancy)
    {
        var (database, store) = await StoreFor($"append-declared-guid-{tenancy}", StreamIdentity.AsGuid, tenancy);

        try
        {
            var id = Guid.NewGuid();

            await using (var session = SessionFor(store, tenancy))
            {
                var action = session.Events.Append(id, new QuestStarted("Find the ring"), new MemberJoined("Frodo"));
                action.AggregateType = typeof(QuestParty);

                await session.SaveChangesAsync(Token);
            }

            await using var query = SessionFor(store, tenancy);

            var state = (await query.Events.FetchStreamStateAsync(id, Token)).ShouldNotBeNull();
            state.Version.ShouldBe(2);
            state.AggregateType.ShouldBe(typeof(QuestParty));

            var party = (await query.Events.AggregateStreamAsync<QuestParty>(id, token: Token)).ShouldNotBeNull();
            party.Name.ShouldBe("Find the ring");
            party.Members.ShouldBe(["Frodo"]);
        }
        finally
        {
            await DisposeAsync(database, store);
        }
    }

    [Theory]
    [InlineData(TenancyStyle.Single)]
    [InlineData(TenancyStyle.Conjoined)]
    public async Task a_second_append_with_an_aggregate_type_appends_to_the_stream_the_first_started(
        TenancyStyle tenancy)
    {
        var (database, store) = await StoreFor($"append-declared-guid-twice-{tenancy}", StreamIdentity.AsGuid,
            tenancy);

        try
        {
            var id = Guid.NewGuid();

            await using (var session = SessionFor(store, tenancy))
            {
                session.Events.Append(id, new QuestStarted("Find the ring")).AggregateType = typeof(QuestParty);
                await session.SaveChangesAsync(Token);
            }

            await using (var session = SessionFor(store, tenancy))
            {
                session.Events.Append(id, new MemberJoined("Sam")).AggregateType = typeof(QuestParty);
                await session.SaveChangesAsync(Token);
            }

            await using var query = SessionFor(store, tenancy);

            var state = (await query.Events.FetchStreamStateAsync(id, Token)).ShouldNotBeNull();
            state.Version.ShouldBe(2);
            state.AggregateType.ShouldBe(typeof(QuestParty));

            (await query.Events.AggregateStreamAsync<QuestParty>(id, token: Token)).ShouldNotBeNull()
                .Members.ShouldBe(["Sam"]);
        }
        finally
        {
            await DisposeAsync(database, store);
        }
    }

    [Fact]
    public async Task an_append_with_an_aggregate_type_feeds_an_inline_snapshot_of_that_type()
    {
        var (database, store) = await StoreFor("append-declared-guid-inline", StreamIdentity.AsGuid,
            TenancyStyle.Single, options => options.Projections.Snapshot<QuestParty>(SnapshotLifecycle.Inline));

        try
        {
            var id = Guid.NewGuid();

            await using (var session = store.LightweightSession())
            {
                session.Events.Append(id, new QuestStarted("Find the ring"), new MonsterSlain("Troll"))
                    .AggregateType = typeof(QuestParty);
                await session.SaveChangesAsync(Token);
            }

            await using var query = store.LightweightSession();

            (await query.Events.FetchStreamStateAsync(id, Token)).ShouldNotBeNull()
                .AggregateType.ShouldBe(typeof(QuestParty));

            // Members is a get-only list, which the stored JSON does not refill, so the snapshot is read
            // through members that round-trip.
            var party = (await query.LoadAsync<QuestParty>(id, Token)).ShouldNotBeNull();
            party.Name.ShouldBe("Find the ring");
            party.MonstersSlain.ShouldBe(1);
        }
        finally
        {
            await DisposeAsync(database, store);
        }
    }

    // ---- string identity ----

    [Theory]
    [InlineData(TenancyStyle.Single)]
    [InlineData(TenancyStyle.Conjoined)]
    public async Task an_append_with_an_aggregate_type_starts_a_missing_string_stream_with_that_type(
        TenancyStyle tenancy)
    {
        var (database, store) = await StoreFor($"append-declared-string-{tenancy}", StreamIdentity.AsString,
            tenancy);

        try
        {
            var key = $"quest/{Guid.NewGuid():N}";

            await using (var session = SessionFor(store, tenancy))
            {
                var action = session.Events.Append(key, new QuestStarted("Find the ring"), new MemberJoined("Merry"));
                action.AggregateType = typeof(KeyedQuestParty);

                await session.SaveChangesAsync(Token);
            }

            await using var query = SessionFor(store, tenancy);

            var state = (await query.Events.FetchStreamStateAsync(key, Token)).ShouldNotBeNull();
            state.Version.ShouldBe(2);
            state.AggregateType.ShouldBe(typeof(KeyedQuestParty));

            var party = (await query.Events.AggregateStreamAsync<KeyedQuestParty>(key, token: Token))
                .ShouldNotBeNull();
            party.Name.ShouldBe("Find the ring");
            party.Members.ShouldBe(["Merry"]);
        }
        finally
        {
            await DisposeAsync(database, store);
        }
    }

    [Fact]
    public async Task an_append_with_an_aggregate_type_feeds_an_inline_snapshot_of_a_string_keyed_type()
    {
        var (database, store) = await StoreFor("append-declared-string-inline", StreamIdentity.AsString,
            TenancyStyle.Single,
            options => options.Projections.Snapshot<KeyedQuestParty>(SnapshotLifecycle.Inline));

        try
        {
            var key = $"quest/{Guid.NewGuid():N}";

            await using (var session = store.LightweightSession())
            {
                session.Events.Append(key, new QuestStarted("Find the ring"), new MemberJoined("Merry"))
                    .AggregateType = typeof(KeyedQuestParty);
                await session.SaveChangesAsync(Token);
            }

            await using var query = store.LightweightSession();

            (await query.Events.FetchStreamStateAsync(key, Token)).ShouldNotBeNull()
                .AggregateType.ShouldBe(typeof(KeyedQuestParty));

            (await query.LoadAsync<KeyedQuestParty>(key, Token)).ShouldNotBeNull().Name.ShouldBe("Find the ring");
        }
        finally
        {
            await DisposeAsync(database, store);
        }
    }

    // ---- no declaration at all ----

    /// <remarks>
    ///     Fisher never requires a stream type, so an undeclared Append still starts the stream, with no
    ///     type on its row. Pinned so that a future mandatory-declaration option is a deliberate change.
    /// </remarks>
    [Theory]
    [InlineData(StreamIdentity.AsGuid)]
    [InlineData(StreamIdentity.AsString)]
    public async Task an_append_without_an_aggregate_type_still_starts_a_missing_stream_with_no_type(
        StreamIdentity identity)
    {
        var (database, store) = await StoreFor($"append-undeclared-{identity}", identity, TenancyStyle.Single);

        try
        {
            var id = Guid.NewGuid();
            var key = $"quest/{id:N}";

            await using (var session = store.LightweightSession())
            {
                if (identity == StreamIdentity.AsGuid)
                {
                    session.Events.Append(id, new QuestStarted("Find the ring"));
                }
                else
                {
                    session.Events.Append(key, new QuestStarted("Find the ring"));
                }

                await session.SaveChangesAsync(Token);
            }

            await using var query = store.LightweightSession();

            var state = identity == StreamIdentity.AsGuid
                ? await query.Events.FetchStreamStateAsync(id, Token)
                : await query.Events.FetchStreamStateAsync(key, Token);

            state.ShouldNotBeNull().Version.ShouldBe(1);
            state.AggregateType.ShouldBeNull();
        }
        finally
        {
            await DisposeAsync(database, store);
        }
    }
}
