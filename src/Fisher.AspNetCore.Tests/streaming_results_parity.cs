using System.Reflection;
using Fisher;
using Fisher.AspNetCore;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;

namespace Fisher.AspNetCore.Tests;

/// <summary>
///     fisher#769: content type, OpenAPI and constructor parity with Marten's streaming results.
/// </summary>
public class streaming_results_parity : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("aspnet-parity");
    private DocumentStore _store = null!;

    private CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private static DefaultHttpContext NewContext() => new() { Response = { Body = new MemoryStream() } };

    private async Task<Guid> SailAsync()
    {
        var streamId = Guid.NewGuid();

        await using var session = _store.LightweightSession();
        session.Events.StartStream<Voyage>(streamId, new LegSailed(12));
        await session.SaveChangesAsync(Token);

        return streamId;
    }

    /// <summary>
    ///     ASP.NET's default for a serialized body is <c>application/json; charset=utf-8</c>; every other Fisher result,
    ///     and Marten's, sends <c>application/json</c>.
    /// </summary>
    [Fact]
    public async Task the_event_stream_results_send_application_json_by_default()
    {
        var streamId = await SailAsync();
        await using var session = _store.QuerySession();

        var state = NewContext();
        await new StreamEventState(session, streamId).ExecuteAsync(state);
        state.Response.ContentType.ShouldBe("application/json");

        var events = NewContext();
        await new StreamEvents(session, streamId).ExecuteAsync(events);
        events.Response.ContentType.ShouldBe("application/json");

        var aggregate = NewContext();
        await new StreamAggregate<Voyage>(session, streamId).ExecuteAsync(aggregate);
        aggregate.Response.ContentType.ShouldBe("application/json");
    }

    [Fact]
    public async Task the_event_stream_results_honour_a_content_type()
    {
        var streamId = await SailAsync();
        await using var session = _store.QuerySession();
        const string vendor = "application/vnd.fisher+json";

        var state = NewContext();
        await new StreamEventState(session, streamId) { ContentType = vendor }.ExecuteAsync(state);
        state.Response.ContentType.ShouldBe(vendor);

        var events = NewContext();
        await new StreamEvents(session, streamId) { ContentType = vendor }.ExecuteAsync(events);
        events.Response.ContentType.ShouldBe(vendor);

        var aggregate = NewContext();
        await new StreamAggregate<Voyage>(session, streamId) { ContentType = vendor }.ExecuteAsync(aggregate);
        aggregate.Response.ContentType.ShouldBe(vendor);
    }

    [Fact]
    public void stream_paged_advertises_the_paged_envelope()
        => OkTypeOf<StreamPaged<Voyage>>().ShouldBe(typeof(PagedResult<Voyage>));

    /// <summary>It used to advertise <c>object</c>.</summary>
    [Fact]
    public void stream_paged_by_cursor_advertises_the_cursor_envelope()
        => OkTypeOf<StreamPagedByCursor<Voyage>>().ShouldBe(typeof(CursorPagedResult<Voyage>));

    /// <summary>
    ///     jasperfx#1535: the shared <c>JasperFx.Events.AspNetCore</c> record, not Fisher's obsolete copy. The OpenAPI
    ///     schema name stays <c>StreamStateResponse</c>.
    /// </summary>
    [Fact]
    public void stream_event_state_advertises_the_shared_response_type()
        => OkTypeOf<StreamEventState>().ShouldBe(typeof(JasperFx.Events.AspNetCore.StreamStateResponse));

    /// <inheritdoc cref="stream_event_state_advertises_the_shared_response_type" />
    [Fact]
    public void stream_events_advertises_the_shared_response_type()
        => OkTypeOf<StreamEvents>().ShouldBe(typeof(JasperFx.Events.AspNetCore.EventResponse[]));

    private static Type? OkTypeOf<TResult>() where TResult : IEndpointMetadataProvider
    {
        var builder = new RouteEndpointBuilder(_ => Task.CompletedTask, Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse("/"), 0);
        TResult.PopulateMetadata(typeof(streaming_results_parity).GetMethod(nameof(OkTypeOf),
            BindingFlags.NonPublic | BindingFlags.Static)!, builder);

        return builder.Metadata.OfType<IProducesResponseTypeMetadata>()
            .Single(x => x.StatusCode == StatusCodes.Status200OK).Type;
    }
}
