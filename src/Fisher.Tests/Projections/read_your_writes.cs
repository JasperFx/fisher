using Fisher.Tests.Events;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Projections;

/// <summary>
///     marten#6004: read-your-writes. <c>session.LastAppendedPosition</c> says where a commit's events are, and
///     <c>store.WaitForProjectionsAsync</c> waits for the named projections to process that position, and nothing
///     past it, by polling <c>fi_event_progression</c>.
/// </summary>
public class read_your_writes : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("read-your-writes");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = buildStore();
        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private DocumentStore buildStore()
        => DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Snapshot<QuestParty>(SnapshotLifecycle.Async);
        });

    private async Task<EventStorePosition> appendAsync(int count)
    {
        await using var session = _store.LightweightSession();
        for (var i = 0; i < count; i++)
        {
            session.Events.StartStream(Guid.NewGuid(), new QuestStarted($"quest-{i}"));
        }

        await session.SaveChangesAsync(Token);

        return session.LastAppendedPosition.ShouldNotBeNull();
    }

    private async Task<long> highestSequenceAsync()
    {
        await using var connection = await _store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "select max(seq_id) from fi_events";
        return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
    }

    private async Task writeProgressAsync(long sequence)
    {
        await using var connection = await _store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "insert into fi_event_progression (name, last_seq_id) values (@name, @seq) " +
            "on conflict (name) do update set last_seq_id = excluded.last_seq_id";
        command.Parameters.AddWithValue("@name", shard);
        command.Parameters.AddWithValue("@seq", sequence);
        await command.ExecuteNonQueryAsync(Token);
    }

    private string shard => _store.Options.Projections.AllShards().Single().Name.Identity;

    [Fact]
    public async Task reached_once_the_projection_passes_the_position_seen_from_another_store()
    {
        var position = await appendAsync(3);

        using var daemon = await _store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        // A second store over the same file runs no daemon
        await using var other = buildStore();
        var result = await other.WaitForProjectionsAsync(position, [typeof(QuestParty)], TimeSpan.FromSeconds(30), Token);

        await daemon.StopAllAsync();

        result.Reached.ShouldBeTrue(result.ToString());
    }

}
