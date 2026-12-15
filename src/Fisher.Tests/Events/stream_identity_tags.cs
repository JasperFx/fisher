using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events.StreamIdentityTags;

#region sample_fisher_stream_identity_tag_types

// A folio's tag: its value IS the identity of the folio's stream
public record FolioId(Guid Value);

// A guest's tag, a second stream identity, for the ambiguity rule
public record GuestId(Guid Value);

// A room's tag: an int can't key a stream, so it stays a plain tag
public record FolioRoom(int Value);

#endregion

public record FolioOpened(FolioId Folio, decimal Deposit);

public record FolioCharged(decimal Amount);

public record FolioSettled(decimal Total);

public record GuestCheckedIn(FolioId Folio, GuestId Guest);

public record StringFolioCode(string Value);

// The boundary's view of one folio, folded from the events carrying its tag
[BoundaryAggregate]
public partial class FolioBalance
{
    public decimal Deposit { get; set; }
    public decimal Charged { get; set; }

    public void Apply(FolioOpened e) => Deposit = e.Deposit;
    public void Apply(FolioCharged e) => Charged += e.Amount;
}

// A plain single-stream snapshot, keyed by the folio's stream
public partial class Folio
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public bool Settled { get; set; }

    public static Folio Create(FolioOpened e) => new() { Total = e.Deposit };
    public void Apply(FolioCharged e) => Total += e.Amount;
    public void Apply(FolioSettled e) => Settled = true;
}

/// <summary>
///     jasperfx#1419 (Marten 10.2 / Polecat 6.2 parity): a DCB tag type declared a stream identity. Fisher's boundary is
///     the shared <c>EventBoundary&lt;T&gt;</c>, so the routing and the startup validation come with the JasperFx bump;
///     these are Fisher's own checks on top of the shared <c>DcbStreamIdentityTagCompliance</c> suite, under the one
///     writer per file.
/// </summary>
public class stream_identity_tags : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("stream-identity-tags");
    private DocumentStore? _store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DocumentStore Store => _store!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_store is not null) await _store.DisposeAsync();
        _database.Dispose();
    }

    private void build(Action<StoreOptions> configure)
        => _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            configure(options);
        });

    private void configure()
        => build(options =>
        {
            #region sample_fisher_registering_a_stream_identity_tag

            // Events a DCB boundary appends with a FolioId tag go to the folio's stream
            options.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity();
            options.Events.RegisterTagType<GuestId>("guest").AsStreamIdentity();

            // A plain tag, as before
            options.Events.RegisterTagType<FolioRoom>("folio_room");

            // So Folio can be an ordinary snapshot of that stream
            options.Projections.Snapshot<Folio>(SnapshotLifecycle.Inline);

            #endregion
        });

    private async Task<FolioId> openFolioAsync(decimal deposit)
    {
        var folio = new FolioId(Guid.NewGuid());

        await using var session = Store.LightweightSession();
        var boundary =
            await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio), Ct);
        boundary.AppendOne(session.Events.BuildEvent(new FolioOpened(folio, deposit)).WithTag(folio));
        await session.SaveChangesAsync(Ct);

        return folio;
    }

    [Fact]
    public async Task a_boundary_appends_to_the_stream_the_tag_keys()
    {
        configure();
        var folio = await openFolioAsync(100m);

        await using (var session = Store.LightweightSession())
        {
            var boundary =
                await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio), Ct);

            // Tagged with the folio and with a plain room tag: the folio's tag picks the stream
            boundary.AppendOne(session.Events.BuildEvent(new FolioCharged(25m)).WithTag(folio, new FolioRoom(101)));
            boundary.AppendOne(session.Events.BuildEvent(new FolioSettled(125m)).WithTag(folio));

            await session.SaveChangesAsync(Ct);
        }

        await using var query = Store.QuerySession();

        var events = await query.Events.FetchStreamAsync(folio.Value, token: Ct);
        events.Select(x => x.Data.GetType()).ShouldBe([typeof(FolioOpened), typeof(FolioCharged), typeof(FolioSettled)]);
        events.Select(x => x.Version).ShouldBe([1L, 2L, 3L]);

        var document = (await query.LoadAsync<Folio>(folio.Value, Ct)).ShouldNotBeNull();
        document.Total.ShouldBe(125m);
        document.Settled.ShouldBeTrue();
    }

    /// <summary>
    ///     The boundary's DCB check guards the decision; the stream's version guards an aggregate writer that loaded the
    ///     same stream by id. Both hold under the file's one writer.
    /// </summary>
    [Fact]
    public async Task a_writer_holding_the_stream_fails_its_own_version_check()
    {
        configure();
        var folio = await openFolioAsync(100m);

        await using var holder = Store.LightweightSession();
        var stream = await holder.Events.FetchForWriting<Folio>(folio.Value, Ct);

        await using (var decider = Store.LightweightSession())
        {
            var boundary =
                await decider.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio), Ct);
            boundary.AppendOne(decider.Events.BuildEvent(new FolioCharged(5m)).WithTag(folio));
            await decider.SaveChangesAsync(Ct);
        }

        stream.AppendOne(new FolioCharged(7m));
        await Should.ThrowAsync<ConcurrencyException>(() => holder.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task two_stream_identity_values_on_one_event_are_refused()
    {
        configure();
        var folio = await openFolioAsync(100m);

        await using var session = Store.LightweightSession();
        var boundary =
            await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio), Ct);

        await Should.ThrowAsync<AmbiguousTagStreamException>(async () =>
        {
            boundary.AppendOne(session.Events.BuildEvent(new GuestCheckedIn(folio, new GuestId(Guid.NewGuid())))
                .WithTag(folio, new GuestId(Guid.NewGuid())));
            await session.SaveChangesAsync(Ct);
        });
    }

    [Fact]
    public void a_string_stream_identity_on_a_guid_store_is_refused_when_the_store_is_built()
    {
        Should.Throw<Exception>(() =>
                build(options => options.Events.RegisterTagType<StringFolioCode>("folio_code").AsStreamIdentity()))
            .ToString().ShouldContain(nameof(StringFolioCode));
    }

    /// <summary>
    ///     Fails with the hand-built descriptor Fisher used before 2.1, which never set the stream-identity fields.
    /// </summary>
    [Fact]
    public async Task the_usage_descriptor_says_which_tag_types_are_stream_identities()
    {
        build(options =>
        {
            options.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity(primary: true);
            options.Events.RegisterTagType<FolioRoom>("folio_room");
        });

        var usage = await ((IEventStore)Store).TryCreateUsage(Ct);
        usage.ShouldNotBeNull();

        var folio = usage.TagTypes.Single(x => x.TagType == typeof(FolioId).FullName);
        folio.IsStreamIdentity.ShouldBeTrue();
        folio.IsPrimaryStreamIdentity.ShouldBeTrue();

        usage.TagTypes.Single(x => x.TagType == typeof(FolioRoom).FullName).IsStreamIdentity.ShouldBeFalse();
    }
}
