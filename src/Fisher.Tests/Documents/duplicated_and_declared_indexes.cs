using Fisher.Attributes;
using JasperFx;
using Microsoft.Data.Sqlite;

namespace Fisher.Tests.Documents;

/// <summary>
///     fisher#744 — a duplicated field's own index and an unnamed declared index over the same member
///     are given one name on purpose, and are therefore one index.
/// </summary>
/// <remarks>
///     <para>
///         Before the fix the table declared both under <c>idx_&lt;table&gt;_&lt;column&gt;</c>. Both
///         statements are <c>CREATE … IF NOT EXISTS</c> and the plain one came first, so a unique index
///         was never created; and every later comparison with the file threw from Weasel, which keys the
///         indexes by name.
///     </para>
///     <para>
///         Each spelling is asserted the same three ways: <c>sqlite_master</c> holds one index of the name
///         and it is <c>UNIQUE</c>, a second document with the same value is refused, and the schema check
///         passes on a <em>second</em> store over the same file, which is what an application restart is.
///     </para>
/// </remarks>
public class duplicated_and_declared_indexes : IDisposable
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("duplicated-and-declared-indexes");

    public void Dispose() => _database.Dispose();

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private DocumentStore StoreFor(Action<StoreOptions> configure)
        => DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            configure(options);
        });

    // ---- the three spellings of the issue ----

    [Fact]
    public async Task duplicate_and_unique_index_on_one_member_are_one_unique_index()
    {
        void Configure(StoreOptions options) => options.Schema.For<Subscriber>()
            .Duplicate(x => x.Email)
            .UniqueIndex(x => x.Email);

        await AssertOneUniqueIndexAsync(Configure, "fi_doc_subscriber", "idx_fi_doc_subscriber_email",
            () => new Subscriber { Id = Guid.NewGuid(), Email = "same@example.com" });
    }

    [Fact]
    public async Task the_order_of_the_two_declarations_does_not_matter()
    {
        void Configure(StoreOptions options) => options.Schema.For<Subscriber>()
            .UniqueIndex(x => x.Email)
            .Duplicate(x => x.Email);

        await AssertOneUniqueIndexAsync(Configure, "fi_doc_subscriber", "idx_fi_doc_subscriber_email",
            () => new Subscriber { Id = Guid.NewGuid(), Email = "same@example.com" });
    }

    [Fact]
    public async Task duplicate_field_and_unique_index_attributes_on_one_member_are_one_unique_index()
    {
        await AssertOneUniqueIndexAsync(options => options.Schema.For<AttributedSubscriber>(),
            "fi_doc_attributedsubscriber", "idx_fi_doc_attributedsubscriber_email",
            () => new AttributedSubscriber { Id = Guid.NewGuid(), Email = "same@example.com" });
    }

    [Fact]
    public async Task a_foreign_key_and_a_unique_index_on_one_member_are_one_unique_index()
    {
        var accountId = Guid.NewGuid();

        void Configure(StoreOptions options)
        {
            options.Schema.For<MemberAccount>();
            options.Schema.For<MemberProfile>()
                .ForeignKey<MemberAccount>(x => x.AccountId)
                .UniqueIndex(x => x.AccountId);
        }

        await using (var seed = StoreFor(Configure))
        {
            await seed.ApplyAllConfiguredChangesToDatabaseAsync(Token);
            await using var session = seed.LightweightSession();
            session.Store(new MemberAccount { Id = accountId });
            await session.SaveChangesAsync(Token);
        }

        await AssertOneUniqueIndexAsync(Configure, "fi_doc_memberprofile", "idx_fi_doc_memberprofile_account_id",
            () => new MemberProfile { Id = Guid.NewGuid(), AccountId = accountId });
    }

    // ---- the neighbours ----

    [Fact]
    public async Task duplicate_and_a_plain_index_on_one_member_are_one_plain_index()
    {
        void Configure(StoreOptions options) => options.Schema.For<Subscriber>()
            .Duplicate(x => x.Email)
            .Index(x => x.Email);

        await using (var store = StoreFor(Configure))
        {
            await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        }

        var rows = await ReadStringsAsync(
            "select sql from sqlite_master where type = 'index' and name = 'idx_fi_doc_subscriber_email'");

        rows.Count.ShouldBe(1);
        rows[0].ShouldNotContain("UNIQUE");

        await using var second = StoreFor(Configure);
        await second.AssertDatabaseMatchesConfigurationAsync(Token);
    }

    /// <summary>
    ///     The refusal comes when the table is built, not when the store is created: Fisher builds a
    ///     document's table lazily, so <c>DocumentStore.For</c> succeeds and the first apply throws.
    /// </summary>
    [Fact]
    public async Task a_partial_unique_index_over_a_duplicated_member_is_refused_when_the_table_is_built()
    {
        await using var store = StoreFor(options => options.Schema.For<Subscriber>()
            .Duplicate(x => x.Email)
            .UniqueIndex(x => x.Email, predicate: x => x.Email != ""));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.ApplyAllConfiguredChangesToDatabaseAsync(Token));

        ex.Message.ShouldContain("Subscriber");
        ex.Message.ShouldContain("idx_fi_doc_subscriber_email");
        ex.Message.ShouldContain("Email");
        ex.Message.ShouldContain("Give one of the two an explicit name.");
    }

    [Fact]
    public async Task an_explicitly_named_unique_index_keeps_both_indexes()
    {
        await using var store = StoreFor(options => options.Schema.For<Subscriber>()
            .Duplicate(x => x.Email)
            .UniqueIndex(x => x.Email, name: "ux_subscriber_email"));

        await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        var names = await ReadStringsAsync(
            "select name from sqlite_master where type = 'index' and tbl_name = 'fi_doc_subscriber'");

        names.ShouldContain("idx_fi_doc_subscriber_email");
        names.ShouldContain("ux_subscriber_email");
    }

    // ---- helpers ----

    private async Task AssertOneUniqueIndexAsync<T>(Action<StoreOptions> configure, string table,
        string indexName, Func<T> newDocument) where T : notnull
    {
        // 1. one index of the name, and it is unique
        await using (var store = StoreFor(configure))
        {
            await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

            var rows = await ReadStringsAsync(
                $"select sql from sqlite_master where type = 'index' and tbl_name = '{table}' "
                + $"and name = '{indexName}'");

            rows.Count.ShouldBe(1);
            rows[0].ShouldStartWith("CREATE UNIQUE INDEX", Case.Insensitive);

            // 2. a second document with the same value is refused
            await using (var first = store.LightweightSession())
            {
                first.Store(newDocument());
                await first.SaveChangesAsync(Token);
            }

            await using var duplicate = store.LightweightSession();
            duplicate.Store(newDocument());

            var ex = await Should.ThrowAsync<SqliteException>(async () => await duplicate.SaveChangesAsync(Token));
            ex.Message.ShouldContain("UNIQUE constraint failed");
        }

        // 3. the restart: a second store over the same file agrees with it
        await using var restarted = StoreFor(configure);
        await restarted.AssertDatabaseMatchesConfigurationAsync(Token);
    }

    private async Task<List<string>> ReadStringsAsync(string sql)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            if (!await reader.IsDBNullAsync(0, Token))
            {
                values.Add(reader.GetString(0));
            }
        }

        return values;
    }
}

public class Subscriber
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
}

public class AttributedSubscriber
{
    public Guid Id { get; set; }

    [DuplicateField]
    [UniqueIndex]
    public string Email { get; set; } = string.Empty;
}

public class MemberAccount
{
    public Guid Id { get; set; }
}

public class MemberProfile
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
}
