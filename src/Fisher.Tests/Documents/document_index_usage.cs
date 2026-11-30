using JasperFx;
using JasperFx.Documents;

namespace Fisher.Tests.Documents;

public class IndexedBoat
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Hull { get; set; } = "";
}

/// <summary>
///     fisher#705 / jasperfx#1319 — what the shared suite leaves to the store: SQLite keeps no usage counters, so every
///     count is null rather than zero and the note says so; the primary key is listed and flagged; a declared index
///     carries its own <c>CREATE INDEX</c>; a table that does not exist yet is reported, not created.
/// </summary>
public class document_index_usage : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("index-usage");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IDocumentStoreDiagnostics Diagnostics => _store;

    public ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<IndexedBoat>().Index(x => x.Name).UniqueIndex(x => x.Hull);
        });

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task a_table_that_does_not_exist_yet_is_reported_without_being_created()
    {
        var usage = await Diagnostics.DescribeIndexUsageAsync(nameof(IndexedBoat), Token);

        usage.ShouldNotBeNull();
        usage.Indexes.ShouldBeEmpty();
        usage.Note!.ShouldContain("does not exist yet");

        (await Diagnostics.DescribeIndexUsageAsync(nameof(IndexedBoat), Token))!.Indexes.ShouldBeEmpty();
    }

    [Fact]
    public async Task every_index_is_listed_with_no_usage_counts()
    {
        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var usage = await Diagnostics.DescribeIndexUsageAsync(nameof(IndexedBoat), Token);

        usage.ShouldNotBeNull();
        usage.Engine.ShouldStartWith("SQLite 3.");
        usage.WindowStart.ShouldBeNull();
        usage.Note.ShouldBe(DocumentStore.IndexUsageNote);

        usage.Indexes.Select(x => x.Name).ShouldBe(usage.Indexes.Select(x => x.Name).Order(StringComparer.Ordinal));

        var primaryKey = usage.Indexes.Single(x => x.IsPrimaryKey);
        primaryKey.IsUnique.ShouldBeTrue();
        primaryKey.Definition.ShouldStartWith("PRIMARY KEY (id)");

        var name = usage.Indexes.Single(x => x.Definition.Contains("$.name"));
        name.IsUnique.ShouldBeFalse();
        name.Definition.ShouldStartWith("CREATE INDEX");

        usage.Indexes.Single(x => x.Definition.Contains("$.hull")).IsUnique.ShouldBeTrue();

        foreach (var index in usage.Indexes)
        {
            index.Scans.ShouldBeNull();
            index.LastUsed.ShouldBeNull();
            index.WritesSinceWindowStart.ShouldBeNull();
        }
    }

    [Fact]
    public async Task an_unknown_type_is_null()
        => (await Diagnostics.DescribeIndexUsageAsync("NoSuchDocument", Token)).ShouldBeNull();
}
