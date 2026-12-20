using System.Data.Common;
using JasperFx;
using JasperFx.Events.Projections;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Fisher.EntityFrameworkCore.Tests;

/// <summary>Counts the SELECTs a DbContext sends against the CountedTallies table.</summary>
public sealed class CountedTallyQueries : DbCommandInterceptor
{
    private int _count;

    public int Count => _count;

    public void Reset() => Interlocked.Exchange(ref _count, 0);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        countQuery(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        countQuery(command);
        return ValueTask.FromResult(result);
    }

    private void countQuery(DbCommand command)
    {
        var sql = command.CommandText.TrimStart();
        if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("CountedTallies", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _count);
        }
    }
}

public class CountedTallyContext : DbContext
{
    public CountedTallyContext(DbContextOptions<CountedTallyContext> options) : base(options)
    {
    }

    public DbSet<CountedTally> Tallies => Set<CountedTally>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<CountedTally>().ToTable("CountedTallies");
}

public class CountedTally
{
    public Guid Id { get; set; }
    public int Members { get; set; }
    public int MonstersSlain { get; set; }

    public void Apply(MemberJoined _) => Members++;

    public void Apply(MonsterSlain _) => MonstersSlain++;
}

/// <summary>
///     marten#6345 / #6346, Fisher 2.2. The EF Core projection storage loaded the existing aggregates of a page with one
///     <c>FindAsync</c> round trip per id, so rebuilds and wide inline batches were bound by round trips. It now loads
///     them with one query per thousand ids, after asking the change tracker.
/// </summary>
public class ef_core_batched_loads : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("ef-batched-loads");
    private readonly CountedTallyQueries _queries = new();
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;

            options.ProjectToEfCore<CountedTally, Guid, CountedTallyContext>("CountedTallies",
                () => new CountedTallyContext(new DbContextOptionsBuilder<CountedTallyContext>()
                    .UseSqlite(_database.ConnectionString)
                    .AddInterceptors(_queries)
                    .Options));
            options.Projections.Snapshot<CountedTally>(SnapshotLifecycle.Inline);
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "create table if not exists CountedTallies (Id text primary key, Members integer not null, "
            + "MonstersSlain integer not null)";
        await command.ExecuteNonQueryAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task loads_existing_aggregates_with_one_query_instead_of_one_per_stream()
    {
        var ids = await slayInEveryStreamAsync(20);

        _queries.Count.ShouldBe(1);
        (await slainCountAsync()).ShouldBe(ids.Length);
    }

    [Fact]
    public async Task loads_more_aggregates_than_one_chunk_with_one_query_per_chunk()
    {
        // The storage queries 1,000 ids at a time
        var ids = await slayInEveryStreamAsync(1001);

        _queries.Count.ShouldBe(2);
        (await slainCountAsync()).ShouldBe(ids.Length);
    }

    /// <summary>
    ///     Starts one stream per id, then appends to all of them in a single session, so the inline projection has to
    ///     load every existing aggregate at once. Only the second save is counted.
    /// </summary>
    private async Task<Guid[]> slayInEveryStreamAsync(int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();

        await using (var session = _store.LightweightSession())
        {
            foreach (var id in ids)
            {
                session.Events.StartStream<CountedTally>(id, new MemberJoined("Frodo"));
            }

            await session.SaveChangesAsync(Token);
        }

        _queries.Reset();

        await using (var session = _store.LightweightSession())
        {
            foreach (var id in ids)
            {
                session.Events.Append(id, new MonsterSlain("Orc"));
            }

            await session.SaveChangesAsync(Token);
        }

        return ids;
    }

    private async Task<int> slainCountAsync()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText = "select count(*) from CountedTallies where Members = 1 and MonstersSlain = 1";
        return Convert.ToInt32(await command.ExecuteScalarAsync(Token));
    }
}
