using Fisher.Events.Daemon;
using Fisher.Tests.Events;
using JasperFx;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Daemon;

/// <summary>
///     The event loader the async daemon pages through.
/// </summary>
public class daemon_event_loading : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("loader");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private FisherEventLoader TheLoader => new(_store.Database, _store.Options);

    private static EventRequest Request(long floor, long highWater, int batchSize = 100,
        ErrorHandlingOptions? errors = null)
        => new()
        {
            Floor = floor,
            HighWater = highWater,
            BatchSize = batchSize,
            Name = new ShardName("tally"),
            ErrorOptions = errors ?? new ErrorHandlingOptions()
        };

    /// <summary>Make the row at <paramref name="sequence" /> hold a body the serializer cannot read.</summary>
    /// <remarks>
    ///     Not well-formed JSON of the wrong shape, deliberately. The serializer's naming policy
    ///     decides which keys a body is read by, so a well-formed object with a mistyped member is
    ///     liable to deserialize to a default-valued event instead of failing — which is how the
    ///     first version of these tests passed against a store that raised nothing.
    /// </remarks>
    private async Task CorruptBodyAsync(long sequence)
    {
        await using var connection =
            await _store.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "update fi_events set data = 'not json at all' where seq_id = @seq";
        command.Parameters.AddWithValue("@seq", sequence);
        (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    private async Task<Guid> AppendAsync(params object[] events)
    {
        var streamId = Guid.NewGuid();

        await using var session = _store.LightweightSession();
        session.Events.StartStream(streamId, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        return streamId;
    }

    [Fact]
    public async Task an_empty_store_yields_an_empty_page()
    {
        var page = await TheLoader.LoadAsync(Request(0, 0), TestContext.Current.CancellationToken);

        page.ShouldBeEmpty();
    }

    [Fact]
    public async Task events_load_in_sequence_order()
    {
        await AppendAsync(new QuestStarted("one"), new MemberJoined("Frodo"));
        await AppendAsync(new QuestStarted("two"));

        var page = await TheLoader.LoadAsync(Request(0, 3), TestContext.Current.CancellationToken);

        page.Count.ShouldBe(3);
        page.Select(x => x.Sequence).ShouldBe([1, 2, 3]);
    }

    /// <summary>
    ///     The floor is exclusive and the ceiling inclusive, which is what lets the daemon page by
    ///     handing back the last sequence it saw.
    /// </summary>
    [Fact]
    public async Task the_floor_is_exclusive_and_the_ceiling_inclusive()
    {
        await AppendAsync(new QuestStarted("one"), new QuestStarted("two"), new QuestStarted("three"));

        var page = await TheLoader.LoadAsync(Request(1, 2), TestContext.Current.CancellationToken);

        page.Select(x => x.Sequence).ShouldBe([2]);
    }

    [Fact]
    public async Task the_batch_size_bounds_the_page()
    {
        await AppendAsync(new QuestStarted("one"), new QuestStarted("two"), new QuestStarted("three"));

        var page = await TheLoader.LoadAsync(Request(0, 3, batchSize: 2), TestContext.Current.CancellationToken);

        page.Count.ShouldBe(2);

        // A full page means there may be more, so the ceiling is where the page ended rather than the
        // high-water mark — that is what makes the next request resume correctly.
        page.Ceiling.ShouldBe(2);
    }

    [Fact]
    public async Task a_partial_page_takes_the_high_water_mark_as_its_ceiling()
    {
        await AppendAsync(new QuestStarted("one"), new QuestStarted("two"));

        var page = await TheLoader.LoadAsync(Request(0, 2, batchSize: 10), TestContext.Current.CancellationToken);

        page.Ceiling.ShouldBe(2);
    }

    /// <summary>
    ///     Archived events are excluded — an archived stream is out of the projection's world, and the
    ///     <c>(is_archived, seq_id)</c> index exists so this predicate is not a scan.
    /// </summary>
    [Fact]
    public async Task archived_events_are_not_loaded()
    {
        var streamId = await AppendAsync(new QuestStarted("one"), new QuestStarted("two"));
        await AppendAsync(new QuestStarted("three"));

        await using (var session = _store.LightweightSession())
        {
            session.Events.ArchiveStream(streamId);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var page = await TheLoader.LoadAsync(Request(0, 3), TestContext.Current.CancellationToken);

        page.Count.ShouldBe(1);
        page.Single().Data.ShouldBeOfType<QuestStarted>().Name.ShouldBe("three");
    }

    /// <summary>
    ///     Each event keeps its own stream identity: a page spans streams, so taking it from the
    ///     hydration context would stamp every event with the same wrong id.
    /// </summary>
    [Fact]
    public async Task events_keep_the_stream_they_came_from()
    {
        var first = await AppendAsync(new QuestStarted("one"));
        var second = await AppendAsync(new QuestStarted("two"));

        var page = await TheLoader.LoadAsync(Request(0, 2), TestContext.Current.CancellationToken);

        page.Select(x => x.StreamId).ShouldBe([first, second]);
    }

    [Fact]
    public async Task events_are_fully_hydrated()
    {
        await AppendAsync(new QuestStarted("Destroy the ring"));

        var page = await TheLoader.LoadAsync(Request(0, 1), TestContext.Current.CancellationToken);

        var @event = page.Single();
        @event.Data.ShouldBeOfType<QuestStarted>().Name.ShouldBe("Destroy the ring");
        @event.Version.ShouldBe(1);
        @event.Sequence.ShouldBe(1);
        @event.Id.ShouldNotBe(Guid.Empty);
    }

    /// <summary>
    ///     A subscription that names its event types reads only those, and the filtered-out events
    ///     still count toward the page's range so paging does not stall on them.
    /// </summary>
    [Fact]
    public async Task an_event_type_filter_narrows_the_page()
    {
        await AppendAsync(new QuestStarted("one"), new MemberJoined("Frodo"), new QuestStarted("two"));

        var filtering = new EventFilterable();
        filtering.IncludeType<QuestStarted>();

        var loader = new FisherEventLoader(_store.Database, _store.Options, filtering);
        var page = await loader.LoadAsync(Request(0, 3), TestContext.Current.CancellationToken);

        page.Count.ShouldBe(2);
        page.ShouldAllBe(x => x.Data is QuestStarted);
    }

    private FisherEventLoader FilteredLoader()
    {
        var filtering = new EventFilterable();
        filtering.IncludeType<QuestStarted>();

        return new FisherEventLoader(_store.Database, _store.Options, filtering);
    }

    /// <summary>
    ///     The discriminating fact for pushing the type filter into SQL (fisher#153). The run of
    ///     non-matching events is longer than the batch size, so a loader that read every row and
    ///     filtered client-side would count the discarded rows against the batch and report a
    ///     ceiling at the last <em>matched</em> sequence — paging through the run one batch of
    ///     discards at a time. With the filter in SQL the query scans the whole range for matches,
    ///     comes back short of the batch size, and honestly reports the high-water mark as its
    ///     ceiling: the floor advances past the entire filtered-out run in one page, so a
    ///     projection scoped to a few event types cannot stall behind events it will never apply.
    /// </summary>
    [Fact]
    public async Task a_filtered_page_advances_past_a_run_of_non_matching_events()
    {
        await AppendAsync(new QuestStarted("one"));
        await AppendAsync(Enumerable.Range(0, 10)
            .Select(object (i) => new MemberJoined($"member-{i}"))
            .ToArray());

        var page = await FilteredLoader()
            .LoadAsync(Request(0, 11, batchSize: 3), TestContext.Current.CancellationToken);

        page.Count.ShouldBe(1);
        page.Single().Data.ShouldBeOfType<QuestStarted>();

        // Everything up to the high-water mark was scanned for matches, so the ceiling is the
        // high-water mark — the next request's floor is already past the whole non-matching run.
        page.Ceiling.ShouldBe(11);
    }

    /// <summary>
    ///     The other half of the ceiling contract under a SQL-side filter: a page that fills the
    ///     batch with matching events claims only as far as its last row. The non-matching events
    ///     interleaved below the ceiling are stepped over for good; the ones above it are scanned
    ///     again by the next request, which re-delivers nothing because they still do not match.
    /// </summary>
    [Fact]
    public async Task a_full_page_of_matching_events_reports_the_last_matched_sequence()
    {
        await AppendAsync(new QuestStarted("one"), new MemberJoined("A"), new QuestStarted("two"),
            new MemberJoined("B"), new QuestStarted("three"), new MemberJoined("C"));

        var page = await FilteredLoader()
            .LoadAsync(Request(0, 6, batchSize: 2), TestContext.Current.CancellationToken);

        page.Select(x => x.Sequence).ShouldBe([1, 3]);
        page.Ceiling.ShouldBe(3);

        // And the next page picks up from there and finishes the range.
        var next = await FilteredLoader()
            .LoadAsync(Request(3, 6, batchSize: 2), TestContext.Current.CancellationToken);

        next.Select(x => x.Sequence).ShouldBe([5]);
        next.Ceiling.ShouldBe(6);
    }

    /// <summary>
    ///     Direct proof the filter runs in SQL rather than after hydration: a non-matching row
    ///     whose <c>dotnet_type</c> cannot resolve would throw <c>UnknownEventTypeException</c> if
    ///     it were hydrated first (<c>SkipUnknownEvents</c> defaults to off). Filtered in SQL, the
    ///     row never leaves SQLite and the page loads cleanly — which is also the performance
    ///     claim: rows outside the allow-list are never read, hydrated or deserialized.
    /// </summary>
    [Fact]
    public async Task a_non_matching_row_is_never_hydrated()
    {
        await AppendAsync(new QuestStarted("one"), new MemberJoined("Frodo"));

        // Corrupt the MemberJoined row (sequence 2) so that hydrating it must fail.
        await using (var connection =
                     await _store.Database.OpenConnectionAsync(TestContext.Current.CancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                // Both names go: since fisher#795 a row reads back as the registered type stored under its type name
                // first, so overwriting dotnet_type alone no longer makes it unknown
                "update fi_events set type = 'no_such_type', dotnet_type = 'No.Such.Type, NoSuchAssembly' where seq_id = 2";
            (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        // Unfiltered, the daemon meets the poison row and refuses it by name — the pre-existing
        // policy this test leans on as its control.
        await Should.ThrowAsync<JasperFx.Events.UnknownEventTypeException>(async () =>
            await TheLoader.LoadAsync(Request(0, 2), TestContext.Current.CancellationToken));

        // Filtered to QuestStarted, the row is excluded by the SQL and never hydrated at all.
        var page = await FilteredLoader()
            .LoadAsync(Request(0, 2), TestContext.Current.CancellationToken);

        page.Count.ShouldBe(1);
        page.Single().Data.ShouldBeOfType<QuestStarted>();
        page.Ceiling.ShouldBe(2);
    }

    /// <summary>
    ///     fisher#795, Fisher's side of polecat#1268: a row written before its event type moved to another namespace
    ///     names a <c>dotnet_type</c> that no longer resolves, but keeps the stored type name the moved type is
    ///     registered under. The filtered daemon pages by that name (<c>and type in (...)</c>), so the row is loaded,
    ///     and hydrated as the registered type rather than refused as unknown.
    /// </summary>
    [Fact]
    public async Task a_row_written_under_a_type_since_moved_to_another_namespace_loads_through_the_filter()
    {
        await AppendAsync(new QuestStarted("moved"));

        await using (var connection =
                     await _store.Database.OpenConnectionAsync(TestContext.Current.CancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "update fi_events set dotnet_type = 'Old.Namespace.QuestStarted, OldAssembly' where seq_id = 1";
            (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        var page = await FilteredLoader().LoadAsync(Request(0, 1), TestContext.Current.CancellationToken);
        page.Single().Data.ShouldBeOfType<QuestStarted>().Name.ShouldBe("moved");

        (await TheLoader.LoadAsync(Request(0, 1), TestContext.Current.CancellationToken))
            .Single().Data.ShouldBeOfType<QuestStarted>();
    }

    /// <summary>
    ///     A body the serializer cannot read is quarantined and the page carries on, when the policy
    ///     says so (fisher#308).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>`SkipSerializationErrors` was silently a no-op.</b> Fisher raised no
    ///         <c>EventDeserializationFailureException</c> at all, so the policy had nothing to catch:
    ///         the raw <c>JsonException</c> escaped the page, <c>ResilientEventLoader</c> wrapped it
    ///         in <c>EventLoaderException</c> after its retries, and the shard paused as
    ///         <c>ShardFailureCategory.Other</c> with no dead letter. The flag defaults to true on
    ///         <c>ProjectionGraph.Errors</c>, so the store shipped promising a behaviour it did not
    ///         have.
    ///     </para>
    ///     <para>
    ///         The dead letter is what makes a skip different from a silent loss, which is why this
    ///         asserts on the row rather than only on the page: a skip that recorded nothing would
    ///         satisfy every assertion about the surviving event.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task a_bad_body_is_quarantined_and_the_page_carries_on()
    {
        await AppendAsync(new QuestStarted("one"), new QuestStarted("two"));
        await CorruptBodyAsync(1);

        var page = await TheLoader.LoadAsync(
            Request(0, 2, errors: new ErrorHandlingOptions { SkipSerializationErrors = true }),
            TestContext.Current.CancellationToken);

        page.Count.ShouldBe(1);
        page.Single().Sequence.ShouldBe(2);

        // The page still exhausted its range, so the shard does not stall on the skipped row.
        page.Ceiling.ShouldBe(2);

        var letters = await _store.Database.QueryDeadLetterEventsAsync(
            new ShardName("tally"), null, 0, 10, TestContext.Current.CancellationToken);

        var letter = letters.ShouldHaveSingleItem();
        letter.EventSequence.ShouldBe(1);
        letter.ExceptionType.ShouldContain(nameof(JasperFx.Events.EventDeserializationFailureException));
    }

    /// <summary>
    ///     With the policy off the loader refuses by name, and the refusal classifies the shard
    ///     failure itself.
    /// </summary>
    /// <remarks>
    ///     <c>ShardFailureCategory.EventSerialization</c> comes off the exception's own
    ///     <c>IEventFailureContext</c> — the daemon never sniffs a store's exception type names — so
    ///     asserting the category is asserting that a paused shard says <em>why</em> rather than
    ///     reporting <c>Other</c>.
    /// </remarks>
    [Fact]
    public async Task a_bad_body_refuses_by_name_when_the_policy_is_off()
    {
        await AppendAsync(new QuestStarted("one"), new QuestStarted("two"));
        await CorruptBodyAsync(2);

        var ex = await Should.ThrowAsync<JasperFx.Events.EventDeserializationFailureException>(
            async () => await TheLoader.LoadAsync(Request(0, 2), TestContext.Current.CancellationToken));

        ex.ShouldBeOfType<JasperFx.Events.EventDeserializationFailureException>();
        ex.Sequence.ShouldBe(2);
        ex.EventTypeName.ShouldBe(_store.Options.EventGraph.EventMappingFor(typeof(QuestStarted)).EventTypeName);
        ex.InnerException.ShouldBeOfType<System.Text.Json.JsonException>();

        ((JasperFx.Events.Daemon.IEventFailureContext)ex).Category
            .ShouldBe(JasperFx.Events.Daemon.ShardFailureCategory.EventSerialization);

        // Nothing quarantined: the shard is pausing on this row and will meet it again.
        (await _store.Database.QueryDeadLetterEventsAsync(
            new ShardName("tally"), null, 0, 10, TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    /// <summary>
    ///     An unresolvable <c>dotnet_type</c> is still governed by <c>SkipUnknownEvents</c>, not by
    ///     the serialization policy.
    /// </summary>
    /// <remarks>
    ///     The two are deliberately separate operator actions — a missing registration or a
    ///     rolled-back deployment is a deployment fix, where an unreadable body is a data fix — so
    ///     this is the fact that the new branch did not swallow the old one. It fails if the
    ///     serialization catch is widened to <c>Exception</c>.
    /// </remarks>
    [Fact]
    public async Task an_unknown_type_is_not_governed_by_the_serialization_policy()
    {
        await AppendAsync(new QuestStarted("one"));

        await using (var connection =
                     await _store.Database.OpenConnectionAsync(TestContext.Current.CancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                // Both names go (fisher#795)
                "update fi_events set type = 'no_such_type', dotnet_type = 'No.Such.Type, NoSuchAssembly' where seq_id = 1";
            (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        await Should.ThrowAsync<JasperFx.Events.UnknownEventTypeException>(async () =>
            await TheLoader.LoadAsync(
                Request(0, 1, errors: new ErrorHandlingOptions { SkipSerializationErrors = true }),
                TestContext.Current.CancellationToken));
    }
}
