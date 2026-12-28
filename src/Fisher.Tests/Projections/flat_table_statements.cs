using System.Data.Common;
using Fisher.Internal;
using Fisher.Projections.Flattened;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Weasel.Core;
using Weasel.Sqlite;

namespace Fisher.Tests.Projections;

/// <summary>
///     The exact SQL and the bound values of every flat-table mapping kind, so a change to how the statement is
///     built (fisher#811 item 3, onto <c>Weasel.Storage.Flattened</c>) is seen to change nothing a database receives.
/// </summary>
/// <remarks>
///     <c>FlatTableProjectionCompliance</c> covers the behaviour cross-store; this pins Fisher's SQLite rendering of
///     it: an <c>insert … on conflict do update</c> whose update branch names the existing value with the bare column
///     (quoted only where SQLite needs it), the key as <c>@p0</c>, the mapped members as <c>@p1..@pN</c> in declaration order, a configured string
///     with its quote doubled, and each value in the form the rest of Fisher stores it (a Guid as lowercase
///     canonical text, a bool as 0/1, an enum as its number, a timestamp as ISO-8601 text).
/// </remarks>
public class flat_table_statements : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("flat-table-statements");
    private readonly LedgerFlatProjection _projection = new();
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Projections.Add(_projection, ProjectionLifecycle.Inline);
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private async Task<DbCommand> CommandForAsync(object data, Guid streamId)
    {
        await using var session = (FisherSession)_store.LightweightSession();

        var typed = (IEvent)Activator.CreateInstance(typeof(Event<>).MakeGenericType(data.GetType()), data)!;
        typed.StreamId = streamId;
        typed.StreamKey = streamId.ToString();

        await _projection.ApplyAsync(session, [typed], Token);

        var operation = session.PendingOperations.OfType<FlatTableSqlOperation>().Single();
        var builder = new CommandBuilder();
        operation.ConfigureCommand(builder, session);
        return builder.Compile();
    }

    private static object?[] ValuesOf(DbCommand command)
        => command.Parameters.Cast<DbParameter>().OrderBy(x => x.ParameterName).Select(x => x.Value).ToArray();

    [Fact]
    public async Task member_maps_and_configured_values()
    {
        var streamId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 27, 9, 30, 0, TimeSpan.FromHours(-6));

        var command = await CommandForAsync(new LedgerOpened(owner, "Main", true, LedgerShade.Deep, at), streamId);

        command.CommandText.Trim().ShouldBe("""
            insert into ledger_rows (id, owner, title, active, shade, at, note, version)
            values (@p0, @p1, @p2, @p3, @p4, @p5, 'it''s', 3)
            on conflict (id) do update set owner = @p1, title = @p2, active = @p3, shade = @p4, at = @p5, note = 'it''s', version = 3;
            """);

        var values = ValuesOf(command);
        values[0].ShouldBe(streamId.ToString());
        values[1].ShouldBe(owner.ToString());
        values[2].ShouldBe("Main");
        values[3].ShouldBe(1);
        values[4].ShouldBe(1L);
        values[5].ShouldBe(Fisher.Storage.SqliteTimestamp.ToDatabaseValue(at));
    }

    [Fact]
    public async Task increments_by_a_member_and_by_one()
    {
        var command = await CommandForAsync(new LedgerCharged(25), Guid.NewGuid());

        command.CommandText.Trim().ShouldBe("""
            insert into ledger_rows (id, balance, charges)
            values (@p0, @p1, 1)
            on conflict (id) do update set balance = balance + @p1, charges = charges + 1;
            """);

        ValuesOf(command)[1].ShouldBe(25);
    }

    [Fact]
    public async Task decrements_by_a_member_and_by_one()
    {
        var command = await CommandForAsync(new LedgerRefunded(5), Guid.NewGuid());

        command.CommandText.Trim().ShouldBe("""
            insert into ledger_rows (id, balance, charges)
            values (@p0, -@p1, 0)
            on conflict (id) do update set balance = balance - @p1, charges = charges - 1;
            """);

        ValuesOf(command)[1].ShouldBe(5);
    }

    [Fact]
    public async Task a_delete_keyed_on_an_event_member()
    {
        var owner = Guid.NewGuid();
        var command = await CommandForAsync(new LedgerClosed(owner), Guid.NewGuid());

        command.CommandText.Trim().ShouldBe("delete from ledger_rows where id = @p0;");
        ValuesOf(command).ShouldBe([owner.ToString()]);
    }

    [Fact]
    public async Task the_columns_take_fishers_sqlite_types()
    {
        var columns = _projection.Table.Columns.ToDictionary(x => x.Name, x => x.Type);

        columns["owner"].ShouldBe("TEXT");
        columns["title"].ShouldBe("TEXT");
        columns["active"].ShouldBe("INTEGER");
        columns["shade"].ShouldBe("INTEGER");
        columns["at"].ShouldBe("TEXT");
        columns["note"].ShouldBe("TEXT");
        columns["version"].ShouldBe("INTEGER");
        columns["balance"].ShouldBe("INTEGER");
        columns["charges"].ShouldBe("INTEGER");
    }
}

public enum LedgerShade
{
    Pale,
    Deep
}

public record LedgerOpened(Guid Owner, string Name, bool Active, LedgerShade Shade, DateTimeOffset At);

public record LedgerCharged(int Amount);

public record LedgerRefunded(int Amount);

public record LedgerClosed(Guid Owner);

public class LedgerFlatProjection : FlatTableProjection
{
    public LedgerFlatProjection() : base("ledger_rows")
    {
        Table.AddColumn("id", "TEXT").NotNull().AsPrimaryKey();

        Project<LedgerOpened>(map =>
        {
            map.Map(x => x.Owner);
            map.Map(x => x.Name, "title");
            map.Map(x => x.Active);
            map.Map(x => x.Shade);
            map.Map(x => x.At);
            map.SetValue("note", "it's");
            map.SetValue("version", 3);
        });

        Project<LedgerCharged>(map =>
        {
            map.Increment(x => x.Amount, "balance");
            map.Increment("charges");
        });

        Project<LedgerRefunded>(map =>
        {
            map.Decrement(x => x.Amount, "balance");
            map.Decrement("charges");
        });

        Delete<LedgerClosed>(x => x.Owner);
    }
}
