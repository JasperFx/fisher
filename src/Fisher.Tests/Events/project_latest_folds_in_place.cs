using Fisher.Internal;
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

    /// <summary>
    ///     marten#6513: <c>ProjectLatest</c> lets go of the tracked Inline document in the identity map only, as Marten's
    ///     <c>storage.Eject</c> does, so a <c>Store()</c> of it still pending in the session stays queued. The inline
    ///     write at the commit lands after it, so the database holds the committed snapshot with the event folded once
    ///     (the shared <c>a_pending_store_of_the_inline_document_does_not_survive_project_latest_and_the_commit</c>
    ///     fact pins that outcome).
    /// </summary>
    [Theory]
    [InlineData(DocumentTracking.IdentityOnly)]
    [InlineData(DocumentTracking.DirtyTracking)]
    public async Task a_pending_store_of_the_tracked_inline_document_stays_queued(DocumentTracking tracking)
    {
        using var database = TemporaryDatabase.Create("project-latest-keeps-store");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Snapshot<PunchCard>(SnapshotLifecycle.Inline);
        });

        var cardId = Guid.NewGuid();
        await using (var start = store.LightweightSession())
        {
            start.Events.StartStream<PunchCard>(cardId, new CardPunched());
            await start.SaveChangesAsync(Token);
        }

        await using var session = tracking == DocumentTracking.DirtyTracking
            ? store.DirtyTrackedSession()
            : store.IdentitySession();

        var card = (await session.LoadAsync<PunchCard>(cardId, Token)).ShouldNotBeNull();
        card.Punches = 10;
        session.Store(card);

        session.Events.Append(cardId, new CardPunched());

        // Folds onto the tracked instance, counting from the hand-set 10
        (await session.Events.ProjectLatest<PunchCard>(cardId, Token))!.Punches.ShouldBe(11);

        // The Store() is still queued, as it is in Marten
        ((FisherSession)session).PendingOperations
            .OfType<Weasel.Storage.IDocumentStorageOperation>()
            .ShouldContain(x => ReferenceEquals(x.Document, card));

        await session.SaveChangesAsync(Token);

        // ...but the inline write lands after it, so the Store()'s change is not committed
        await using var reader = store.LightweightSession();
        (await reader.LoadAsync<PunchCard>(cardId, Token))!.Punches.ShouldBe(2);
    }
}

public record CardPunched;

public class PunchCard
{
    public Guid Id { get; set; }
    public int Punches { get; set; }

    public void Apply(CardPunched _) => Punches++;
}
