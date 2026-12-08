using Fisher.Projections.Flattened;
using Fisher.Tests.Events;
using JasperFx;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Schema;

/// <summary>
///     fisher#746 — a feature's identifier is its script's file name, so it holds no character a platform
///     refuses in a file name.
/// </summary>
/// <remarks>
///     <para>
///         Weasel writes each feature's script as <c>{Identifier}.sql</c> and documents the identifier as
///         "really just the filename when the SQL is exported". Fisher's document and flat-table
///         identifiers used to carry a colon (<c>Document:Shop.Order</c>), which is legal on Linux and
///         macOS and on NTFS names an alternate data stream: the script went into a stream of an empty
///         file called <c>Document</c>, and nothing failed.
///     </para>
///     <para>
///         The refused characters are written out below rather than read from
///         <see cref="Path.GetInvalidFileNameChars" />, which on Linux is only <c>/</c> and NUL — a test
///         built on it would pass on the CI that cannot see the problem. <c>.github/workflows/windows.yml</c>
///         runs this class on a real NTFS volume as well.
///     </para>
/// </remarks>
public class feature_script_file_names : IAsyncLifetime
{
    /// <summary>What Windows refuses in a file name, whatever the platform running the test says.</summary>
    private const string RefusedInAWindowsFileName = "<>:\"/\\|?*";

    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("feature-script-names");

    public ValueTask InitializeAsync() => default;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return default;
    }

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private DocumentStore NewStore() =>
        DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;

            options.Schema.For<ScriptedLedger>();

            // An int id is what brings the Hi-Lo feature in.
            options.Schema.For<ScriptedCounter>();

            options.Projections.Add(new ScriptTotalsProjection(), ProjectionLifecycle.Inline);
        });

    private static string[] ExpectedFeatureNames() =>
    [
        "EventStore",
        "HiLo",
        $"Document.{typeof(ScriptedLedger).FullName}",
        $"Document.{typeof(ScriptedCounter).FullName}",
        "FlatTable.script_totals"
    ];

    [Fact]
    public async Task every_feature_identifier_is_a_file_name_on_every_platform()
    {
        await using var store = NewStore();

        var identifiers = store.Database.BuildFeatureSchemas().Select(x => x.Identifier).ToArray();

        foreach (var identifier in identifiers)
        {
            identifier.IndexOfAny(RefusedInAWindowsFileName.ToCharArray()).ShouldBe(-1,
                $"'{identifier}' is a script's file name and holds a character Windows refuses");
        }

        identifiers.ShouldBe(ExpectedFeatureNames(), ignoreOrder: true);
    }

    [Fact]
    public async Task scripts_by_type_writes_a_visible_file_per_feature_and_all_sql_reads_exactly_those()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fisher-feature-scripts-" + Guid.NewGuid().ToString("N"));

        try
        {
            await using var store = NewStore();
            await store.Advanced.WriteScriptsByTypeAsync(directory, Token);

            var perFeature = ExpectedFeatureNames().Select(x => x + ".sql").ToArray();

            Directory.GetFiles(directory).Select(Path.GetFileName)
                .ShouldBe([.. perFeature, "all.sql"], ignoreOrder: true);

            // A script is a file with content, not the empty shell of an alternate data stream.
            foreach (var file in perFeature)
            {
                new FileInfo(Path.Combine(directory, file)).Length.ShouldBeGreaterThan(0, file);
            }

            var reads = (await File.ReadAllLinesAsync(Path.Combine(directory, "all.sql"), Token))
                .Where(x => x.StartsWith(".read ", StringComparison.Ordinal))
                .Select(x => x[".read ".Length..].Trim())
                .ToArray();

            reads.ShouldBe(perFeature, ignoreOrder: true);

            var ledgerScript = await File.ReadAllTextAsync(
                Path.Combine(directory, $"Document.{typeof(ScriptedLedger).FullName}.sql"), Token);

            ledgerScript.ShouldContain("fi_doc_scriptedledger");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}

public class ScriptedLedger
{
    public Guid Id { get; set; }
}

public class ScriptedCounter
{
    public int Id { get; set; }
}

public class ScriptTotalsProjection : FlatTableProjection
{
    public ScriptTotalsProjection() : base("script_totals")
    {
        Table.AddColumn("id", "TEXT").NotNull().AsPrimaryKey();
        Project<QuestStarted>(map => map.Map(x => x.Name));
    }
}
