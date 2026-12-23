using Fisher.Linq;
using Fisher.Linq.Metadata;
using JasperFx;

namespace Fisher.Tests.Linq;

/// <summary>
///     The query operators with no standard LINQ spelling — fisher#26.
/// </summary>
public class marker_operators : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("markers");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.Schema.For<Angler>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        await using (var session = _store.LightweightSession())
        {
            session.Store(new Angler { Name = "Frodo", Rank = Rank.Novice, Flies = ["dun", "olive"] });
            session.Store(new Angler { Name = "Sam", Rank = Rank.Expert, Flies = [] });
            session.Store(new Angler { Name = "Merry", Rank = Rank.Journeyman, Flies = ["sedge"] });
            await session.SaveChangesAsync(Token);
        }

        // Enough separation that the two groups land in different milliseconds, which is
        // last_modified's resolution.
        await Task.Delay(50, Token);

        await using (var session = _store.LightweightSession())
        {
            session.Store(new Angler { Name = "Pippin", Rank = Rank.Novice, Flies = ["nymph"] });
            await session.SaveChangesAsync(Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IQuerySession Session() => _store.LightweightSession();

    [Fact]
    public async Task is_one_of_matching_nothing()
    {
        await using var session = Session();

        (await session.Query<Angler>().Where(x => x.Name.IsOneOf("Gandalf")).ToListAsync(Token))
            .ShouldBeEmpty();
    }

    /// <summary>
    ///     An absent member counts as empty: <c>json_array_length(null)</c> is NULL rather than 0, so
    ///     without the explicit null arm the row falls out of the result instead of matching.
    /// </summary>
    [Fact]
    public async Task is_empty_covers_both_the_empty_array_and_the_absent_member()
    {
        await using var session = Session();

        (await session.Query<Angler>().Where(x => x.Flies.IsEmpty()).ToListAsync(Token))
            .ShouldHaveSingleItem().Name.ShouldBe("Sam");

        (await session.Query<Angler>().Where(x => x.Unset.IsEmpty()).ToListAsync(Token))
            .Count.ShouldBe(4);
    }

    [Fact]
    public async Task object_equals()
    {
        await using var session = Session();

        (await session.Query<Angler>().Where(x => Equals(x.Name, "Merry")).ToListAsync(Token))
            .ShouldHaveSingleItem().Name.ShouldBe("Merry");
    }

    /// <summary>
    ///     <c>last_modified</c> holds <c>SqliteTimestamp</c>'s fixed-width UTC form, chosen so a string
    ///     comparison is an instant comparison — so this needs none of the <c>strftime</c>
    ///     normalisation a document's own <see cref="DateTimeOffset" /> member needs.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>The boundary is read back from the database, not sampled by the test.</b> An earlier version took
    ///         <c>DateTimeOffset.UtcNow</c> between the two writes and compared against that; it failed once and then
    ///         passed on every rerun.
    ///     </para>
    ///     <para>
    ///         fisher#798: <c>ModifiedSince</c> is strictly after the instant, as in Marten, so the document stamped
    ///         at it is not found by it (it used to be, by <c>&gt;=</c>); and the three documents of the first save
    ///         share one stamp, so <c>ModifiedSince</c> at the first save's stamp finds only Pippin.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task modified_since_and_before()
    {
        var firstSave = await StoredLastModified("Frodo");
        var lastWrite = await StoredLastModified("Pippin");

        // One timestamp per save
        (await StoredLastModified("Sam")).ShouldBe(firstSave);
        (await StoredLastModified("Merry")).ShouldBe(firstSave);

        await using var session = Session();

        // Strictly after
        (await session.Query<Angler>().ModifiedSince(lastWrite).ToListAsync(Token)).ShouldBeEmpty();
        (await session.Query<Angler>().ModifiedSince(firstSave).ToListAsync(Token))
            .ShouldHaveSingleItem().Name.ShouldBe("Pippin");

        (await session.Query<Angler>().ModifiedBefore(lastWrite).ToListAsync(Token))
            .Count.ShouldBe(3);

        (await session.Query<Angler>().ModifiedSince(firstSave)
            .Where(x => x.Rank == Rank.Novice).CountAsync(Token)).ShouldBe(1);
    }

    /// <summary>
    ///     fisher#798: <c>CreatedSince</c> / <c>CreatedBefore</c> read <c>created_at</c>, which every document of
    ///     one save shares with its <c>last_modified</c>, and which an update leaves where the insert put it. A type
    ///     that does not record <c>created_at</c> is refused.
    /// </summary>
    [Fact]
    public async Task created_since_and_before()
    {
        await using var store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.DatabaseSchemaName = "created";
            o.Schema.For<Angler>().Metadata(m => m.CreatedAt.Enabled = true);
        });

        await using (var session = store.LightweightSession())
        {
            session.Store(new Angler { Name = "Frodo" }, new Angler { Name = "Sam" });
            await session.SaveChangesAsync(Token);
        }

        await Task.Delay(50, Token);

        var pippin = new Angler { Name = "Pippin" };
        await using (var session = store.LightweightSession())
        {
            session.Store(pippin);
            await session.SaveChangesAsync(Token);
        }

        var frodo = await stamps(store, "Frodo");
        var sam = await stamps(store, "Sam");
        frodo.ShouldBe(sam);
        frodo.Created.ShouldBe(frodo.Modified);
        var first = frodo.Created;
        var second = (await stamps(store, "Pippin")).Created;

        await using (var query = store.QuerySession())
        {
            (await query.Query<Angler>().CreatedSince(first).ToListAsync(Token))
                .ShouldHaveSingleItem().Name.ShouldBe("Pippin");
            (await query.Query<Angler>().CreatedBefore(second).ToListAsync(Token)).Count.ShouldBe(2);
        }

        // An update moves last_modified, never created_at
        await Task.Delay(50, Token);
        await using (var session = store.LightweightSession())
        {
            pippin.Rank = Rank.Expert;
            session.Store(pippin);
            await session.SaveChangesAsync(Token);
        }

        var updated = await stamps(store, "Pippin");
        updated.Created.ShouldBe(second);
        updated.Modified.ShouldBeGreaterThan(second);

        // A type without created_at is refused rather than answered from last_modified
        await using var plain = Session();
        await Should.ThrowAsync<JasperFx.BadLinqExpressionException>(
            () => plain.Query<Angler>().CreatedSince(first).ToListAsync(Token));
    }

    private async Task<(DateTimeOffset Created, DateTimeOffset Modified)> stamps(DocumentStore store, string name)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select created_at, last_modified from {store.Options.Schema.MappingFor(typeof(Angler)).TableName.Name} "
            + "where json_extract(data,'$.name') = $name";
        command.Parameters.AddWithValue("$name", name);
        await using var reader = await command.ExecuteReaderAsync(Token);
        (await reader.ReadAsync(Token)).ShouldBeTrue();
        return (Storage.SqliteTimestamp.FromDatabaseValue(reader.GetString(0)),
            Storage.SqliteTimestamp.FromDatabaseValue(reader.GetString(1)));
    }

    /// <summary>The <c>last_modified</c> SQLite actually wrote for one document.</summary>
    private async Task<DateTimeOffset> StoredLastModified(string name)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "select last_modified from fi_doc_angler where json_extract(data,'$.name') = $name";
        command.Parameters.AddWithValue("$name", name);

        return DateTimeOffset.Parse((string)(await command.ExecuteScalarAsync(Token))!,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal |
            System.Globalization.DateTimeStyles.AssumeUniversal);
    }

    /// <summary>
    ///     Fisher waits for the whole store rather than for the projections feeding the queried type —
    ///     stricter than Polecat, and it needs no type-to-shard map. With no daemon running and nothing
    ///     to catch up on, the wait returns immediately.
    /// </summary>
    [Fact]
    public async Task query_for_non_stale_data_runs_the_query()
    {
        await using var session = Session();

        (await session.Query<Angler>().QueryForNonStaleData(TimeSpan.FromSeconds(5))
            .CountAsync(Token)).ShouldBe(4);

        (await session.Query<Angler>().QueryForNonStaleData(TimeSpan.FromSeconds(5))
            .Where(x => x.Rank == Rank.Novice).OrderBy(x => x.Name).Take(1)
            .ToListAsync(Token)).ShouldHaveSingleItem().Name.ShouldBe("Frodo");
    }

    public enum Rank
    {
        Novice,
        Journeyman,
        Expert
    }

    public class Angler
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Rank Rank { get; set; }
        public string[] Flies { get; set; } = [];

        /// <summary>Never serialized, so <c>json_extract</c> yields SQL NULL for it.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string[] Unset { get; set; } = [];
    }
}
