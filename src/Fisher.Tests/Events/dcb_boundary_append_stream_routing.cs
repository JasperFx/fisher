using JasperFx;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events.Dcb;

/// <summary>
///     marten#6303, for Fisher's DCB page: which stream <c>IEventBoundary.AppendOne</c> writes to. With
///     <c>ForAggregate</c>, the first tag that names an aggregate is the stream; without it, each event starts a
///     stream of its own, and the tag reads work the same either way.
/// </summary>
public class dcb_boundary_append_stream_routing : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("dcb-boundary-routing");
    private DocumentStore? _store;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_store is not null) await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<DocumentStore> storeAsync(bool forAggregate)
    {
        _store = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.AddEventType<BookBorrowed>();

            if (forAggregate)
            {
                #region sample_dcb_for_aggregate
                // Boundary appends tagged with a member go to that member's stream
                opts.Events.RegisterTagType<LibraryMemberId>("member").ForAggregate<MemberLoanLimit>();
                #endregion
            }
            else
            {
                opts.Events.RegisterTagType<LibraryMemberId>("member");
            }

            opts.Events.RegisterTagType<LibraryBookId>("book");
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        return _store;
    }

    private static async Task borrowTwiceAsync(DocumentStore store, LibraryMemberId member)
    {
        for (var i = 0; i < 2; i++)
        {
            await using var session = store.LightweightSession();
            var boundary = await session.Events.FetchForWritingByTags<MemberLoanLimit>(
                new EventTagQuery().Or(member), Token);

            // Tagged with the member and the book by its [DcbTag] members
            boundary.AppendOne(new BookBorrowed(member, new LibraryBookId(Guid.NewGuid())));

            await session.SaveChangesAsync(Token);
        }
    }

    [Fact]
    public async Task with_for_aggregate_the_tag_value_is_the_stream()
    {
        var store = await storeAsync(forAggregate: true);
        var member = new LibraryMemberId(Guid.NewGuid());
        await borrowTwiceAsync(store, member);

        await using var query = store.QuerySession();
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or(member), Token);

        events.Count.ShouldBe(2);
        events.ShouldAllBe(x => x.StreamId == member.Value);

        var stream = await query.Events.FetchStreamStateAsync(member.Value, Token);
        stream.ShouldNotBeNull();
        stream.Version.ShouldBe(2);
    }

    [Fact]
    public async Task without_for_aggregate_each_event_gets_its_own_stream_and_tag_reads_still_work()
    {
        var store = await storeAsync(forAggregate: false);
        var member = new LibraryMemberId(Guid.NewGuid());
        await borrowTwiceAsync(store, member);

        await using var query = store.QuerySession();
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or(member), Token);

        events.Count.ShouldBe(2);
        events.Select(x => x.StreamId).Distinct().Count().ShouldBe(2);
        events.ShouldAllBe(x => x.StreamId != member.Value && x.Version == 1);

        // ForAggregate isn't needed to read or decide by tags
        var limit = await query.Events.AggregateByTagsAsync<MemberLoanLimit>(new EventTagQuery().Or(member), Token);
        limit.ShouldNotBeNull();
        limit.OnLoan.ShouldBe(2);
    }
}
