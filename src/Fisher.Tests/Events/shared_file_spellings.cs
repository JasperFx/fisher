using Fisher.Storage;
using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Events;

/// <summary>
///     fisher#726: fisher#257's shared-file guard compares the file a connection string opens, not the
///     connection string's text. Two tenants that spell one file differently share it, and are held to the
///     same rules as two that spell it the same.
/// </summary>
public class shared_file_spellings : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fisher-726-" + Guid.NewGuid().ToString("N"));

    public shared_file_spellings()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        // Never SqliteConnection.ClearAllPools() here (CLAUDE.md, fisher#739): it disposes other test classes'
        // pooled connections. A file still held open just leaves its temp directory behind
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string File(string name = "one.db") => Path.Combine(_directory, name);

    /// <summary>The issue's own repro.</summary>
    [Fact]
    public void the_same_file_spelled_with_a_dot_segment_is_refused()
    {
        // Refused before this too: one file, one spelling, nothing to tell the tenants apart
        Should.Throw<InvalidOperationException>(() => DocumentStore.For(o => o.MultiTenantedDatabases(t => t
            .AddTenant("acme", $"Data Source={File()}")
            .AddTenant("globex", $"Data Source={File()}"))));

        // Built without complaint before: the same file, spelled another way
        var message = Should.Throw<InvalidOperationException>(() => DocumentStore.For(o => o.MultiTenantedDatabases(
            t => t
                .AddTenant("acme", $"Data Source={File()}")
                .AddTenant("globex", $"Data Source={Path.Combine(_directory, ".", "one.db")}")))).Message;

        message.ShouldContain("'acme'");
        message.ShouldContain("'globex'");
        message.ShouldContain("TenancyStyle.Conjoined");
    }

    public static TheoryData<string> Spellings() =>
        new("relative", "dot relative", "dot dot", "pooling", "other options", "file uri", "file uri with a query");

    private string Spell(string spelling)
    {
        var full = File();
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, full);

        return spelling switch
        {
            "relative" => $"Data Source={relative}",
            "dot relative" => $"Data Source=.{Path.DirectorySeparatorChar}{relative}",
            "dot dot" => $"Data Source={Path.Combine(_directory, "..", Path.GetFileName(_directory), "one.db")}",
            "pooling" => $"Data Source={full};Pooling=False",
            "other options" => $"Data Source={full};Default Timeout=5;Mode=ReadWriteCreate",
            "file uri" => $"Data Source={new Uri(full).AbsoluteUri}",
            "file uri with a query" => $"Data Source={new Uri(full).AbsoluteUri}?cache=private",
            _ => throw new ArgumentOutOfRangeException(nameof(spelling))
        };
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void each_spelling_names_the_same_file(string spelling)
    {
        SqliteDatabaseIdentity.KeyFor(Spell(spelling)).ShouldBe(SqliteDatabaseIdentity.KeyFor($"Data Source={File()}"));
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void each_spelling_is_refused_beside_the_plain_path(string spelling)
    {
        Should.Throw<InvalidOperationException>(() => DocumentStore.For(o => o.MultiTenantedDatabases(t => t
                .AddTenant("acme", $"Data Source={File()}")
                .AddTenant("globex", Spell(spelling)))))
            .Message.ShouldContain("TenancyStyle.Conjoined");
    }

    [Fact]
    public void case_is_ignored_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows compares file names without regard to case.");

        SqliteDatabaseIdentity.KeyFor($"Data Source={File("acme.db")}")
            .ShouldBe(SqliteDatabaseIdentity.KeyFor($"Data Source={File("ACME.db").ToUpperInvariant()}"));
    }

    [Fact]
    public void case_is_kept_everywhere_else()
    {
        // NTFS can be case-sensitive per directory and APFS per volume, and the key cannot tell which, so it
        // takes the platform's default rather than merge two real files into one database.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows compares file names without regard to case.");

        SqliteDatabaseIdentity.KeyFor($"Data Source={File("acme.db")}")
            .ShouldNotBe(SqliteDatabaseIdentity.KeyFor($"Data Source={File("ACME.db")}"));
    }

    [Fact]
    public void two_files_are_still_two()
    {
        SqliteDatabaseIdentity.KeyFor($"Data Source={File("acme.db")}")
            .ShouldNotBe(SqliteDatabaseIdentity.KeyFor($"Data Source={File("globex.db")}"));
    }

    /// <summary>
    ///     The conjoined shape is accepted however the file is spelled, and the tenants get ONE database over
    ///     it (fisher#252), so a fan-out reads the file once.
    /// </summary>
    [Fact]
    public async Task the_conjoined_shape_is_accepted_and_the_file_is_one_database()
    {
        await using var store = DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.Events.TenancyStyle = TenancyStyle.Conjoined;
            o.Schema.For<ShardedNote>().MultiTenanted();
            o.MultiTenantedDatabases(t => t
                .AddTenant("acme", $"Data Source={File()}")
                .AddTenant("globex", $"Data Source={Path.Combine(_directory, ".", "one.db")};Pooling=False")
                .AddTenant("initech", $"Data Source={File("two.db")}"));
        });

        store.Tenancy.AllDatabases().Count.ShouldBe(2);
        store.Tenancy.DatabaseFor("acme").ShouldBeSameAs(store.Tenancy.DatabaseFor("globex"));

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var id = Guid.NewGuid();
        await using (var session = store.LightweightSession("acme"))
        {
            session.Store(new ShardedNote { Id = id, Text = "acme's" });
            await session.SaveChangesAsync(Token);
        }

        await using (var globex = store.QuerySession("globex"))
        {
            (await globex.LoadAsync<ShardedNote>(id, Token)).ShouldBeNull();
        }

        await using var acme = store.QuerySession("acme");
        (await acme.LoadAsync<ShardedNote>(id, Token)).ShouldNotBeNull().Text.ShouldBe("acme's");
    }

    /// <summary>
    ///     A document type that is not multi-tenanted is refused too, the guard's other rule.
    /// </summary>
    [Fact]
    public void a_single_tenant_document_type_is_refused_over_two_spellings()
    {
        Should.Throw<InvalidOperationException>(() => DocumentStore.For(o =>
        {
            o.Events.TenancyStyle = TenancyStyle.Conjoined;
            o.Schema.For<ShardedNote>();
            o.MultiTenantedDatabases(t => t
                .AddTenant("acme", $"Data Source={File()}")
                .AddTenant("globex", $"Data Source={File()};Pooling=False"));
        })).Message.ShouldContain(nameof(ShardedNote));
    }

    /// <summary>
    ///     A private in-memory database belongs to the one Fisher database that opens it, so tenants share
    ///     one exactly when their connection strings are the same text, as before.
    /// </summary>
    [Fact]
    public void a_private_memory_database_is_keyed_by_its_text()
    {
        SqliteDatabaseIdentity.KeyFor("Data Source=:memory:")
            .ShouldBe(SqliteDatabaseIdentity.KeyFor("Data Source=:memory:"));
        SqliteDatabaseIdentity.KeyFor("Data Source=:memory:")
            .ShouldNotBe(SqliteDatabaseIdentity.KeyFor("Data Source=:memory:;Pooling=False"));
        SqliteDatabaseIdentity.KeyFor("Data Source=tenants;Mode=Memory")
            .ShouldNotBe(SqliteDatabaseIdentity.KeyFor("Data Source=tenants;Mode=Memory;Pooling=False"));

        // Not a file in the current directory called ":memory:"
        SqliteDatabaseIdentity.KeyFor("Data Source=:memory:").ShouldNotStartWith("file:");
    }

    /// <summary>
    ///     A named in-memory database in a shared cache is one per name in the process, however it is
    ///     spelled.
    /// </summary>
    [Fact]
    public void a_shared_cache_memory_database_is_keyed_by_its_name()
    {
        var plain = SqliteDatabaseIdentity.KeyFor("Data Source=tenants;Mode=Memory;Cache=Shared");

        SqliteDatabaseIdentity.KeyFor("Data Source=tenants;Mode=Memory;Cache=Shared;Pooling=False").ShouldBe(plain);
        SqliteDatabaseIdentity.KeyFor("Data Source=file:tenants?mode=memory&cache=shared").ShouldBe(plain);
        SqliteDatabaseIdentity.KeyFor("Data Source=others;Mode=Memory;Cache=Shared").ShouldNotBe(plain);

        Should.Throw<InvalidOperationException>(() => DocumentStore.For(o => o.MultiTenantedDatabases(t => t
                .AddTenant("acme", "Data Source=fisher726;Mode=Memory;Cache=Shared")
                .AddTenant("globex", "Data Source=file:fisher726?mode=memory&cache=shared"))))
            .Message.ShouldContain("TenancyStyle.Conjoined");
    }
}
