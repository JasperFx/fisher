using System.Text;
using Fisher;
using Fisher.AspNetCore;
using Fisher.Linq;
using JasperFx;
using Microsoft.AspNetCore.Http;

namespace Fisher.AspNetCore.Tests;

/// <summary>
///     fisher#765: the HTTP read in docs/events/projections/multi-stream-projections.md's "A single global document",
///     streaming the one report's stored JSON. The report carries no version, so the ETag is turned off.
/// </summary>
public class global_document_streaming : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("aspnet-global-document");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<SalesReport>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    #region sample_streaming_global_document
    public static StreamOne<SalesReport> GetSalesReport(IQuerySession session) =>
        // The stored JSON goes straight to the response, with a 404 until the daemon has written the report.
        // The report carries no version, so there is no ETag to emit
        new(session.Query<SalesReport>().Where(x => x.Id == SalesReport.TheReport)) { EmitETag = false };
    #endregion

    [Fact]
    public async Task the_report_streams_once_it_exists_and_is_a_404_before()
    {
        await using (var query = _store.QuerySession())
        {
            var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
            await GetSalesReport(query).ExecuteAsync(context);
            context.Response.StatusCode.ShouldBe(StatusCodes.Status404NotFound);
        }

        var report = new SalesReport { TotalRevenue = 1100m };
        await using (var session = _store.LightweightSession())
        {
            session.Store(report);
            await session.SaveChangesAsync(Token);
        }

        await using (var query = _store.QuerySession())
        {
            var body = new MemoryStream();
            var context = new DefaultHttpContext { Response = { Body = body } };
            await GetSalesReport(query).ExecuteAsync(context);

            context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
            Encoding.UTF8.GetString(body.ToArray()).ShouldBe(_store.Options.Serializer.ToJson(report));
        }
    }

    // Stands in for the projected global document in the docs
    public class SalesReport
    {
        public const string TheReport = "sales";

        public string Id { get; set; } = TheReport;
        public decimal TotalRevenue { get; set; }
    }
}
