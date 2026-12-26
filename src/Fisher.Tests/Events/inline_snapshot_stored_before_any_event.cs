using JasperFx;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Events;

public record SeededSnapshotStarted(string Name);

public class SeededSnapshot
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; }

    public static SeededSnapshot Create(SeededSnapshotStarted started) => new() { Name = started.Name };
}

/// <summary>
///     marten#6454 parity: storing a document of an <c>Inline</c> snapshot type on an empty database, before any event
///     was appended through the store. Marten's insert for a snapshot type read <c>mt_streams</c> for the stream
///     version, and nothing had created the event tables yet, so the save failed with 42P01. Fisher's document write
///     does not reference the event tables.
/// </summary>
public class inline_snapshot_stored_before_any_event
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task a_snapshot_type_is_stored_and_loaded_on_an_empty_database()
    {
        using var database = TemporaryDatabase.Create("snapshot-before-events");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Snapshot<SeededSnapshot>(SnapshotLifecycle.Inline);
        });

        var id = Guid.NewGuid();

        await using (var session = store.LightweightSession())
        {
            (await session.LoadAsync<SeededSnapshot>(id, Token)).ShouldBeNull();
        }

        await using (var session = store.LightweightSession())
        {
            session.Store(new SeededSnapshot { Id = id, Name = "Seeded" });
            await session.SaveChangesAsync(Token);
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<SeededSnapshot>(id, Token)).ShouldNotBeNull().Name.ShouldBe("Seeded");
        }

        // And the event side still works on the same database afterwards
        var streamId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<SeededSnapshot>(streamId, new SeededSnapshotStarted("Started"));
            await session.SaveChangesAsync(Token);
        }

        await using var after = store.QuerySession();
        (await after.LoadAsync<SeededSnapshot>(streamId, Token)).ShouldNotBeNull().Name.ShouldBe("Started");
    }
}
