using System.Data;
using JasperFx;
using Microsoft.Data.Sqlite;
using Polly;
using Polly.Retry;

namespace Fisher.Tests.Configuration;

public class RetriedNet
{
    public Guid Id { get; set; }
    public string Mesh { get; set; } = string.Empty;
}

/// <summary>
///     marten#6360 parity: Marten replayed a failed write inside a transaction the caller owns
///     (<c>SessionOptions.ForTransaction</c>), where no replay can succeed, and the caller got a less useful exception
///     than the original after three back-offs. Fisher's enlisted session runs no resilience pipeline at all (see
///     <c>SessionOptions.ForTransaction</c>): the write is attempted once and the original failure surfaces.
/// </summary>
/// <remarks>
///     The pipeline here retries <em>every</em> exception, so a write that reached it would be replayed; the
///     non-enlisted fact shows it is, which is what makes the enlisted fact's zero mean something.
/// </remarks>
public class enlisted_session_write_retries : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("enlisted-retries");
    private DocumentStore _store = null!;
    private int _retries;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<RetriedNet>();
            options.ConfigurePolly(builder => builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(),
                MaxRetryAttempts = 2,
                Delay = TimeSpan.Zero,
                OnRetry = _ =>
                {
                    Interlocked.Increment(ref _retries);
                    return ValueTask.CompletedTask;
                }
            }));
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<Guid> PersistAsync()
    {
        var id = Guid.NewGuid();
        await using var session = _store.LightweightSession();
        session.Store(new RetriedNet { Id = id, Mesh = "fine" });
        await session.SaveChangesAsync(Token);
        return id;
    }

    [Fact]
    public async Task a_failed_write_outside_a_caller_transaction_goes_through_the_pipeline()
    {
        var id = await PersistAsync();
        _retries = 0;

        await using var session = _store.LightweightSession();
        session.Insert(new RetriedNet { Id = id, Mesh = "again" });

        await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        _retries.ShouldBe(2);
    }

    [Fact]
    public async Task a_failed_write_in_a_caller_transaction_is_attempted_once_and_surfaces_as_itself()
    {
        var id = await PersistAsync();
        _retries = 0;

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, Token);

        await using (var session = _store.OpenSession(SessionOptions.ForTransaction(transaction)))
        {
            session.Insert(new RetriedNet { Id = id, Mesh = "again" });
            await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        }

        _retries.ShouldBe(0);
        await transaction.RollbackAsync(Token);
    }
}
