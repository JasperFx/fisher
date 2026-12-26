using System.Data;
using JasperFx;
using JasperFx.Events.Projections;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Events;

public record ProbeBumped;

public partial class ProbeTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(ProbeBumped _) => Count++;
}

/// <summary>
///     marten#6411 parity: with <c>UseIdentityMapForAggregates = false</c>, a session enlisted in the caller's
///     transaction (<c>SessionOptions.ForTransaction</c>) that saves the same inline-snapshotted stream twice before the
///     caller commits. Marten loaded the second save's baseline snapshot on a separate connection, which could not see
///     the first save's uncommitted snapshot, so the stored aggregate came out one event short of the stream.
/// </summary>
public class inline_snapshot_across_saves_in_a_caller_transaction : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("inline-caller-tx");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_second_save_folds_onto_the_first_saves_snapshot(bool identityMapForAggregates)
    {
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.EventGraph.UseIdentityMapForAggregates = identityMapForAggregates;
            options.Projections.Snapshot<ProbeTally>(SnapshotLifecycle.Inline);
        });
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var id = Guid.NewGuid();
        await using (var seed = store.LightweightSession())
        {
            seed.Events.StartStream<ProbeTally>(id, new ProbeBumped());
            await seed.SaveChangesAsync(Token);
        }

        await using (var connection = new SqliteConnection(_database.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, Token);

            var options = SessionOptions.ForTransaction(transaction);
            options.Tracking = DocumentTracking.IdentityOnly;
            await using (var session = store.OpenSession(options))
            {
                (await session.LoadAsync<ProbeTally>(id, Token)).ShouldNotBeNull().Count.ShouldBe(1);

                session.Events.Append(id, 2, new ProbeBumped());
                await session.SaveChangesAsync(Token);

                session.Events.Append(id, 3, new ProbeBumped());
                await session.SaveChangesAsync(Token);
            }

            await transaction.CommitAsync(Token);
        }

        await using var verify = store.QuerySession();
        (await verify.Events.AggregateStreamAsync<ProbeTally>(id, token: Token)).ShouldNotBeNull().Count.ShouldBe(3);
        (await verify.LoadAsync<ProbeTally>(id, Token)).ShouldNotBeNull().Count.ShouldBe(3);
    }
}
