using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;

namespace Fisher.Tests.Documents;

public record ScopedBatchCourse(Guid Value);

public record ScopedBatchEnrolled(string Student);

public class ScopedBatchDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

[JasperFx.Events.Aggregation.BoundaryAggregate]
public class ScopedBatchRoster
{
    public List<string> Students { get; } = [];

    public void Apply(ScopedBatchEnrolled e) => Students.Add(e.Student);
}

/// <summary>
///     Parity with polecat#1290: a batch created from <c>session.ForTenant(t)</c> reads as <c>t</c>, the same as the
///     scope's direct reads, for documents, events, tags and a boundary's appends. Each fact reads through a batch of
///     the scope and, as the control, through a batch of the parent, on a session whose own tenant is the other one.
/// </summary>
public class batch_through_a_tenant_scope : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("batch-through-tenant-scope");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.TenancyStyle = TenancyStyle.Conjoined;
            options.Schema.For<ScopedBatchDoc>().MultiTenanted();
            options.Events.AddEventType<ScopedBatchEnrolled>();
            options.Events.RegisterTagType<ScopedBatchCourse>("scoped_batch_course");
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task a_batched_document_load_query_and_exists_read_as_the_scopes_tenant()
    {
        var id = Guid.NewGuid();
        await using (var writes = _store.LightweightSession())
        {
            writes.ForTenant("tenant-a").Store(new ScopedBatchDoc { Id = id, Name = "A" });
            writes.ForTenant("tenant-b").Store(new ScopedBatchDoc { Id = id, Name = "B" });
            await writes.SaveChangesAsync(Token);
        }

        await using var session = _store.LightweightSession("tenant-a");

        var theirs = session.ForTenant("tenant-b").CreateBatchQuery();
        var theirLoad = theirs.Load<ScopedBatchDoc>(id);
        var theirQuery = theirs.Query(q => q.Query<ScopedBatchDoc>().Where(x => x.Id == id));
        var theirExists = theirs.CheckExists<ScopedBatchDoc>(id);
        await theirs.Execute(Token);

        (await theirLoad).ShouldNotBeNull().Name.ShouldBe("B");
        (await theirQuery).ShouldHaveSingleItem().Name.ShouldBe("B");
        (await theirExists).ShouldBeTrue();

        // The control: the parent's own batch still reads the parent's tenant
        var mine = session.CreateBatchQuery();
        var myLoad = mine.Load<ScopedBatchDoc>(id);
        var myQuery = mine.Query(q => q.Query<ScopedBatchDoc>().Where(x => x.Id == id));
        await mine.Execute(Token);

        (await myLoad).ShouldNotBeNull().Name.ShouldBe("A");
        (await myQuery).ShouldHaveSingleItem().Name.ShouldBe("A");
    }

    [Fact]
    public async Task batched_tag_and_stream_reads_read_as_the_scopes_tenant()
    {
        var course = new ScopedBatchCourse(Guid.NewGuid());
        var theirStream = Guid.NewGuid();

        await using (var writes = _store.LightweightSession())
        {
            var a = writes.ForTenant("tenant-a");
            var ann = a.Events.BuildEvent(new ScopedBatchEnrolled("Ann"));
            ann.WithTag(course);
            a.Events.StartStream(Guid.NewGuid(), ann);

            var b = writes.ForTenant("tenant-b");
            var bob = b.Events.BuildEvent(new ScopedBatchEnrolled("Bob"));
            bob.WithTag(course);
            var cat = b.Events.BuildEvent(new ScopedBatchEnrolled("Cat"));
            cat.WithTag(course);
            b.Events.StartStream(theirStream, bob, cat);

            await writes.SaveChangesAsync(Token);
        }

        var query = new EventTagQuery().Or<ScopedBatchCourse>(course);

        await using var session = _store.LightweightSession("tenant-a");

        var theirs = session.ForTenant("tenant-b").CreateBatchQuery();
        var theirTagged = theirs.Events.QueryByTags(query);
        var theirRoster = theirs.Events.AggregateByTags<ScopedBatchRoster>(query);
        var theirEvents = theirs.Events.FetchStream(theirStream);
        var theirState = theirs.Events.FetchStreamState(theirStream);
        var theirExist = theirs.EventsExist(query);
        await theirs.Execute(Token);

        (await theirTagged).Select(x => ((ScopedBatchEnrolled)x.Data).Student).ShouldBe(["Bob", "Cat"]);
        (await theirRoster).ShouldNotBeNull().Students.ShouldBe(["Bob", "Cat"]);
        (await theirEvents).Count.ShouldBe(2);
        (await theirState).ShouldNotBeNull().Version.ShouldBe(2);
        (await theirExist).ShouldBeTrue();

        // The control: the parent's batch sees only its own tenant's event, and not the other tenant's stream
        var mine = session.CreateBatchQuery();
        var myTagged = mine.Events.QueryByTags(query);
        var myEvents = mine.Events.FetchStream(theirStream);
        await mine.Execute(Token);

        (await myTagged).Select(x => ((ScopedBatchEnrolled)x.Data).Student).ShouldBe(["Ann"]);
        (await myEvents).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_boundary_fetched_in_a_batch_of_the_scope_reads_and_appends_as_the_scopes_tenant()
    {
        var course = new ScopedBatchCourse(Guid.NewGuid());

        await using (var writes = _store.LightweightSession())
        {
            var a = writes.ForTenant("tenant-a");
            var ann = a.Events.BuildEvent(new ScopedBatchEnrolled("Ann"));
            ann.WithTag(course);
            a.Events.StartStream(Guid.NewGuid(), ann);

            var b = writes.ForTenant("tenant-b");
            var bob = b.Events.BuildEvent(new ScopedBatchEnrolled("Bob"));
            bob.WithTag(course);
            b.Events.StartStream(Guid.NewGuid(), bob);

            await writes.SaveChangesAsync(Token);
        }

        var query = new EventTagQuery().Or<ScopedBatchCourse>(course);

        await using (var session = _store.LightweightSession("tenant-a"))
        {
            var batch = session.ForTenant("tenant-b").CreateBatchQuery();
            var boundaryTask = batch.FetchForWritingByTags<ScopedBatchRoster>(query);
            await batch.Execute(Token);

            var boundary = await boundaryTask;
            boundary.Aggregate.ShouldNotBeNull().Students.ShouldBe(["Bob"]);

            var cat = session.Events.BuildEvent(new ScopedBatchEnrolled("Cat"));
            cat.WithTag(course);
            boundary.AppendOne(cat);
            await session.SaveChangesAsync(Token);
        }

        await using var b2 = _store.QuerySession("tenant-b");
        (await b2.Events.QueryByTagsAsync(query, Token)).Select(x => ((ScopedBatchEnrolled)x.Data).Student)
            .ShouldBe(["Bob", "Cat"]);

        await using var a2 = _store.QuerySession("tenant-a");
        (await a2.Events.QueryByTagsAsync(query, Token)).Select(x => ((ScopedBatchEnrolled)x.Data).Student)
            .ShouldBe(["Ann"]);
    }
}
