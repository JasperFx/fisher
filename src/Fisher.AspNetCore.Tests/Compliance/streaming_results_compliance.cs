using Fisher.AspNetCore;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests.DotNet;
using Microsoft.AspNetCore.Http;

namespace Fisher.AspNetCore.Tests.Compliance;

/// <summary>
///     fisher#790: Fisher's side of the shared ASP.NET Core streaming results suite (jasperfx#1475), over
///     <c>Fisher.AspNetCore</c>'s own <c>StreamOne</c>, <c>StreamMany</c>, <c>StreamPaged</c>,
///     <c>StreamPagedByCursor</c>, <c>StreamAggregate</c>, <c>StreamEvents</c> and <c>StreamEventState</c>.
/// </summary>
/// <remarks>
///     One throwaway SQLite file per fixture rather than a static store: a file costs nothing to create, and xUnit
///     builds a fixture per fact.
/// </remarks>
public class FisherStreamingResultsFixture : StreamingResultsComplianceFixture<IQuerySession>
{
    private TemporaryDatabase? _database;
    private DocumentStore? _store;

    private DocumentStore Store => _store ?? throw new InvalidOperationException("Not initialized");

    public override async ValueTask InitializeAsync()
    {
        _database = TemporaryDatabase.Create("aspnet-streaming-compliance");

        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.StreamIdentity = StreamIdentity.AsGuid;

            options.Schema.For<ComplianceStreamedIssue>();

            // A numeric revision mapped onto the int member, which is what gives StreamOne its ETag
            var revisioned = options.Schema.MappingFor(typeof(ComplianceRevisionedIssue));
            revisioned.UseNumericRevisions = true;
            revisioned.Metadata.Revision.MapTo(typeof(ComplianceRevisionedIssue)
                .GetProperty(nameof(ComplianceRevisionedIssue.Version))!);

            options.Events.AddEventType<ComplianceVoyageStarted>();
            options.Events.AddEventType<ComplianceLegSailed>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Cancellation);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_store is not null)
        {
            await _store.DisposeAsync();
        }

        _database?.Dispose();
    }

    public override async Task ResetAsync()
    {
        await Store.Advanced.Clean.DeleteAllDocumentsAsync(Cancellation);
        await Store.Advanced.Clean.DeleteAllEventDataAsync(Cancellation);
    }

    public override async Task StoreAsync(params object[] documents)
    {
        await using var session = Store.LightweightSession();
        // Explicit on Fisher's session: the shared write contract's member
        ((JasperFx.Events.Documents.IDocumentWriteOperations)session).StoreObjects(documents);
        await session.SaveChangesAsync(Cancellation);
    }

    public override async Task StartStreamAsync(Guid streamId, params object[] events)
    {
        await using var session = Store.LightweightSession();
        session.Events.StartStream(streamId, events);
        await session.SaveChangesAsync(Cancellation);
    }

    public override async Task AppendAsync(Guid streamId, params object[] events)
    {
        await using var session = Store.LightweightSession();
        session.Events.Append(streamId, events);
        await session.SaveChangesAsync(Cancellation);
    }

    public override IQuerySession OpenQuerySession() => Store.QuerySession();

    public override IQuerySession OpenTrackingSession() => Store.IdentitySession();

    public override IQueryable<T> Query<T>(IQuerySession session) => session.Query<T>();

    public override string ContinuationHeader => Fisher.AspNetCore.StreamPagedByCursor<object>.ContinuationHeader;

    public override IResult StreamOne<T>(IQueryable<T> queryable, bool emitETag = true)
        => new StreamOne<T>(queryable) { EmitETag = emitETag };

    public override IResult StreamMany<T>(IQueryable<T> queryable) => new StreamMany<T>(queryable);

    public override IResult StreamPaged<T>(IQueryable<T> queryable, int pageNumber, int pageSize)
        => new StreamPaged<T>(queryable, pageNumber, pageSize);

    public override IResult StreamPagedByCursor<T>(IQueryable<T> queryable, string? cursor, int pageSize)
        => new StreamPagedByCursor<T>(queryable, cursor, pageSize);

    public override IResult StreamAggregate<T>(IQuerySession session, Guid streamId)
        => new StreamAggregate<T>(session, streamId);

    public override IResult StreamEvents(IQuerySession session, Guid streamId) => new StreamEvents(session, streamId);

    public override IResult StreamEventState(IQuerySession session, Guid streamId)
        => new StreamEventState(session, streamId);
}

public class streaming_results_compliance : StreamingResultsCompliance<FisherStreamingResultsFixture, IQuerySession>;
