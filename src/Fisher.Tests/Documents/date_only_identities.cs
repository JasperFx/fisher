using JasperFx;
using Fisher.Linq;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Documents;

#region sample_documents_date_only_id
// One document per day, keyed by the day itself: a TEXT id column holding yyyy-MM-dd
public class DailyRate
{
    public DateOnly Id { get; set; }
    public decimal Rate { get; set; }
}
#endregion

/// <summary>
///     fisher#779, Fisher's own paths beside <c>DateOnlyIdDocumentCompliance</c>: a DateOnly id is TEXT holding
///     <c>yyyy-MM-dd</c>, loaded many at a time through the <c>json_each</c> id array, matched by <c>Contains</c>, and
///     keyed by that text in the column.
/// </summary>
public class date_only_identities : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("date-only-identities");
    private DocumentStore _store = null!;

    private static readonly DateOnly Monday = new(2026, 12, 21);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
        });

        await using var session = _store.LightweightSession();
        for (var i = 0; i < 5; i++)
        {
            session.Store(new DailyRate { Id = Monday.AddDays(i), Rate = 100 + i });
        }

        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task the_id_column_is_text_in_date_order()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select id from {_store.Options.Schema.MappingFor(typeof(DailyRate)).QuotedTableName} order by id limit 1";

        (await command.ExecuteScalarAsync(Token)).ShouldBe("2026-12-21");
    }

    [Fact]
    public async Task load_many_by_days()
    {
        await using var query = _store.QuerySession();

        var rates = await query.LoadManyAsync<DailyRate, DateOnly>([Monday, Monday.AddDays(2), Monday.AddDays(9)],
            Token);

        rates.Select(x => x.Rate).Order().ShouldBe([100m, 102m]);
    }

    [Fact]
    public async Task contains_over_days()
    {
        await using var query = _store.QuerySession();
        var days = new[] { Monday.AddDays(1), Monday.AddDays(3) };

        (await query.Query<DailyRate>().Where(x => days.Contains(x.Id)).OrderBy(x => x.Id).ToListAsync(Token))
            .Select(x => x.Rate).ShouldBe([101m, 103m]);
    }
}
