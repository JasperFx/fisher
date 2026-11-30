using Fisher.Storage;
using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Events;

/// <summary>
///     jasperfx#1312 / fisher#700 — <see cref="IEventDatabase.CountEventsInRangesAsync" />, beyond what
///     <c>EventRangeCountCompliance</c> covers: the query plan, single tenancy, and a list longer than any
///     parameter limit.
/// </summary>
/// <remarks>
///     A monitoring console counts the shards that are behind on a timer, so past the semantics what matters is
///     the cost: one statement, and each count a range over an index rather than a scan of the table.
/// </remarks>
public class event_range_counts : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("event-range-counts");
    private DocumentStore _store = null!;
    private DocumentStore _conjoinedStore = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
        });

        _conjoinedStore = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.DatabaseSchemaName = "conjoined";
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.TenancyStyle = TenancyStyle.Conjoined;
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        await _conjoinedStore.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        await _conjoinedStore.DisposeAsync();
        _database.Dispose();
    }

    private async Task<IReadOnlyList<IEvent>> StartAsync(params string[] names)
    {
        var streamId = Guid.NewGuid();

        await using (var session = _store.LightweightSession())
        {
            session.Events.StartStream(streamId, names.Select(x => (object)new QuestStarted(x)).ToArray());
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        return await query.Events.FetchStreamAsync(streamId, token: Token);
    }

    private async Task<IReadOnlyList<string>> PlanAsync(FisherDatabase database)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText = "explain query plan " + database.EventsInRangesSql();
        command.Parameters.AddWithValue("@ranges", """[[0,1000000,null],[5,90,"acme"]]""");

        var details = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            details.Add(reader.GetString(3));
        }

        return details;
    }

    /// <summary>
    ///     Each count is a range over the <c>(is_archived, seq_id)</c> index on both bounds, never a scan. Without
    ///     the conjoined tenant term the index covers the count, so a large range never reads the table.
    /// </summary>
    [Fact]
    public async Task each_count_is_an_index_range()
    {
        var single = await PlanAsync(_store.Database);
        single.ShouldContain(
            x => x.Contains("SEARCH e USING COVERING INDEX ix_fi_events_archived_seq (is_archived=? AND seq_id>? AND seq_id<?)"),
            string.Join(Environment.NewLine, single));
        single.ShouldNotContain(x => x.StartsWith("SCAN e"));

        var conjoined = await PlanAsync(_conjoinedStore.Database);
        conjoined.ShouldContain(
            x => x.Contains("SEARCH e USING INDEX ix_conjoined_fi_events_archived_seq (is_archived=? AND seq_id>? AND seq_id<?)"),
            string.Join(Environment.NewLine, conjoined));
        conjoined.ShouldNotContain(x => x.StartsWith("SCAN e"));
    }

    /// <summary>
    ///     A tenant means nothing to a single-tenanted store, so naming one is ignored rather than counting
    ///     nothing: the events are all stamped with the default tenant.
    /// </summary>
    [Fact]
    public async Task a_tenant_is_ignored_under_single_tenancy()
    {
        var events = await StartAsync("Erebor", "Dale");

        var count = (await _store.Database.CountEventsInRangesAsync([("acme", 0, events[^1].Sequence)], Token)).Single();

        count.TenantId.ShouldBe("acme");
        count.Count.ShouldBe(2);
    }

    /// <summary>
    ///     The ranges are one JSON parameter, so a fleet's worth of shards and tenants is still one statement with
    ///     no parameter limit to chunk around, and every answer lands on its own range.
    /// </summary>
    [Fact]
    public async Task a_long_list_is_answered_in_one_call()
    {
        var events = await StartAsync("Dale", "Esgaroth", "Erebor");
        var head = events[^1].Sequence;

        var ranges = Enumerable.Range(0, 40_000)
            .Select(i => ((string?)null, i % 3 == 0 ? 0L : events[i % 3 - 1].Sequence, head))
            .ToList();

        var counts = await _store.Database.CountEventsInRangesAsync(ranges, Token);

        counts.Count.ShouldBe(ranges.Count);
        for (var i = 0; i < counts.Count; i++)
        {
            counts[i].After.ShouldBe(ranges[i].Item2);
            counts[i].Count.ShouldBe(i % 3 == 0 ? 3 : i % 3 == 1 ? 2 : 1);
        }
    }
}
