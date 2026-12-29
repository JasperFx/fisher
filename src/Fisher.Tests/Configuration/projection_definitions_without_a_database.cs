using Fisher.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Fisher.Tests.Configuration;

public record ParcelWeighed(int Grams);

public partial class ParcelWeight
{
    public Guid Id { get; set; }
    public int Grams { get; set; }

    public void Apply(ParcelWeighed e) => Grams = e.Grams;
}

public partial class ParcelWeighings
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(ParcelWeighed _) => Count++;
}

/// <summary>
///     jasperfx#1575: <c>projections fingerprint</c>, the check that runs in CI. A Fisher store answers it with its
///     inline projections as well as its async ones, and without opening its file.
/// </summary>
/// <remarks>
///     SQLite creates a missing file when it is opened, so a file that still isn't there afterwards shows that
///     nothing opened it, even something that swallowed its exception.
/// </remarks>
[Collection(ConsoleWritingCollection.Name)]
public class projection_definitions_without_a_database : IDisposable
{
    private static readonly string[] Both = [nameof(ParcelWeight), nameof(ParcelWeighings)];

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-definitions-" + Guid.NewGuid().ToString("N"));

    private readonly string _database;
    private readonly string _lockFile;

    public projection_definitions_without_a_database()
    {
        Directory.CreateDirectory(_directory);
        _database = Path.Combine(_directory, "never-opened.db");
        _lockFile = Path.Combine(_directory, "projections.lock.json");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private IHostBuilder AHost(bool withInline = true) => Host.CreateDefaultBuilder()
        .ConfigureServices(services => services.AddFisher(opts =>
        {
            opts.Connection(new SqliteConnectionStringBuilder { DataSource = _database }.ToString());
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            if (withInline) opts.Projections.Snapshot<ParcelWeight>(SnapshotLifecycle.Inline);
            opts.Projections.Snapshot<ParcelWeighings>(SnapshotLifecycle.Async);
        }));

    [Fact]
    public void the_store_lists_its_inline_projections_as_well_as_its_async_ones()
    {
        using var host = AHost().Build();
        var store = host.Services.GetServices<IEventStore>().Single();

        var definitions = store.ProjectionDefinitions();

        definitions.Select(x => x.Name).ShouldBe(Both, ignoreOrder: true);
        definitions.Single(x => x.Name == nameof(ParcelWeight))
            .Components[DefinitionKeys.Lifecycle].ShouldBe(nameof(ProjectionLifecycle.Inline));
        File.Exists(_database).ShouldBeFalse();
    }

    [Fact]
    public async Task write_and_check_the_lock_file_without_opening_the_database()
    {
        (await AHost().RunJasperFxCommands(["projections", "fingerprint", "--write", _lockFile])).ShouldBe(0);

        ProjectionDefinitionLock.ReadFrom(_lockFile).Entries.Select(x => x.Definition.Name)
            .ShouldBe(Both, ignoreOrder: true);

        (await AHost().RunJasperFxCommands(["projections", "fingerprint", "--check", _lockFile])).ShouldBe(0);

        // A build whose inline projection is gone no longer matches
        (await AHost(withInline: false).RunJasperFxCommands(["projections", "fingerprint", "--check", _lockFile]))
            .ShouldNotBe(0);

        File.Exists(_database).ShouldBeFalse();
    }
}
