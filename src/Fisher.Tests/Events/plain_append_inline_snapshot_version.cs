using Fisher.Linq;
using JasperFx;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Events;

public record SnapshotVersionStarted;

public record SnapshotVersionMoved;

public class SnapshotVersionThing
{
    public Guid Id { get; set; }
    public int Moves { get; set; }
    public int Version { get; set; }

    public static SnapshotVersionThing Create(SnapshotVersionStarted _) => new();

    public void Apply(SnapshotVersionMoved _) => Moves++;
}

/// <summary>
///     marten#6452 parity: a plain <c>Events.Append(id, ...)</c>, with no <c>StartStream</c> and no fetch for writing,
///     left Marten's <c>Inline</c> snapshot's version at 0 in the stored JSON while the version column held the stream
///     version, so a LINQ filter on the member or the raw JSON saw 0. Fisher's append planner knows the version before
///     the inline projection runs, and the JSON carries it, on a new stream and on an existing one.
/// </summary>
public class plain_append_inline_snapshot_version : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("plain-append-snapshot-version");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Snapshot<SnapshotVersionThing>(SnapshotLifecycle.Inline);
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task the_stored_json_carries_the_stream_version_after_a_plain_append()
    {
        var id = Guid.NewGuid();

        // A new stream, through a plain Append rather than StartStream
        await using (var session = _store.LightweightSession())
        {
            session.Events.Append(id, new SnapshotVersionStarted(), new SnapshotVersionMoved());
            await session.SaveChangesAsync(Token);
        }

        (await versionInTheJsonAsync(id)).ShouldBe(2);

        // An existing stream
        await using (var session = _store.LightweightSession())
        {
            session.Events.Append(id, new SnapshotVersionMoved());
            await session.SaveChangesAsync(Token);
        }

        (await versionInTheJsonAsync(id)).ShouldBe(3);

        await using var query = _store.QuerySession();
        (await query.Query<SnapshotVersionThing>().Where(x => x.Id == id && x.Version == 3).CountAsync(Token))
            .ShouldBe(1);
        (await query.Query<SnapshotVersionThing>().Where(x => x.Id == id).Select(x => x.Version).SingleAsync(Token))
            .ShouldBe(3);
        (await query.LoadAsync<SnapshotVersionThing>(id, Token)).ShouldNotBeNull().Version.ShouldBe(3);
    }

    /// <summary>The version member read straight out of the stored JSON, as another reader of the table would.</summary>
    private async Task<long> versionInTheJsonAsync(Guid id)
    {
        var table = _store.Options.Schema.MappingFor(typeof(SnapshotVersionThing)).TableName.Name;

        await using var connection = await _store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select coalesce(json_extract(data, '$.Version'), json_extract(data, '$.version')) from {table} where id = @id";
        command.Parameters.AddWithValue("@id", id.ToString());
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }
}
