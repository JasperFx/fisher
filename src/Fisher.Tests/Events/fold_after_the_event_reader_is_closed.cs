using Fisher.Linq;
using Fisher.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Events;

public record ReaderFoldCounted;

public class ReaderFoldReference
{
    public Guid Id { get; set; }
}

public class ReaderFoldTally
{
    public Guid Id { get; set; }
    public int Counted { get; set; }
    public int References { get; set; }
}

/// <summary>A fold that reads through the session it is given, as a projection that looks up reference data does.</summary>
public class ReaderFoldTallyProjection : SingleStreamProjection<ReaderFoldTally, Guid>
{
    public override async ValueTask<ReaderFoldTally?> EvolveAsync(ReaderFoldTally? snapshot, Guid id,
        IQuerySession session, IEvent e, CancellationToken cancellation)
    {
        snapshot ??= new ReaderFoldTally { Id = id };
        snapshot.Counted++;
        snapshot.References = await session.Query<ReaderFoldReference>().CountAsync(cancellation);
        return snapshot;
    }
}

/// <summary>
///     marten#6422 parity: Marten folded a fetched stream while the reader that read its events was still open on the
///     session's connection, so a fold that queries the session needed a second pooled connection, or, inside the
///     exclusive fetch's transaction, failed because the session's only connection was busy. Pinned for every fetch, a
///     Live aggregate and an Async one with no snapshot yet (which folds through the same path), the exclusive fetch
///     included, where Fisher holds <c>BEGIN IMMEDIATE</c> on the session's one connection.
/// </summary>
public class fold_after_the_event_reader_is_closed
{
    [Theory]
    [InlineData("Live", "FetchForWriting")]
    [InlineData("Live", "FetchForWritingWithExpectedVersion")]
    [InlineData("Live", "FetchForExclusiveWriting")]
    [InlineData("Live", "FetchLatest")]
    [InlineData("Live", "AggregateStream")]
    [InlineData("Async", "FetchForWriting")]
    [InlineData("Async", "FetchForWritingWithExpectedVersion")]
    [InlineData("Async", "FetchForExclusiveWriting")]
    [InlineData("Async", "FetchLatest")]
    public async Task a_fold_that_queries_the_session_completes(string lifecycle, string fetch)
    {
        var ct = TestContext.Current.CancellationToken;

        using var database = TemporaryDatabase.Create("fold-after-reader");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Add(new ReaderFoldTallyProjection(), Enum.Parse<ProjectionLifecycle>(lifecycle));
            options.Schema.For<ReaderFoldReference>();
        });

        var streamId = Guid.NewGuid();
        await using (var setup = store.LightweightSession())
        {
            setup.Store(new ReaderFoldReference { Id = Guid.NewGuid() });
            setup.Store(new ReaderFoldReference { Id = Guid.NewGuid() });
            setup.Events.StartStream<ReaderFoldTally>(streamId, new ReaderFoldCounted(), new ReaderFoldCounted(),
                new ReaderFoldCounted());
            await setup.SaveChangesAsync(ct);
        }

        await using var session = store.LightweightSession();

        var tally = fetch switch
        {
            "FetchForWriting" => (await session.Events.FetchForWriting<ReaderFoldTally>(streamId, ct)).Aggregate,
            "FetchForWritingWithExpectedVersion" =>
                (await session.Events.FetchForWriting<ReaderFoldTally>(streamId, 3, ct)).Aggregate,
            "FetchForExclusiveWriting" =>
                (await session.Events.FetchForExclusiveWriting<ReaderFoldTally>(streamId, ct)).Aggregate,
            "FetchLatest" => await session.Events.FetchLatest<ReaderFoldTally>(streamId, ct),
            "AggregateStream" => await session.Events.AggregateStreamAsync<ReaderFoldTally>(streamId, token: ct),
            _ => throw new ArgumentOutOfRangeException(nameof(fetch))
        };

        tally.ShouldNotBeNull();
        tally.Counted.ShouldBe(3);
        tally.References.ShouldBe(2);
    }
}
