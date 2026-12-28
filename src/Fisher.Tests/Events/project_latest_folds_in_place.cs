using JasperFx;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Events;

/// <summary>
///     marten#6507: <c>ProjectLatest</c> folds the pending events onto the aggregate the session already holds, as
///     Marten does. The shared <c>FetchLatestCompliance</c> facts pin every lifecycle, shape and session kind; this is
///     the documentation sample for docs/events/projections/project-latest.md, run so it cannot drift.
/// </summary>
public class project_latest_folds_in_place
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(SnapshotLifecycle.Inline)]
    [InlineData(SnapshotLifecycle.Async)]
    public async Task the_write_handles_mutable_aggregate_shows_the_pending_event(SnapshotLifecycle lifecycle)
    {
        using var database = TemporaryDatabase.Create("project-latest-in-place");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Snapshot<PunchCard>(lifecycle);
        });

        var cardId = Guid.NewGuid();
        await using (var start = store.LightweightSession())
        {
            start.Events.StartStream<PunchCard>(cardId, new CardPunched());
            await start.SaveChangesAsync(Token);
        }

        await using var session = store.LightweightSession();

        #region sample_project_latest_folds_onto_the_write_handle
        var stream = await session.Events.FetchForWriting<PunchCard>(cardId, Token);
        var punchesBefore = stream.Aggregate!.Punches;

        stream.AppendOne(new CardPunched());

        // Folds the pending event onto stream.Aggregate rather than reading the card again
        var card = await session.Events.ProjectLatest<PunchCard>(cardId, Token);

        // PunchCard is mutable (void Apply), so the write handle's aggregate now shows the pending event too.
        // Read anything you need from before the append first, as punchesBefore does.
        card!.Punches.ShouldBe(punchesBefore + 1);
        stream.Aggregate.Punches.ShouldBe(punchesBefore + 1);

        await session.SaveChangesAsync(Token);
        #endregion

        // Applied once: the session let go of the instance it folded onto, so the commit and later reads start from
        // what is stored
        await using var reader = store.LightweightSession();
        (await reader.Events.FetchLatest<PunchCard>(cardId, Token))!.Punches.ShouldBe(2);
        (await reader.Events.AggregateStreamAsync<PunchCard>(cardId, token: Token))!.Punches.ShouldBe(2);
    }
}

public record CardPunched;

public class PunchCard
{
    public Guid Id { get; set; }
    public int Punches { get; set; }

    public void Apply(CardPunched _) => Punches++;
}
