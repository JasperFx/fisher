#if NET11_0_OR_GREATER
using JasperFx;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Documentation;

/*
 * The compiled source behind the "Union-typed events" section of docs/events/appending.md (fisher#752).
 *
 * See "Documentation samples" in CLAUDE.md. C# 15 unions exist on net11.0 only, so this file is too.
 * The behaviour is pinned by EventAppendCompliance's union facts (jasperfx#1529) and Unions/union_events.cs (fisher#466).
 */

#region sample_union_event_types
public record AccountOpened(string Owner);
public record AmountDeposited(decimal Amount);
public record AmountWithdrawn(decimal Amount, string Reason);

// One union over the movements an account can make
public union AccountMovement(AmountDeposited, AmountWithdrawn);
#endregion

#region sample_union_event_aggregate
public partial class CashAccount
{
    public Guid Id { get; set; }
    public string Owner { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public static CashAccount Create(AccountOpened opened) => new() { Owner = opened.Owner };

    // One Apply over the union. The source generator splits it into one Apply per case.
    public void Apply(AccountMovement movement)
    {
        Balance += movement switch
        {
            AmountDeposited d => d.Amount,
            AmountWithdrawn w => -w.Amount,
            _ => 0
        };
    }
}
#endregion

public class union_event_samples : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("union_event_samples");
    private DocumentStore _store = null!;

    private CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;

            #region sample_union_event_registration
            // Registers AmountDeposited and AmountWithdrawn, each under its own event type name.
            // The union itself is never an event type.
            options.Events.AddEventType<AccountMovement>();

            options.Projections.Snapshot<CashAccount>(SnapshotLifecycle.Inline);
            #endregion
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task appending_a_union_stores_its_active_case()
    {
        var accountId = Guid.NewGuid();

        #region sample_appending_union_events
        await using var session = _store.LightweightSession();

        AccountMovement deposit = new AmountDeposited(100m);
        AccountMovement withdrawal = new AmountWithdrawn(30m, "rent");

        session.Events.StartStream<CashAccount>(accountId, new AccountOpened("Ann"), deposit, withdrawal);
        await session.SaveChangesAsync();

        // Each one was stored as its active case, not as the union
        var events = await session.Events.FetchStreamAsync(accountId);
        // events[1].Data is AmountDeposited, events[2].Data is AmountWithdrawn

        // Query a case, not the union
        var rent = await session.Events.QueryEventDataAsync<AmountWithdrawn>(x => x.Reason == "rent");
        #endregion

        events.Select(x => x.Data.GetType())
            .ShouldBe([typeof(AccountOpened), typeof(AmountDeposited), typeof(AmountWithdrawn)]);
        rent.Count.ShouldBe(1);

        var account = await session.LoadAsync<CashAccount>(accountId, Token);
        account!.Balance.ShouldBe(70m);
    }
}
#endif
