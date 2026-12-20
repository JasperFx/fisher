using System.Globalization;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Events;

#region sample_dcb_date_only_tag
// A night as a DCB tag: TEXT holding yyyy-MM-dd in fi_event_tag_night
public record struct StayNight(DateOnly Value);

public record RoomBooked(string Room);
#endregion

/// <summary>
///     fisher#779 (jasperfx#1453): DateOnly DCB tag values, Fisher's own paths beside <c>DcbDateOnlyTagCompliance</c>.
///     A DateOnly tag is TEXT holding <c>TagValueCodec</c>'s invariant <c>yyyy-MM-dd</c>, whatever the culture, so it
///     sorts in date order and an <c>EventQuery.TagValues</c> string compares exactly.
/// </summary>
public class date_only_tags : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("date-only-tags");
    private DocumentStore _store = null!;

    private static readonly StayNight Night = new(new DateOnly(2026, 3, 1));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            #region sample_dcb_registering_a_date_only_tag
            o.Events.RegisterTagType<StayNight>("night");
            #endregion
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("th-TH");
        try
        {
            await using var session = _store.LightweightSession();
            var booked = session.Events.BuildEvent(new RoomBooked("101"));
            booked.WithTag(Night);
            session.Events.StartStream(Guid.NewGuid(), booked);
            await session.SaveChangesAsync(Token);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task the_tag_table_holds_the_invariant_text_whatever_the_culture_was()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText = "select value from fi_event_tag_night";

        (await command.ExecuteScalarAsync(Token)).ShouldBe("2026-03-01");
    }

    [Fact]
    public async Task a_lossy_tag_query_matches_the_canonical_text()
    {
        await using var session = _store.LightweightSession();

        (await session.Events.QueryEventsAsync(
                new EventQuery { TagValues = { ["night"] = "2026-03-01" }, PageSize = 100 }, Token))
            .TotalCount.ShouldBe(1);

        (await session.Events.QueryEventsAsync(
                new EventQuery { TagValues = { ["night"] = "2026-03-02" }, PageSize = 100 }, Token))
            .TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task has_tag_and_query_by_tags_find_the_event()
    {
        await using var session = _store.LightweightSession();

        (await session.Events.QueryByTagsAsync(new EventTagQuery().Or(Night), Token))
            .ShouldHaveSingleItem().Data.ShouldBeOfType<RoomBooked>();

        (await session.Events.QueryEventsAsync(e => e.HasTag(Night), Token)).ShouldHaveSingleItem();
        (await session.Events.QueryEventsAsync(e => e.HasTag(new StayNight(new DateOnly(2026, 3, 2))), Token))
            .ShouldBeEmpty();
    }
}
