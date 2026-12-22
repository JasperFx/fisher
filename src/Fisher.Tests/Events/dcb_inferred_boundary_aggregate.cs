using Fisher.Storage;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events;

public record TheaterSeatHolderId(Guid Value);

public record TheaterSeatReserved(string Section);

public record TheaterSeatReleased(string Section);

#region sample_dcb_inferred_boundary_aggregate
// A boundary aggregate with no [BoundaryAggregate] marker and no identity. The
// FetchForWritingByTags<TheaterSeatCount>() and AggregateByTagsAsync<TheaterSeatCount>() calls
// below, in this same assembly, are what make the source generator treat it as one.
public partial class TheaterSeatCount
{
    public int Reserved { get; set; }

    public void Apply(TheaterSeatReserved _) => Reserved++;

    public void Apply(TheaterSeatReleased _) => Reserved--;
}
#endregion

/// <summary>
///     fisher#788 (port of marten#6362 / polecat#1248): an identity-less aggregate the source generator inferred as a
///     boundary aggregate from its use, with no <see cref="BoundaryAggregateAttribute" />, is fetched like a marked
///     one. Before, Fisher read the attribute alone, so the inferred type was resolved as an ordinary aggregate that
///     needs an <c>Id</c>. Wolverine's <c>[DcbModel]</c> over Fisher (wolverine#6748) depends on this.
/// </summary>
public class dcb_inferred_boundary_aggregate : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("dcb-inferred-boundary");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.AddEventType<TheaterSeatReserved>();
            options.Events.AddEventType<TheaterSeatReleased>();
            options.Events.RegisterTagType<TheaterSeatHolderId>("theater_seat_holder");
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public void the_inferred_aggregate_is_a_boundary_aggregate()
    {
        typeof(TheaterSeatCount).IsDefined(typeof(BoundaryAggregateAttribute), false).ShouldBeFalse();
        BoundaryAggregates.IsBoundaryAggregate(typeof(TheaterSeatCount)).ShouldBeTrue();
    }

    [Fact]
    public void its_identity_resolves_to_the_string_the_generator_keyed_it_on()
        => AggregateIdentity.ResolveIdType(typeof(TheaterSeatCount), StreamIdentity.AsGuid).ShouldBe(typeof(string));

    [Fact]
    public async Task fetch_for_writing_and_aggregate_by_tags_with_an_inferred_boundary_aggregate()
    {
        var holder = new TheaterSeatHolderId(Guid.NewGuid());

        await using (var session = _store.LightweightSession())
        {
            var reserved = session.Events.BuildEvent(new TheaterSeatReserved("A"));
            reserved.WithTag(holder);
            session.Events.Append(Guid.NewGuid(), reserved);
            await session.SaveChangesAsync(Token);
        }

        var query = new EventTagQuery().Or<TheaterSeatHolderId>(holder);

        await using (var session = _store.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<TheaterSeatCount>(query, Token);
            boundary.Aggregate.ShouldNotBeNull().Reserved.ShouldBe(1);

            var another = session.Events.BuildEvent(new TheaterSeatReserved("B"));
            another.WithTag(holder);
            boundary.AppendOne(another);
            await session.SaveChangesAsync(Token);
        }

        await using var querySession = _store.QuerySession();
        var after = await querySession.Events.AggregateByTagsAsync<TheaterSeatCount>(query, Token);
        after.ShouldNotBeNull().Reserved.ShouldBe(2);
    }
}
