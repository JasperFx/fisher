using System.Text;
using System.Text.Json;
using Fisher.Linq;
using JasperFx;
using Microsoft.AspNetCore.Http;
using Weasel.Core;

namespace Fisher.AspNetCore.Tests;

/// <summary>
///     fisher#777: every result writes its JSON with the store's serializer, so a client sees one casing
///     whichever result an endpoint returns. <c>StreamOne</c> and <c>StreamMany</c> always sent the stored
///     JSON; <c>StreamAggregate</c>, <c>StreamEventState</c> and <c>StreamEvents</c> used ASP.NET Core's
///     <c>JsonOptions</c>, which agree with the store only while both are camelCase.
/// </summary>
public abstract class stream_results_json_casing : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("aspnet-casing");
    private readonly Action<StoreOptions>? _configure;
    private readonly JsonNamingPolicy _expected;
    private DocumentStore _store = null!;

    protected stream_results_json_casing(Action<StoreOptions>? configure, JsonNamingPolicy expected)
    {
        _configure = configure;
        _expected = expected;
    }

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<CasingChart>();
            _configure?.Invoke(options);
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task stream_one_writes_the_store_casing()
    {
        var chart = await StoreChartAsync();

        await using var query = _store.LightweightSession();
        var body = await WriteAsync(query.Query<CasingChart>().Where(x => x.Id == chart.Id).StreamOne());

        ShouldHaveStoreCasing(body, nameof(CasingChart.ChartName), nameof(CasingChart.IsCurrent));
    }

    [Fact]
    public async Task stream_many_writes_the_store_casing()
    {
        await StoreChartAsync();

        await using var query = _store.LightweightSession();
        var body = await WriteAsync(query.Query<CasingChart>().StreamMany());

        ShouldHaveStoreCasing(body.EnumerateArray().Single(), nameof(CasingChart.ChartName),
            nameof(CasingChart.IsCurrent));
    }

    [Fact]
    public async Task stream_aggregate_writes_the_store_casing()
    {
        var streamId = await AppendAsync();

        await using var query = _store.LightweightSession();
        var body = await WriteAsync(query.StreamAggregate<CasingVoyage>(streamId));

        ShouldHaveStoreCasing(body, nameof(CasingVoyage.MilesSailed), nameof(CasingVoyage.LegCount));
        body.GetProperty(Name(nameof(CasingVoyage.MilesSailed))).GetInt32().ShouldBe(20);
    }

    /// <summary>
    ///     The point of the issue: a document read through <c>StreamOne</c> and an aggregate read through
    ///     <c>StreamAggregate</c> name their members the same way.
    /// </summary>
    [Fact]
    public async Task stream_aggregate_names_members_as_stream_one_does()
    {
        var chart = await StoreChartAsync();
        var streamId = await AppendAsync();

        await using var query = _store.LightweightSession();
        var one = await WriteAsync(query.Query<CasingChart>().Where(x => x.Id == chart.Id).StreamOne());
        var aggregate = await WriteAsync(query.StreamAggregate<CasingVoyage>(streamId));

        var idName = Name(nameof(CasingChart.Id));
        one.TryGetProperty(idName, out _).ShouldBeTrue();
        aggregate.TryGetProperty(idName, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task stream_events_writes_the_store_casing()
    {
        var streamId = await AppendAsync();

        await using var query = _store.LightweightSession();
        var body = await WriteAsync(query.StreamEvents(streamId));

        body.GetArrayLength().ShouldBe(2);
        foreach (var e in body.EnumerateArray())
        {
            ShouldHaveStoreCasing(e, nameof(EventResponse.StreamId), nameof(EventResponse.EventTypeName));

            // The event body goes through the same serializer.
            ShouldHaveStoreCasing(e.GetProperty(Name(nameof(EventResponse.Data))),
                nameof(CasingLegSailed.MilesSailed));
        }
    }

    [Fact]
    public async Task stream_event_state_writes_the_store_casing()
    {
        var streamId = await AppendAsync();

        await using var query = _store.LightweightSession();
        var body = await WriteAsync(query.StreamEventState(streamId));

        ShouldHaveStoreCasing(body, nameof(StreamStateResponse.AggregateTypeName),
            nameof(StreamStateResponse.LastTimestamp), nameof(StreamStateResponse.IsArchived));
    }

    private string Name(string member) => _expected.ConvertName(member);

    private void ShouldHaveStoreCasing(JsonElement json, params string[] members)
    {
        var names = json.EnumerateObject().Select(x => x.Name).ToArray();

        foreach (var member in members)
        {
            var expected = Name(member);
            names.ShouldContain(expected, $"expected '{expected}' in {json.GetRawText()}");

            if (expected != member)
            {
                names.ShouldNotContain(member, $"'{member}' is not the store's casing: {json.GetRawText()}");
            }
        }
    }

    private static async Task<JsonElement> WriteAsync(IResult result)
    {
        var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;

        await result.ExecuteAsync(context);

        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);

        using var document = JsonDocument.Parse(Encoding.UTF8.GetString(body.ToArray()));
        return document.RootElement.Clone();
    }

    private async Task<CasingChart> StoreChartAsync()
    {
        var chart = new CasingChart { Id = Guid.NewGuid(), ChartName = "Admiralty 1", IsCurrent = true };

        await using var session = _store.LightweightSession();
        session.Store(chart);
        await session.SaveChangesAsync(Token);

        return chart;
    }

    private async Task<Guid> AppendAsync()
    {
        var streamId = Guid.NewGuid();

        await using var session = _store.LightweightSession();
        session.Events.StartStream<CasingVoyage>(streamId, new CasingLegSailed(12), new CasingLegSailed(8));
        await session.SaveChangesAsync(Token);

        return streamId;
    }
}

/// <summary>The store's default serializer, which is camelCase.</summary>
public class stream_results_json_casing_with_the_default_casing() : stream_results_json_casing(null,
    JsonNamingPolicy.CamelCase);

/// <summary>
///     A store configured with snake_case, which ASP.NET Core's web defaults (camelCase) cannot produce, so
///     only the store's own serializer passes.
/// </summary>
public class stream_results_json_casing_with_a_configured_casing() : stream_results_json_casing(
    options => options.ConfigureSerialization(casing: Casing.SnakeCase), JsonNamingPolicy.SnakeCaseLower);

public class CasingChart
{
    public Guid Id { get; set; }
    public string ChartName { get; set; } = string.Empty;
    public bool IsCurrent { get; set; }
}

public record CasingLegSailed(int MilesSailed);

public class CasingVoyage
{
    public Guid Id { get; set; }
    public int MilesSailed { get; set; }
    public int LegCount { get; set; }

    public void Apply(CasingLegSailed leg)
    {
        MilesSailed += leg.MilesSailed;
        LegCount++;
    }
}
