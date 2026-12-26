using System.Globalization;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events;

public record CultureNumberTag(int Value);

public record CultureAccountTag(long Value);

public record CultureLedgerEntry(string Name);

[BoundaryAggregate]
public class CultureLedger
{
    public List<string> Names { get; } = [];

    public void Apply(CultureLedgerEntry e) => Names.Add(e.Name);
}

/// <summary>
///     marten#6342 parity: Marten turned numeric DCB tag values into text with the current culture on some write paths,
///     so under a culture that writes a non-ASCII minus a negative tag failed to append, and the stored text disagreed
///     with the invariant key its tag version rows were kept under. Fisher binds numeric tags natively, and its
///     <c>fi_dcb_tag_version</c> keys are text written from SQL (<c>cast(value as text)</c>) and read from .NET
///     (<c>TagValueCodec.Format</c>), so this checks the two still agree under those cultures.
/// </summary>
public class numeric_tags_under_other_cultures
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("sv-SE")]
    [InlineData("fa-IR")]
    [InlineData("ar-SA")]
    public async Task negative_numeric_tags_round_trip_under_the_culture(string cultureName)
    {
        using var database = TemporaryDatabase.Create("numeric-tags-culture");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.AddEventType<CultureLedgerEntry>();
            options.Events.RegisterTagType<CultureNumberTag>("culture_number");
            options.Events.RegisterTagType<CultureAccountTag>("culture_account");
        });

        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            // The culture really does write a negative number some other way than "-42"
            (-42).ToString().ShouldNotBe("-42");

            var number = new CultureNumberTag(-42);
            var account = new CultureAccountTag(-7_000_000_000L);
            var streamId = Guid.NewGuid();

            await using (var session = store.LightweightSession())
            {
                var tagged = session.Events.BuildEvent(new CultureLedgerEntry("Ann"));
                tagged.WithTag(number, account);
                session.Events.StartStream(streamId, tagged);
                await session.SaveChangesAsync(Token);
            }

            await using (var query = store.QuerySession())
            {
                (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(number), Token)).Count.ShouldBe(1);
                (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(account), Token)).Count.ShouldBe(1);
            }

            // A boundary on the tag sees a concurrent append to it
            await using (var first = store.LightweightSession())
            {
                var boundary = await first.Events.FetchForWritingByTags<CultureLedger>(
                    new EventTagQuery().Or(number), Token);
                boundary.Aggregate.ShouldNotBeNull().Names.ShouldBe(["Ann"]);

                await using (var second = store.LightweightSession())
                {
                    var competing = second.Events.BuildEvent(new CultureLedgerEntry("Bob"));
                    competing.WithTag(number);
                    second.Events.StartStream(Guid.NewGuid(), competing);
                    await second.SaveChangesAsync(Token);
                }

                var late = first.Events.BuildEvent(new CultureLedgerEntry("Cid"));
                late.WithTag(number);
                boundary.AppendOne(late);
                await Should.ThrowAsync<DcbConcurrencyException>(() => first.SaveChangesAsync(Token));
            }

            // A tombstone moves the version of the tags it erases, so a boundary that read them is refused: the
            // version row .NET reads under the invariant key is the one SQL wrote
            await using (var first = store.LightweightSession())
            {
                var boundary = await first.Events.FetchForWritingByTags<CultureLedger>(
                    new EventTagQuery().Or(account), Token);

                await using (var second = store.LightweightSession())
                {
                    second.Events.TombstoneStream(streamId);
                    await second.SaveChangesAsync(Token);
                }

                var late = first.Events.BuildEvent(new CultureLedgerEntry("Dee"));
                late.WithTag(account);
                boundary.AppendOne(late);
                await Should.ThrowAsync<DcbConcurrencyException>(() => first.SaveChangesAsync(Token));
            }

            await using (var connection = await store.Database.OpenConnectionAsync(Token))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "select count(*) from fi_dcb_tag_version where tag_value in ('-42', '-7000000000')";
                ((long)(await command.ExecuteScalarAsync(Token))!).ShouldBeGreaterThan(0);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }
}
