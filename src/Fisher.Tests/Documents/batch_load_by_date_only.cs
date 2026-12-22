using JasperFx;

namespace Fisher.Tests.Documents;

public class DailyTally
{
    public DateOnly Id { get; set; }
    public int Count { get; set; }
}

public readonly record struct TallyDay(DateOnly Value);

public class WrappedDailyTally
{
    public TallyDay Id { get; set; }
    public int Count { get; set; }
}

/// <summary>
///     fisher#787 (polecat#1247, wolverine#6747): a document keyed by a <see cref="DateOnly" />, raw or wrapped, joins a
///     batched query through <c>IBatchedQuery.Load&lt;T&gt;(DateOnly)</c> rather than being loaded on its own.
/// </summary>
public class batch_load_by_date_only : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("batch-dateonly");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<DailyTally>();
            options.Schema.For<WrappedDailyTally>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task a_raw_date_only_id_loads_in_a_batch()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Store(new DailyTally { Id = new DateOnly(2026, 12, 21), Count = 3 });
            session.Store(new DailyTally { Id = new DateOnly(2026, 12, 22), Count = 5 });
            await session.SaveChangesAsync(Token);
        }

        #region sample_batch_load_by_date_only
        await using var query = _store.QuerySession();
        var batch = query.CreateBatchQuery();

        var tally = batch.Load<DailyTally>(new DateOnly(2026, 12, 21));
        var missing = batch.Load<DailyTally>(new DateOnly(2026, 1, 1));

        await batch.Execute(Token);
        #endregion

        (await tally).ShouldNotBeNull().Count.ShouldBe(3);
        (await missing).ShouldBeNull();
    }

    [Fact]
    public async Task a_wrapped_date_only_id_loads_in_a_batch_by_its_date()
    {
        var day = new DateOnly(2026, 12, 22);

        await using (var session = _store.LightweightSession())
        {
            session.Store(new WrappedDailyTally { Id = new TallyDay(day), Count = 7 });
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        var batch = query.CreateBatchQuery();

        var tally = batch.Load<WrappedDailyTally>(day);

        await batch.Execute(Token);

        var loaded = (await tally).ShouldNotBeNull();
        loaded.Id.ShouldBe(new TallyDay(day));
        loaded.Count.ShouldBe(7);
    }
}
