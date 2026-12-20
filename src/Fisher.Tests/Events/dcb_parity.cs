using Fisher.Linq;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Events.Dcb;

/*
 * fisher#716 — DCB parity with Marten 10 (JasperFx 3.21.0). The store-neutral behaviour is pinned by the shared
 * suites enrolled in fisher_event_store_compliance (DcbTagRuleCompliance, DcbTagAttributeCompliance,
 * DcbIdentityFromTagCompliance, DcbHasTagLinqCompliance). What is here is Fisher's own spelling of the same
 * capabilities, run end to end, and it is the compiled source of docs/events/dcb.md.
 */

#region sample_dcb_tag_type_definitions
// A tag type wraps one primitive: a Guid, string, int, long, short or DateOnly
public record LibraryMemberId(Guid Value);

public record LibraryBookId(Guid Value);
#endregion

#region sample_dcb_tag_members
// The event declares its own tags. No WithTag() call, no tag rule
public record BookBorrowed(
    [property: DcbTag] LibraryMemberId Member,
    [property: DcbTag] LibraryBookId Book);

public record BookReturned(
    [property: DcbTag] LibraryMemberId Member,
    [property: DcbTag] LibraryBookId Book);
#endregion

#region sample_dcb_tag_rule_events
// These name the member as a plain Guid, so a rule derives the tag
public interface ILibraryMemberEvent
{
    Guid Member { get; }
}

public record FineCharged(Guid Member, decimal Amount) : ILibraryMemberEvent;

public record FinePaid(Guid Member, decimal Amount) : ILibraryMemberEvent;
#endregion

public record LibraryNotice(string Text);

#region sample_dcb_fisher_boundary_aggregate
[BoundaryAggregate]
public partial class MemberLoanLimit
{
    public int OnLoan { get; set; }
    public decimal Fines { get; set; }

    public void Apply(BookBorrowed e) => OnLoan++;

    public void Apply(BookReturned e) => OnLoan--;

    public void Apply(FineCharged e) => Fines += e.Amount;

    public void Apply(FinePaid e) => Fines -= e.Amount;
}
#endregion

#region sample_identity_from_tag_projection
public class MemberAccount
{
    public Guid Id { get; set; }
    public int OnLoan { get; set; }
    public decimal Fines { get; set; }
}

public partial class MemberAccountProjection : Fisher.Projections.MultiStreamProjection<MemberAccount, Guid>
{
    public MemberAccountProjection()
    {
        // Every event tagged with a LibraryMemberId goes to that member's account, whichever stream it is in.
        // The identity is the Guid inside the tag.
        IdentityFromTag<LibraryMemberId>();
    }

    public void Apply(BookBorrowed e, MemberAccount account) => account.OnLoan++;

    public void Apply(BookReturned e, MemberAccount account) => account.OnLoan--;

    public void Apply(FineCharged e, MemberAccount account) => account.Fines += e.Amount;

    public void Apply(FinePaid e, MemberAccount account) => account.Fines -= e.Amount;
}
#endregion

public class dcb_parity : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("dcb-parity");
    private readonly List<DocumentStore> _stores = [];

    private readonly LibraryMemberId _ada = new(Guid.NewGuid());
    private readonly LibraryMemberId _grace = new(Guid.NewGuid());
    private readonly LibraryBookId _book = new(Guid.NewGuid());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        _database.Dispose();
    }

    private async Task<DocumentStore> StoreAsync(Action<StoreOptions>? configure = null,
        ProjectionLifecycle? accounts = null, TenancyStyle tenancy = TenancyStyle.Single)
    {
        var store = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.TenancyStyle = tenancy;

            opts.Events.AddEventType<BookBorrowed>();
            opts.Events.AddEventType<BookReturned>();
            opts.Events.AddEventType<FineCharged>();
            opts.Events.AddEventType<FinePaid>();
            opts.Events.AddEventType<LibraryNotice>();

            #region sample_dcb_registering_tag_types
            // One fi_event_tag_<suffix> table per tag type
            opts.Events.RegisterTagType<LibraryMemberId>("member");
            opts.Events.RegisterTagType<LibraryBookId>("book");
            #endregion

            if (accounts is { } lifecycle)
            {
                opts.Projections.Add(new MemberAccountProjection(), lifecycle);
            }

            configure?.Invoke(opts);
        });

        _stores.Add(store);
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        return store;
    }

    private static void TagRules(StoreOptions opts)
    {
        #region sample_dcb_tag_rules
        // Declared on the interface, so it reaches every event that names a member
        opts.Events.TagWith<ILibraryMemberEvent>(e => new LibraryMemberId(e.Member));
        #endregion
    }

    private async Task LendAndFineAsync(DocumentStore store, string? tenantId = null)
    {
        await using var session = tenantId is null ? store.LightweightSession() : store.LightweightSession(tenantId);

        // Two streams: a record built from several streams is the reason to read by tag
        session.Events.StartStream(Guid.NewGuid(), new BookBorrowed(_ada, _book));
        session.Events.StartStream(Guid.NewGuid(), new FineCharged(_ada.Value, 2.5m));
        await session.SaveChangesAsync(Token);
    }

    // ---- tag sources ----

    [Fact]
    public async Task dcb_tag_members_and_a_tag_rule_tag_an_ordinary_append()
    {
        var store = await StoreAsync(TagRules);
        await LendAndFineAsync(store);

        await using var query = store.QuerySession();

        #region sample_dcb_query_by_single_tag
        var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada));
        #endregion

        events.Select(x => x.Data.GetType()).ShouldBe([typeof(BookBorrowed), typeof(FineCharged)]);

        // The [DcbTag] member put a second tag type on the borrowing, and the rule had nothing to add to it
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_book), Token)).Single().Data
            .ShouldBeOfType<BookBorrowed>();
    }

    [Fact]
    public async Task an_explicit_tag_still_works_and_composes_with_the_declared_ones()
    {
        var store = await StoreAsync();

        await using (var session = store.LightweightSession())
        {
            #region sample_dcb_tagging_events
            var notice = session.Events.BuildEvent(new LibraryNotice("Overdue"));
            notice.WithTag(_ada, _book);
            session.Events.StartStream(Guid.NewGuid(), notice);
            await session.SaveChangesAsync();
            #endregion
        }

        await using var query = store.QuerySession();
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada), Token)).Count.ShouldBe(1);
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_book), Token)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task one_store_wide_rule_can_derive_every_tag()
    {
        var store = await StoreAsync(opts =>
        {
            #region sample_dcb_tag_events_by
            opts.Events.TagEventsBy(data => data switch
            {
                ILibraryMemberEvent e => [new LibraryMemberId(e.Member)],
                _ => null
            });
            #endregion
        });

        await LendAndFineAsync(store);

        await using var query = store.QuerySession();
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada), Token)).Count.ShouldBe(2);
        store.Options.Events.TagRules.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_rule_producing_an_unregistered_tag_type_is_refused_when_the_event_is_built()
    {
        var store = await StoreAsync(opts => opts.Events.TagWith<LibraryNotice>(e => new UnregisteredShelf(e.Text)));

        await using var session = store.LightweightSession();

        var refusal = Should.Throw<InvalidOperationException>(() =>
            session.Events.StartStream(Guid.NewGuid(), new LibraryNotice("Shelf 9")));

        refusal.Message.ShouldContain(nameof(UnregisteredShelf));
        refusal.Message.ShouldContain("RegisterTagType");
    }

    public record UnregisteredShelf(string Value);

    // A struct tag type, for the typed rule's struct overload
    public record struct FinedMemberId(Guid Value);

    private static void TypedTagRules(StoreOptions opts)
    {
        opts.Events.RegisterTagType<FinedMemberId>("fined_member");

        #region sample_dcb_typed_tag_rules
        // The second type argument is the tag type the rule produces
        opts.Events.TagWith<ILibraryMemberEvent, LibraryMemberId>(e => new LibraryMemberId(e.Member));

        // A struct tag type works too, and null still leaves the event untagged
        opts.Events.TagWith<FineCharged, FinedMemberId>(e =>
            e.Amount == 0m ? null : new FinedMemberId(e.Member));
        #endregion
    }

    /// <summary>
    ///     fisher#724 (jasperfx#1356): typed rules through the public <c>opts.Events</c> tag exactly like the untyped
    ///     ones, and the store's registry reports the tag types they produce, which is what an Event Model reads.
    /// </summary>
    [Fact]
    public async Task typed_tag_rules_tag_an_ordinary_append_and_report_their_tag_types()
    {
        var store = await StoreAsync(TypedTagRules);
        await LendAndFineAsync(store);

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new FineCharged(_grace.Value, 0m));
            await session.SaveChangesAsync(Token);
        }

        await using (var query = store.QuerySession())
        {
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada), Token))
                .Select(x => x.Data.GetType()).ShouldBe([typeof(BookBorrowed), typeof(FineCharged)]);

            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(new FinedMemberId(_ada.Value)), Token))
                .Single().Data.ShouldBeOfType<FineCharged>();

            // The zero fine was tagged with the member, but the struct rule returned null
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_grace), Token)).Count.ShouldBe(1);
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(new FinedMemberId(_grace.Value)), Token))
                .ShouldBeEmpty();
        }

        // The rule declared on the interface counts for every event that implements it. [DcbTag] members are not
        // rules, so BookBorrowed reports none.
        var registry = store.Options.EventGraph;
        registry.TagTypesFromRules(typeof(FineCharged)).ShouldBe([typeof(LibraryMemberId), typeof(FinedMemberId)]);
        registry.TagTypesFromRules(typeof(FinePaid)).ShouldBe([typeof(LibraryMemberId)]);
        registry.TagTypesFromRules(typeof(BookBorrowed)).ShouldBeEmpty();
    }

    [Fact]
    public void an_untyped_rule_does_not_report_a_tag_type()
    {
        var opts = new StoreOptions();
        opts.Events.TagWith<FineCharged>(e => new LibraryMemberId(e.Member));
        opts.Events.TagWith<FineCharged, FinedMemberId>(e => new FinedMemberId(e.Member));

        opts.EventGraph.TagTypesFromRules(typeof(FineCharged)).ShouldBe([typeof(FinedMemberId)]);
    }

    // ---- reads through a plain query session (marten's dcb_tag_queries_on_a_query_session) ----

    [Fact]
    public async Task tag_reads_work_through_a_plain_query_session()
    {
        var store = await StoreAsync(TagRules);
        await LendAndFineAsync(store);

        await using IQuerySession query = store.QuerySession();

        #region sample_dcb_query_multiple_tags_or
        // Conditions are OR'd: every event carrying either tag, each event once
        var either = await query.Events.QueryByTagsAsync(
            new EventTagQuery().Or(_ada).Or(_book));
        #endregion

        either.Count.ShouldBe(2);

        #region sample_dcb_query_by_event_type
        // A condition can be narrowed to one event type
        var fines = await query.Events.QueryByTagsAsync(
            EventTagQuery.For(_ada).AndEventsOfType<FineCharged>());
        #endregion

        fines.Single().Data.ShouldBeOfType<FineCharged>();

        #region sample_dcb_aggregate_by_tags
        var limit = await query.Events.AggregateByTagsAsync<MemberLoanLimit>(
            new EventTagQuery().Or(_ada));
        #endregion

        limit.ShouldNotBeNull();
        limit.OnLoan.ShouldBe(1);
        limit.Fines.ShouldBe(2.5m);

        #region sample_dcb_events_exist
        var hasHistory = await query.Events.EventsExistAsync(new EventTagQuery().Or(_ada));
        #endregion

        hasHistory.ShouldBeTrue();
        (await query.Events.EventsExistAsync(new EventTagQuery().Or(_grace), Token)).ShouldBeFalse();
        (await query.Events.AggregateByTagsAsync<MemberLoanLimit>(new EventTagQuery().Or(_grace), Token))
            .ShouldBeNull();
    }

    [Fact]
    public async Task tag_reads_through_a_query_session_are_isolated_by_tenant()
    {
        var store = await StoreAsync(TagRules, tenancy: TenancyStyle.Conjoined);
        await LendAndFineAsync(store, "red");

        await using (var red = store.QuerySession("red"))
        {
            (await red.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada), Token)).Count.ShouldBe(2);
        }

        await using var blue = store.QuerySession("blue");
        (await blue.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada), Token)).ShouldBeEmpty();
        (await blue.Events.EventsExistAsync(new EventTagQuery().Or(_ada), Token)).ShouldBeFalse();
        (await blue.Events.AggregateByTagsAsync<MemberLoanLimit>(new EventTagQuery().Or(_ada), Token))
            .ShouldBeNull();
    }

    // ---- HasTag in a LINQ predicate ----

    [Fact]
    public async Task has_tag_composes_with_ordinary_event_predicates()
    {
        var store = await StoreAsync(TagRules);
        await LendAndFineAsync(store);

        var since = DateTimeOffset.UtcNow.AddMinutes(-5);
        var fineType = store.Options.EventGraph.EventMappingFor(typeof(FineCharged)).EventTypeName;

        await using var session = store.QuerySession();

        #region sample_dcb_has_tag_in_where
        // One predicate: a tag, an event type and a time window, ANDed in one Where()
        var recentFines = await session.Events.QueryEventsAsync(e =>
            e.HasTag(_ada) && e.EventTypeName == fineType && e.Timestamp > since);
        #endregion

        recentFines.Single().Data.ShouldBeOfType<FineCharged>();

        // Two tags ANDed: only the borrowing carries both
        (await session.Events.QueryEventsAsync(e => e.HasTag(_ada) && e.HasTag(_book), Token))
            .Single().Data.ShouldBeOfType<BookBorrowed>();

        // Negated
        (await session.Events.QueryEventsAsync(e => e.HasTag(_ada) && !e.HasTag(_book), Token))
            .Single().Data.ShouldBeOfType<FineCharged>();

        // The composable IQueryable<IEvent> reaches the same translator. It is not a session.Query<T>(), so it
        // takes JasperFx.Events.Documents' shared terminator
        var raw = await JasperFx.Events.Documents.DocumentQueryableExtensions.ToListAsync(
            ((IEventStore)store).OpenReadOnlyEventStore().QueryRawEvents().Where(e => e.HasTag(_book)), Token);
        raw.Single().Data.ShouldBeOfType<BookBorrowed>();
    }

    [Fact]
    public async Task assign_tag_where_can_select_by_an_existing_tag()
    {
        var store = await StoreAsync(TagRules);
        await LendAndFineAsync(store);

        // Retroactively tag every event of Ada's with Grace too, as a merge of two accounts would
        await using (var session = store.LightweightSession())
        {
            session.Events.AssignTagWhere(e => e.HasTag(_ada), _grace);
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.QuerySession();
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_grace), Token)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task has_tag_for_an_unregistered_tag_type_is_refused_by_name()
    {
        var store = await StoreAsync();
        await using var session = store.QuerySession();

        var refusal = await Should.ThrowAsync<InvalidOperationException>(() =>
            session.Events.QueryEventsAsync(e => e.HasTag(new UnregisteredShelf("9")), Token));

        refusal.Message.ShouldContain("RegisterTagType<UnregisteredShelf>()");
    }

    [Fact]
    public async Task has_tag_outside_an_event_query_is_refused()
    {
        var store = await StoreAsync();
        await using var session = store.QuerySession();

        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            session.Query<MemberAccount>().Where(x => ((IEvent)(object)x).HasTag(_ada)).ToListAsync(Token));
    }

    [Fact]
    public void has_tag_cannot_be_invoked_directly()
    {
        var @event = new Event<LibraryNotice>(new LibraryNotice("x"));
        Should.Throw<NotSupportedException>(() => @event.HasTag(_ada));
    }

    // ---- a boundary over the declared tags ----

    [Fact]
    public async Task a_boundary_over_declared_tags_refuses_a_concurrent_append()
    {
        var store = await StoreAsync(TagRules);
        await LendAndFineAsync(store);

        await using var session = store.LightweightSession();

        #region sample_dcb_fetch_for_writing_by_tags
        var boundary = await session.Events.FetchForWritingByTags<MemberLoanLimit>(
            new EventTagQuery().Or(_ada));

        if (boundary.Aggregate is { OnLoan: < 5, Fines: 0 })
        {
            // Tagged by its [DcbTag] members, so it lands inside the boundary it was decided against
            boundary.AppendOne(new BookBorrowed(_ada, new LibraryBookId(Guid.NewGuid())));
        }
        #endregion

        boundary.Aggregate!.Fines.ShouldBe(2.5m);

        // Somebody else pays the fine and borrows in the meantime
        await using (var other = store.LightweightSession())
        {
            other.Events.StartStream(Guid.NewGuid(), new FinePaid(_ada.Value, 2.5m));
            await other.SaveChangesAsync(Token);
        }

        boundary.AppendOne(new BookReturned(_ada, _book));

        #region sample_dcb_handling_concurrency
        try
        {
            await session.SaveChangesAsync();
        }
        catch (DcbConcurrencyException e)
        {
            // Something matching the boundary's query was appended after it was read. Read it again and
            // decide again; e.ConflictingSequence, e.ConflictingEventType and e.ConflictingTags say what moved.
            e.ConflictingEventType.ShouldNotBeNull();
        }
        #endregion
    }

    // ---- IdentityFromTag ----

    [Fact]
    public async Task an_inline_projection_groups_by_the_declared_and_rule_derived_tags()
    {
        var store = await StoreAsync(TagRules, ProjectionLifecycle.Inline);
        await LendAndFineAsync(store);

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new BookBorrowed(_grace, _book));
            session.Events.StartStream(Guid.NewGuid(), new FinePaid(_ada.Value, 1m));
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.QuerySession();

        var ada = await query.LoadAsync<MemberAccount>(_ada.Value, Token);
        ada.ShouldNotBeNull();
        ada.OnLoan.ShouldBe(1);
        ada.Fines.ShouldBe(1.5m);

        (await query.LoadAsync<MemberAccount>(_grace.Value, Token))!.OnLoan.ShouldBe(1);
    }

    [Fact]
    public async Task an_async_projection_groups_by_the_stored_tags_and_a_rebuild_reproduces_it()
    {
        var store = await StoreAsync(TagRules, ProjectionLifecycle.Async);
        await LendAndFineAsync(store);

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<MemberAccount>(_ada.Value, Token))!.Fines.ShouldBe(2.5m);
        }

        #region sample_rebuilding_an_identity_from_tag_projection
        // A rebuild reads the tags back from fi_event_tag_member, so it groups exactly as the live projection did
        await daemon.RebuildProjectionAsync<MemberAccountProjection>(CancellationToken.None);
        #endregion

        await using (var query = store.QuerySession())
        {
            var ada = await query.LoadAsync<MemberAccount>(_ada.Value, Token);
            ada.ShouldNotBeNull();
            ada.OnLoan.ShouldBe(1);
            ada.Fines.ShouldBe(2.5m);
        }

        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task identity_from_an_unregistered_tag_type_is_refused_at_startup()
    {
        var refusal = await Should.ThrowAsync<Exception>(async () =>
        {
            var store = DocumentStore.For(opts =>
            {
                opts.ConnectionString = _database.ConnectionString;
                opts.Events.AddEventType<FineCharged>();

                // Never registers LibraryMemberId, and no event the projection handles has a [DcbTag] member of
                // that type, so nothing discovers it either (Fisher 2.2: a [DcbTag] member's type is registered by
                // itself, which is why this is not MemberAccountProjection any more).
                opts.Projections.Add(new FineAccountProjection(), ProjectionLifecycle.Inline);
            });
            _stores.Add(store);
            await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        });

        refusal.ToString().ShouldContain(nameof(LibraryMemberId));
        refusal.ToString().ShouldContain("RegisterTagType");
    }

    [Fact]
    public async Task a_dcb_tag_member_on_an_event_registered_with_AddEventType_registers_its_tag_type()
    {
        // jasperfx#1451, Fisher 2.2: EventGraph hands tag discovery the events AddEventType registered, so the
        // LibraryMemberId and LibraryBookId members of BookBorrowed get tag tables with no RegisterTagType and no
        // projection that handles the event.
        var store = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.Events.AddEventType<BookBorrowed>();
        });
        _stores.Add(store);

        store.Options.EventGraph.FindTagType(typeof(LibraryMemberId)).ShouldNotBeNull();
        store.Options.EventGraph.FindTagType(typeof(LibraryBookId)).ShouldNotBeNull();

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new BookBorrowed(_ada, _book));
            await session.SaveChangesAsync(Token);
        }

        await using var query = store.QuerySession();
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(_ada), Token)).Single().Data
            .ShouldBeOfType<BookBorrowed>();
    }
}

/// <summary>
///     <see cref="MemberAccountProjection" /> without the [DcbTag] events, so its LibraryMemberId identity is never
///     discovered and has to be registered.
/// </summary>
public partial class FineAccountProjection : Fisher.Projections.MultiStreamProjection<MemberAccount, Guid>
{
    public FineAccountProjection()
    {
        IdentityFromTag<LibraryMemberId>();
    }

    public void Apply(FineCharged e, MemberAccount account) => account.Fines += e.Amount;

    public void Apply(FinePaid e, MemberAccount account) => account.Fines -= e.Amount;
}

/*
 * marten#6227's shape on Fisher: IdentityFromTag<TTag>() with the tag type itself as the projection's identity,
 * where the tag is a record CLASS. On Marten this threw an ArgumentNullException from deep inside validation.
 */

public record ShelfTag(Guid Value);

public record ShelfStocked(int Books);

public class ShelfCount
{
    public ShelfTag Id { get; set; } = null!;
    public int Books { get; set; }
}

public partial class ShelfCountProjection : Fisher.Projections.MultiStreamProjection<ShelfCount, ShelfTag>
{
    public ShelfCountProjection() => IdentityFromTag<ShelfTag>();

    public void Apply(ShelfStocked e, ShelfCount count) => count.Books += e.Books;
}

public class identity_from_a_record_class_tag : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("dcb-record-class-identity");

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Fisher keys a document by a class id as well as a struct one, so the tag itself works as the identity:
    ///     grouped inline, and loaded by the tag value. Nothing to fix here; pinned so it stays that way.
    /// </summary>
    [Fact]
    public async Task a_record_class_tag_can_be_the_projection_identity()
    {
        await using var store = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.AddEventType<ShelfStocked>();
            opts.Events.RegisterTagType<ShelfTag>("shelf");
            opts.Projections.Add(new ShelfCountProjection(), ProjectionLifecycle.Inline);
        });

        var shelf = new ShelfTag(Guid.NewGuid());

        await using (var session = store.LightweightSession())
        {
            var stocked = session.Events.BuildEvent(new ShelfStocked(3));
            stocked.WithTag(shelf);
            session.Events.StartStream(Guid.NewGuid(), stocked);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var query = store.QuerySession();
        (await query.LoadAsync<ShelfCount>(shelf, TestContext.Current.CancellationToken))!.Books.ShouldBe(3);
    }
}
