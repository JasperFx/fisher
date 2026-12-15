using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Events;

public record BatchShelfTag(Guid Value);

public record BookShelved(string Title);

[BoundaryAggregate]
public class ShelfInventory
{
    public List<string> Titles { get; } = [];

    public void Apply(BookShelved e) => Titles.Add(e.Title);
}

public class BatchNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>
///     fisher#768, from marten#6315 / polecat#1227: read-only <c>QueryByTags</c> and <c>AggregateByTags</c> in the
///     batch API, so a read-only DCB load (Wolverine's <c>[ReadDcbModel]</c>) can batch with other reads.
/// </summary>
public class dcb_tag_queries_in_a_batch : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("dcb-batch-reads");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.TenancyStyle = TenancyStyle.Conjoined;
            options.Events.AddEventType<BookShelved>();
            options.Events.RegisterTagType<BatchShelfTag>("batch_shelf");
            options.Schema.For<BatchNote>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<Guid> ShelveAsync(BatchShelfTag shelf, string title, string tenantId = StorageConstants.DefaultTenantId)
    {
        var streamId = Guid.NewGuid();

        await using var session = _store.LightweightSession(tenantId);
        var @event = session.Events.BuildEvent(new BookShelved(title));
        @event.WithTag(shelf);
        session.Events.StartStream(streamId, @event);
        await session.SaveChangesAsync(Token);

        return streamId;
    }

    [Fact]
    public async Task query_and_aggregate_by_tags_in_a_query_session_batch()
    {
        var shelf = new BatchShelfTag(Guid.NewGuid());
        var first = await ShelveAsync(shelf, "Dune");
        var second = await ShelveAsync(shelf, "Emma");
        await ShelveAsync(new BatchShelfTag(Guid.NewGuid()), "Elsewhere");

        var note = new BatchNote { Id = Guid.NewGuid(), Text = "shelf audit" };
        await using (var writer = _store.LightweightSession())
        {
            writer.Store(note);
            await writer.SaveChangesAsync(Token);
        }

        await using var session = _store.QuerySession();
        var query = new EventTagQuery().Or<BatchShelfTag>(shelf);

        var batch = session.CreateBatchQuery();
        var loaded = batch.Load<BatchNote>(note.Id);
        var events = batch.Events.QueryByTags(query);
        var inventory = batch.Events.AggregateByTags<ShelfInventory>(query);
        var missing = batch.Events.AggregateByTags<ShelfInventory>(
            new EventTagQuery().Or<BatchShelfTag>(new BatchShelfTag(Guid.NewGuid())));

        await batch.Execute(Token);

        (await loaded)!.Text.ShouldBe("shelf audit");

        var read = await events;
        read.Select(x => ((BookShelved)x.Data).Title).ShouldBe(["Dune", "Emma"]);

        // The read a batch shares with the session: the same events, stream identity included.
        read.Select(x => x.StreamId).ShouldBe([first, second]);
        read.Select(x => x.Sequence)
            .ShouldBe((await session.Events.QueryByTagsAsync(query, Token)).Select(x => x.Sequence));

        (await inventory)!.Titles.ShouldBe(["Dune", "Emma"]);
        (await missing).ShouldBeNull();
    }

    [Fact]
    public async Task the_batched_query_forwards_to_its_events()
    {
        var shelf = new BatchShelfTag(Guid.NewGuid());
        await ShelveAsync(shelf, "Ulysses");

        await using var session = _store.QuerySession();
        var query = new EventTagQuery().Or<BatchShelfTag>(shelf);

        var batch = session.CreateBatchQuery();
        var events = batch.QueryByTags(query);
        var inventory = batch.AggregateByTags<ShelfInventory>(query);

        await batch.Execute(Token);

        (await events).ShouldHaveSingleItem();
        (await inventory)!.Titles.ShouldBe(["Ulysses"]);
    }

    [Fact]
    public async Task archived_events_are_left_out()
    {
        var shelf = new BatchShelfTag(Guid.NewGuid());
        var archived = await ShelveAsync(shelf, "Retired");
        await ShelveAsync(shelf, "Live");

        await using (var archiver = _store.LightweightSession())
        {
            archiver.Events.ArchiveStream(archived);
            await archiver.SaveChangesAsync(Token);
        }

        await using var session = _store.QuerySession();
        var batch = session.CreateBatchQuery();
        var events = batch.Events.QueryByTags(new EventTagQuery().Or<BatchShelfTag>(shelf));
        await batch.Execute(Token);

        (await events).Select(x => ((BookShelved)x.Data).Title).ShouldBe(["Live"]);
    }

    [Fact]
    public async Task a_conjoined_tenant_reads_only_its_own_events()
    {
        var shelf = new BatchShelfTag(Guid.NewGuid());
        await ShelveAsync(shelf, "Acme's", "acme");
        await ShelveAsync(shelf, "Globex's", "globex");

        await using var session = _store.QuerySession("acme");
        var batch = session.CreateBatchQuery();
        var inventory = batch.Events.AggregateByTags<ShelfInventory>(new EventTagQuery().Or<BatchShelfTag>(shelf));
        await batch.Execute(Token);

        (await inventory)!.Titles.ShouldBe(["Acme's"]);
    }

    /// <summary>
    ///     The difference from <c>FetchForWritingByTags</c>: a concurrent append matching the query does not fail the
    ///     session's save, because nothing was captured to check.
    /// </summary>
    [Fact]
    public async Task no_boundary_is_added_to_the_save()
    {
        var shelf = new BatchShelfTag(Guid.NewGuid());
        await ShelveAsync(shelf, "Before");
        var query = new EventTagQuery().Or<BatchShelfTag>(shelf);

        await using var session = _store.LightweightSession();
        var batch = session.CreateBatchQuery();
        var inventory = batch.Events.AggregateByTags<ShelfInventory>(query);
        await batch.Execute(Token);
        (await inventory)!.Titles.ShouldBe(["Before"]);

        await ShelveAsync(shelf, "Concurrent");

        var @event = session.Events.BuildEvent(new BookShelved("Mine"));
        @event.WithTag(shelf);
        session.Events.StartStream(Guid.NewGuid(), @event);

        await session.SaveChangesAsync(Token);

        // Control: the writing form over the same query does fail the save.
        await using var writer = _store.LightweightSession();
        var writing = writer.CreateBatchQuery();
        var boundary = writing.FetchForWritingByTags<ShelfInventory>(query);
        await writing.Execute(Token);
        var guarded = writer.Events.BuildEvent(new BookShelved("Guarded"));
        guarded.WithTag(shelf);
        (await boundary).AppendOne(guarded);

        await ShelveAsync(shelf, "Racing");

        await Should.ThrowAsync<DcbConcurrencyException>(() => writer.SaveChangesAsync(Token));
    }

    [Fact]
    public async Task an_empty_query_is_refused_when_it_is_declared()
    {
        await using var session = _store.QuerySession();
        var batch = session.CreateBatchQuery();

        Should.Throw<ArgumentException>(() => batch.Events.QueryByTags(new EventTagQuery()));
        Should.Throw<ArgumentException>(() => batch.Events.AggregateByTags<ShelfInventory>(new EventTagQuery()));
    }
}
