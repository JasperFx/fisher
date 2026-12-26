using Fisher.Projections.Flattened;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Events;

/// <summary>
///     fisher#811, the port of marten#6475 (marten#6471): a bare <see cref="Fisher.Projections.IProjection" /> says
///     what it writes by implementing <see cref="IPublishesTypes" /> or <see cref="IPublishesTables" />, and a
///     composite rebuild has to tear that down.
/// </summary>
/// <remarks>
///     <para>
///         Fisher's own <c>CompositeIProjectionSource</c> was lifted into JasperFx as
///         <c>CompositeProjectionSource&lt;TOperations, TQuerySession&gt;</c> (jasperfx#750) and then grew two calls the
///         copy never got: <c>Options.DeleteTablesPublishedBy</c> and <c>Options.DeleteTypesPublishedBy</c>
///         (wolverine#6713). So the declaration was honoured for a bare projection registered on its own, through
///         <c>ProjectionWrapper</c>, and ignored for one inside a composite. The rebuild deleted the member's
///         progression row and replayed from zero onto the previous run's rows, which double counts anything that
///         accumulates.
///     </para>
///     <para>
///         <b>The table half had a second hole, in Fisher's teardown.</b> A wrapper is not the projection it wraps,
///         so it records an <see cref="IPublishesTables" /> declaration as <c>DeleteTableData</c> clean-ups on its
///         options. Fisher's teardown only asked the source itself whether it was a (Fisher-internal)
///         <c>IPublishesTables</c>, and never looked at a composite's members at all, so a flat table inside a
///         composite and a wrapped table publisher were both replayed onto.
///     </para>
///     <para>
///         Every count here starts from two events, rebuilds, and must still be two. A teardown that did nothing
///         reads four.
///     </para>
/// </remarks>
public class composite_bare_projection_published_types
{
    private const string CompositeName = "Published811";
    private const string RawTable = "bare_tally_811";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DocumentStore BuildStore(TemporaryDatabase database, Action<StoreOptions> configure)
    {
        return DocumentStore.For(o =>
        {
            o.ConnectionString = database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            configure(o);
        });
    }

    private static async Task<Guid> SeedAndRunAsync(DocumentStore store)
    {
        Guid streamId;
        await using (var session = store.LightweightSession())
        {
            streamId = session.Events.StartStream(new Published811Happened(), new Published811Happened()).Id;
            await session.SaveChangesAsync(Token);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(DaemonWait.Timeout);
        await daemon.StopAllAsync();

        return streamId;
    }

    private static async Task RebuildAsync(DocumentStore store, string projectionName)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync(projectionName, DaemonWait.Timeout, Token);
        await daemon.StopAllAsync();
    }

    private static async Task<int> CountAsync(DocumentStore store, Guid id)
    {
        await using var query = store.QuerySession();
        var document = await query.LoadAsync<Published811Count>(id, Token);
        return document.ShouldNotBeNull().Count;
    }

    [Fact]
    public void the_member_reports_what_it_publishes()
    {
        using var database = TemporaryDatabase.Create("composite-published-types");
        using var store = BuildStore(database,
            o => o.Projections.CompositeProjectionFor(CompositeName,
                composite => composite.Add(new Published811Projection())));

        var member = store.Options.Projections.All.OfType<Fisher.Projections.FisherCompositeProjection>()
            .Single(x => x.Name == CompositeName).AllProjections().Single();

        member.Options.CleanUps.OfType<DeleteDocuments>().Select(x => x.DocumentType)
            .ShouldBe([typeof(Published811Count)]);
        member.PublishedTypes().ShouldContain(typeof(Published811Count));
    }

    [Fact]
    public async Task a_rebuild_does_not_count_the_events_twice()
    {
        using var database = TemporaryDatabase.Create("composite-published-types");
        await using var store = BuildStore(database,
            o => o.Projections.CompositeProjectionFor(CompositeName,
                composite => composite.Add(new Published811Projection())));
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var streamId = await SeedAndRunAsync(store);
        (await CountAsync(store, streamId)).ShouldBe(2);

        await RebuildAsync(store, CompositeName);

        (await CountAsync(store, streamId)).ShouldBe(2);
    }

    /// <summary>
    ///     The rebuild an operator runs from the command line happens in a process that never wrote the document,
    ///     so the document type has no mapping yet unless registration made one.
    /// </summary>
    [Fact]
    public async Task a_rebuild_from_a_fresh_store_does_not_count_the_events_twice()
    {
        using var database = TemporaryDatabase.Create("composite-published-types");

        Action<StoreOptions> configure = o => o.Projections.CompositeProjectionFor(CompositeName,
            composite => composite.Add(new Published811Projection()));

        Guid streamId;
        await using (var first = BuildStore(database, configure))
        {
            await first.ApplyAllConfiguredChangesToDatabaseAsync(Token);
            streamId = await SeedAndRunAsync(first);
        }

        await using var second = BuildStore(database, configure);
        await RebuildAsync(second, CompositeName);

        (await CountAsync(second, streamId)).ShouldBe(2);
    }

    [Fact]
    public async Task a_bare_table_publisher_in_a_composite_is_cleared_by_a_rebuild()
    {
        using var database = TemporaryDatabase.Create("composite-published-tables");
        await using var store = BuildStore(database,
            o => o.Projections.CompositeProjectionFor(CompositeName,
                composite => composite.Add(new TablePublishing811Projection())));
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        await CreateRawTableAsync(database);

        await SeedAndRunAsync(store);
        (await CountRawRowsAsync(database)).ShouldBe(2);

        await RebuildAsync(store, CompositeName);

        (await CountRawRowsAsync(database)).ShouldBe(2);
    }

    /// <summary>
    ///     The same declaration on a bare projection registered on its own, which JasperFx's
    ///     <c>ProjectionWrapper</c> records as a clean-up rather than by being the projection.
    /// </summary>
    [Fact]
    public async Task a_wrapped_table_publisher_is_cleared_by_a_rebuild()
    {
        using var database = TemporaryDatabase.Create("wrapped-published-tables");
        await using var store = BuildStore(database,
            o => o.Projections.Add(new TablePublishing811Projection(), ProjectionLifecycle.Async));
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        await CreateRawTableAsync(database);

        await SeedAndRunAsync(store);
        (await CountRawRowsAsync(database)).ShouldBe(2);

        await RebuildAsync(store, nameof(TablePublishing811Projection));

        (await CountRawRowsAsync(database)).ShouldBe(2);
    }

    /// <summary>
    ///     A teardown rule naming a table at registration. Fisher read only <c>DeleteViewTypeOnTeardown</c>, so this
    ///     one did nothing.
    /// </summary>
    [Fact]
    public async Task a_table_named_at_registration_is_cleared_by_a_rebuild()
    {
        using var database = TemporaryDatabase.Create("composite-declared-table");
        await using var store = BuildStore(database,
            o => o.Projections.CompositeProjectionFor(CompositeName,
                composite => composite.Add(new RawInserting811Projection(),
                    options => options.DeleteDataInTableOnTeardown(RawTable))));
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        await CreateRawTableAsync(database);

        await SeedAndRunAsync(store);
        (await CountRawRowsAsync(database)).ShouldBe(2);

        await RebuildAsync(store, CompositeName);

        (await CountRawRowsAsync(database)).ShouldBe(2);
    }

    [Fact]
    public async Task a_flat_table_in_a_composite_is_cleared_by_a_rebuild()
    {
        using var database = TemporaryDatabase.Create("composite-flat-table");
        await using var store = BuildStore(database,
            o => o.Projections.CompositeProjectionFor(CompositeName,
                composite => composite.Add(new Flat811Projection())));
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var streamId = await SeedAndRunAsync(store);
        (await ReadFlatCountAsync(database, streamId)).ShouldBe(2);

        await RebuildAsync(store, CompositeName);

        (await ReadFlatCountAsync(database, streamId)).ShouldBe(2);
    }

    [Fact]
    public void a_flat_table_projection_publishes_through_the_shared_interface()
    {
        // The shared wrappers and JasperFx's ProjectionTeardownPlan look for JasperFx's interface, so a flat
        // table declaring a private copy of it would be invisible to them.
        new Flat811Projection().ShouldBeAssignableTo<JasperFx.Events.Projections.IPublishesTables>();
    }

    private static async Task CreateRawTableAsync(TemporaryDatabase database)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"create table if not exists {RawTable} (stream_id text not null)";
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<long> CountRawRowsAsync(TemporaryDatabase database)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select count(*) from {RawTable}";
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    private static async Task<long> ReadFlatCountAsync(TemporaryDatabase database, Guid streamId)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select happened from {Flat811Projection.TableName} where id = @id";
        command.Parameters.AddWithValue("@id", streamId.ToString());
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    public record Published811Happened;

    public class Published811Count
    {
        public Guid Id { get; set; }
        public int Count { get; set; }
    }

    public class Published811Projection : Fisher.Projections.IProjection, IPublishesTypes
    {
        public IEnumerable<Type> PublishedTypes() => [typeof(Published811Count)];

        public async Task ApplyAsync(IDocumentSession operations, IReadOnlyList<IEvent> events,
            CancellationToken cancellation)
        {
            foreach (var stream in events.Where(x => x.Data is Published811Happened).GroupBy(x => x.StreamId))
            {
                var document = await operations.LoadAsync<Published811Count>(stream.Key, cancellation)
                               ?? new Published811Count { Id = stream.Key };

                document.Count += stream.Count();
                operations.Store(document);
            }
        }
    }

    public class TablePublishing811Projection : RawInserting811Projection, JasperFx.Events.Projections.IPublishesTables
    {
        public IEnumerable<string> PublishedTableNames() => [RawTable];
    }

    /// <summary>Writes a row per event to a table of its own, and declares nothing about it.</summary>
    public class RawInserting811Projection : Fisher.Projections.IProjection
    {
        public Task ApplyAsync(IDocumentSession operations, IReadOnlyList<IEvent> events,
            CancellationToken cancellation)
        {
            foreach (var e in events.Where(x => x.Data is Published811Happened))
            {
                operations.QueueSqlCommand($"insert into {RawTable} (stream_id) values (?)", e.StreamId.ToString());
            }

            return Task.CompletedTask;
        }
    }

    public class Flat811Projection : FlatTableProjection
    {
        public const string TableName = "flat_811";

        public Flat811Projection() : base(TableName)
        {
            Name = nameof(Flat811Projection);
            Table.AddColumn("id", "TEXT").NotNull().AsPrimaryKey();
            Project<Published811Happened>(map => map.Increment("happened"));
        }
    }
}
