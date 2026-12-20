using System.Text;
using System.Text.Json.Serialization;
using Fisher.Linq;
using Fisher.Linq.Includes;
using Fisher.Linq.SoftDeletes;
using Fisher.Serialization;
using JasperFx;
using JasperFx.Metadata;
using Microsoft.Data.Sqlite;
using Weasel.Core;

namespace Fisher.Tests.Documents;

#region sample_binary_document_type

/// <summary>
///     A file stored as a binary document: the name, content type and tags are JSON in the
///     document's "data" column, and the bytes are in its "binary_data" BLOB column
/// </summary>
public class StoredFile : IBinaryDocument
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public List<string> Tags { get; set; } = new();

    // Never written to the JSON. Fisher stores it in binary_data and puts
    // it back on the document whenever the document is loaded
    public byte[]? BinaryData { get; set; }
}

#endregion

/// <summary>
///     Port of marten#6351 (marten#6355). Fisher has no Newtonsoft serializer and no compiled queries, so Marten's
///     tests of those have no counterpart here.
/// </summary>
public class binary_documents : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("binary-documents");
    private readonly List<DocumentStore> _stores = new();
    private DocumentStore theStore = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        _database.Dispose();
    }

    private async Task<DocumentStore> storeOptions(Action<StoreOptions> configure)
    {
        var store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<StoredFile>();
            configure(options);
        });

        _stores.Add(store);
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Ct);
        theStore = store;
        return store;
    }

    private static byte[] bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static StoredFile newFile(string name, string? content = "hello")
    {
        return new StoredFile
        {
            Id = Guid.NewGuid(),
            FileName = name,
            ContentType = "text/plain",
            Tags = ["a", "b"],
            BinaryData = content == null ? null : bytes(content)
        };
    }

    private async Task storeAsync(params StoredFile[] files)
    {
        await using var session = theStore.LightweightSession();
        session.Store(files);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<SqliteDataReader> rowAsync<T>(SqliteConnection conn, string columns, object id,
        string? tenantId = null)
    {
        var table = theStore.Options.Schema.MappingFor(typeof(T)).QuotedTableName;

        var cmd = conn.CreateCommand();
        cmd.CommandText = $"select {columns} from {table} where id = @id"
                          + (tenantId == null ? "" : " and tenant_id = @tenant");
        cmd.Parameters.AddWithValue("id", id is Guid guid ? guid.ToString() : id);
        if (tenantId != null) cmd.Parameters.AddWithValue("tenant", tenantId);

        var reader = await cmd.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue($"no row for {id}");
        return reader;
    }

    private async Task<(string Json, byte[]? Binary)> rawRowAsync<T>(object id, string? tenantId = null)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var reader = await rowAsync<T>(conn, "data, binary_data", id, tenantId);

        var json = reader.GetString(0);
        var binary = await reader.IsDBNullAsync(1, Ct) ? null : reader.GetFieldValue<byte[]>(1);
        return (json, binary);
    }

    private async Task<string> lastModifiedAsync(Guid id)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var reader = await rowAsync<StoredFile>(conn, "last_modified", id);
        return reader.GetString(0);
    }

    private IDocumentSession openSession(DocumentTracking tracking)
        => theStore.OpenSession(new SessionOptions { Tracking = tracking });

    [Theory]
    [InlineData(DocumentTracking.None)]
    [InlineData(DocumentTracking.IdentityOnly)]
    [InlineData(DocumentTracking.DirtyTracking)]
    public async Task store_and_load_round_trip(DocumentTracking tracking)
    {
        await storeOptions(_ => { });

        #region sample_storing_and_loading_a_binary_document

        var file = new StoredFile
        {
            Id = Guid.NewGuid(),
            FileName = "invoice.pdf",
            ContentType = "application/pdf",
            BinaryData = await loadPdfAsync()
        };

        await using (var session = theStore.LightweightSession())
        {
            session.Store(file);
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            // The bytes come back from binary_data, the rest from the JSON
            var loaded = await query.LoadAsync<StoredFile>(file.Id);
            loaded!.BinaryData.ShouldBe(file.BinaryData);
        }

        #endregion

        await using var session2 = openSession(tracking);
        var loaded2 = await session2.LoadAsync<StoredFile>(file.Id, Ct);
        loaded2.ShouldNotBeNull();
        loaded2.FileName.ShouldBe("invoice.pdf");
        loaded2.ContentType.ShouldBe("application/pdf");
        loaded2.BinaryData.ShouldBe(file.BinaryData);
    }

    private static Task<byte[]> loadPdfAsync() => Task.FromResult(bytes("%PDF-1.7 not really a pdf"));

    [Fact]
    public async Task the_bytes_are_stored_in_binary_data_and_never_in_the_json()
    {
        await storeOptions(_ => { });

        var file = newFile("one.txt", "binary content");
        await storeAsync(file);

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
        json.ShouldContain("one.txt");
        binary.ShouldBe(bytes("binary content"));

        // The serializer's own output leaves it out too
        theStore.Options.Serializer.ToJson(file).ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<StoredFile>(file.Id, Ct))!.BinaryData.ShouldBe(bytes("binary content"));

        // Raw JSON reads do not carry the payload
        var rawJson = await query.LoadJsonAsync<StoredFile>(file.Id, Ct);
        rawJson.ShouldNotBeNull();
        rawJson.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
    }

    [Theory]
    [InlineData(Casing.Default)]
    [InlineData(Casing.CamelCase)]
    [InlineData(Casing.SnakeCase)]
    public async Task no_casing_lets_the_bytes_into_the_json(Casing casing)
    {
        await storeOptions(opts => opts.ConfigureSerialization(casing: casing));

        var file = newFile("cased.txt", "cased");
        await storeAsync(file);

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain("binary", Case.Insensitive);
        json.ShouldContain("cased.txt");
        binary.ShouldBe(bytes("cased"));
    }

    [Fact]
    public async Task a_source_generated_json_context_leaves_the_bytes_out_too()
    {
        await storeOptions(opts =>
            opts.ConfigureSerialization(configure: o => o.TypeInfoResolver = BinaryDocumentsJsonContext.Default));

        theStore.Options.Serializer.ToJson(newFile("context.txt", "context"))
            .ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);

        var file = newFile("context.txt", "context");
        await storeAsync(file);

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
        binary.ShouldBe(bytes("context"));

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<StoredFile>(file.Id, Ct))!.BinaryData.ShouldBe(bytes("context"));
    }

    [Fact]
    public async Task replacing_the_resolver_through_configure_keeps_the_bytes_out()
    {
        var serializer = new Serializer();
        serializer.Configure(o => o.TypeInfoResolver = BinaryDocumentsJsonContext.Default);

        // The store wraps the replaced resolver when it is built
        await storeOptions(opts => opts.Serializer = serializer);

        serializer.ToJson(newFile("configured.txt", "configured"))
            .ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
    }

    [Fact]
    public async Task a_resolver_replaced_after_the_serializer_was_built_is_wrapped_when_the_store_is_built()
    {
        // NonPublicMembersStorage and a Configure() call through the Weasel base type both replace the resolver
        // where Fisher's Serializer cannot see it
        await storeOptions(opts =>
        {
            opts.ConfigureSerialization(nonPublicMembersStorage: NonPublicMembersStorage.NonPublicSetters);
            ((SystemTextJsonSerializer)opts.Serializer).Configure(o => o.WriteIndented = false);
        });

        var file = newFile("bound.txt", "bound");
        await storeAsync(file);

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
        binary.ShouldBe(bytes("bound"));
    }

    [Fact]
    public async Task a_null_payload_is_stored_as_null_and_loads_as_null()
    {
        await storeOptions(_ => { });

        var file = newFile("empty.txt", null);
        await storeAsync(file);

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBeNull();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<StoredFile>(file.Id, Ct))!.BinaryData.ShouldBeNull();
    }

    [Fact]
    public async Task an_empty_payload_is_not_null()
    {
        await storeOptions(_ => { });

        var file = newFile("zero.txt", "");
        await storeAsync(file);

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe([]);

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<StoredFile>(file.Id, Ct);
        loaded!.BinaryData.ShouldNotBeNull();
        loaded.BinaryData.Length.ShouldBe(0);
    }

    [Fact]
    public async Task insert_update_and_store_all_write_the_payload()
    {
        await storeOptions(_ => { });

        var file = newFile("versions.txt", "v1");
        await using (var session = theStore.LightweightSession())
        {
            session.Insert(file);
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("v1"));

        await using (var session = theStore.LightweightSession())
        {
            file.BinaryData = bytes("v2");
            session.Update(file);
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("v2"));

        await using (var session = theStore.LightweightSession())
        {
            file.BinaryData = bytes("v3");
            session.Store(file);
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("v3"));

        // Storing null clears the column
        await using (var session = theStore.LightweightSession())
        {
            file.BinaryData = null;
            session.Store(file);
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBeNull();
    }

    [Fact]
    public async Task large_payload_round_trip()
    {
        await storeOptions(_ => { });

        var payload = new byte[5 * 1024 * 1024];
        new Random(6351).NextBytes(payload);

        var file = newFile("big.bin");
        file.BinaryData = payload;
        await storeAsync(file);

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<StoredFile>(file.Id, Ct);
        loaded!.BinaryData!.SequenceEqual(payload).ShouldBeTrue();
    }

    [Fact]
    public async Task load_many_and_linq_queries_carry_the_payload()
    {
        await storeOptions(_ => { });

        var files = new[] { newFile("a.txt", "A"), newFile("b.txt", "B"), newFile("c.txt", null) };
        await storeAsync(files);

        await using var query = theStore.QuerySession();

        var many = await query.LoadManyAsync<StoredFile>(files.Select(x => x.Id), Ct);
        many.Count.ShouldBe(3);
        many.Single(x => x.FileName == "a.txt").BinaryData.ShouldBe(bytes("A"));
        many.Single(x => x.FileName == "c.txt").BinaryData.ShouldBeNull();

        var queried = await query.Query<StoredFile>().Where(x => x.FileName == "b.txt").SingleAsync(Ct);
        queried.BinaryData.ShouldBe(bytes("B"));

        var ordered = await query.Query<StoredFile>().OrderBy(x => x.FileName).ToListAsync(Ct);
        ordered.Select(x => x.BinaryData).ShouldBe([bytes("A"), bytes("B"), null]);

        var first = await query.Query<StoredFile>().OrderByDescending(x => x.FileName).Skip(1).FirstAsync(Ct);
        first.BinaryData.ShouldBe(bytes("B"));

        var streamed = new List<StoredFile>();
        await foreach (var file in query.Query<StoredFile>().OrderBy(x => x.FileName).ToAsyncEnumerable(Ct))
        {
            streamed.Add(file);
        }

        streamed[0].BinaryData.ShouldBe(bytes("A"));
    }

    [Fact]
    public async Task a_select_projection_of_the_metadata_never_reads_the_payload()
    {
        await storeOptions(_ => { });

        var file = newFile("projected.txt", "lots of bytes");
        await storeAsync(file);

        await using var query = theStore.QuerySession();

        #region sample_selecting_binary_document_metadata_only

        // Only the JSON is read; the binary_data column is never selected
        var names = await query.Query<StoredFile>()
            .Where(x => x.ContentType == "text/plain")
            .Select(x => new FileSummary(x.Id, x.FileName))
            .ToListAsync();

        #endregion

        names.ShouldContain(new FileSummary(file.Id, "projected.txt"));

        query.ToSql(query.Query<StoredFile>().Select(x => new FileSummary(x.Id, x.FileName)))
            .ShouldNotContain("binary_data");

        // Selecting the whole document reads the column
        query.ToSql(query.Query<StoredFile>()).ShouldContain("binary_data");
    }

    [Fact]
    public async Task linq_can_filter_on_whether_there_is_a_payload()
    {
        await storeOptions(_ => { });

        var withBytes = newFile("with.txt", "some");
        var without = newFile("without.txt", null);
        await storeAsync(withBytes, without);

        await using var query = theStore.QuerySession();

        #region sample_querying_for_binary_documents_without_a_payload

        // Runs against the binary_data column: "binary_data is null"
        var missing = await query.Query<StoredFile>()
            .Where(x => x.BinaryData == null)
            .ToListAsync();

        #endregion

        missing.Select(x => x.Id).ShouldBe([without.Id]);
        query.ToSql(query.Query<StoredFile>().Where(x => x.BinaryData == null)).ShouldContain("binary_data is null");

        var present = await query.Query<StoredFile>().Where(x => x.BinaryData != null).ToListAsync(Ct);
        present.Select(x => x.Id).ShouldBe([withBytes.Id]);
    }

    [Fact]
    public async Task linq_refuses_to_compare_the_payload_to_anything_but_null()
    {
        await storeOptions(_ => { });

        await using var query = theStore.QuerySession();
        var payload = bytes("some");

        await Should.ThrowAsync<BadLinqExpressionException>(async () =>
            await query.Query<StoredFile>().Where(x => x.BinaryData == payload).ToListAsync(Ct));
    }

    [Fact]
    public async Task batched_queries_carry_the_payload()
    {
        await storeOptions(_ => { });

        var one = newFile("one.txt", "1");
        var two = newFile("two.txt", "2");
        await storeAsync(one, two);

        await using var query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();
        var loaded = batch.Load<StoredFile>(one.Id);
        var many = batch.LoadMany<StoredFile>(one.Id, two.Id);
        var queried = batch.Query(s => s.Query<StoredFile>().Where(x => x.FileName == "two.txt"));
        await batch.Execute(Ct);

        (await loaded)!.BinaryData.ShouldBe(bytes("1"));
        (await many).Count.ShouldBe(2);
        (await many).Single(x => x.Id == two.Id).BinaryData.ShouldBe(bytes("2"));
        (await queried).Single().BinaryData.ShouldBe(bytes("2"));
    }

    [Fact]
    public async Task bulk_insert_writes_the_payload()
    {
        await storeOptions(_ => { });

        var files = Enumerable.Range(0, 50).Select(i => newFile($"bulk-{i}.txt", i % 5 == 0 ? null : $"bulk {i}"))
            .ToArray();

        await theStore.Advanced.BulkInsertAsync(files, token: Ct);

        await using (var query = theStore.QuerySession())
        {
            var loaded = await query.Query<StoredFile>().ToListAsync(Ct);
            loaded.Count.ShouldBe(50);
            foreach (var file in loaded)
            {
                var i = int.Parse(file.FileName.Replace("bulk-", "").Replace(".txt", ""));
                if (i % 5 == 0)
                {
                    file.BinaryData.ShouldBeNull();
                }
                else
                {
                    file.BinaryData.ShouldBe(bytes($"bulk {i}"));
                }
            }
        }

        // Overwriting duplicates carries the column too
        files[1].BinaryData = bytes("replaced");
        await theStore.Advanced.BulkInsertAsync([files[1]], BulkInsertMode.OverwriteExisting, token: Ct);
        (await rawRowAsync<StoredFile>(files[1].Id)).Binary.ShouldBe(bytes("replaced"));
    }

    [Fact]
    public async Task patching_leaves_the_payload_alone()
    {
        await storeOptions(_ => { });

        var file = newFile("patched.txt", "keep me");
        await storeAsync(file);

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<StoredFile>(file.Id).Set(x => x.FileName, "renamed.txt");
            await session.SaveChangesAsync(Ct);
        }

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldContain("renamed.txt");
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
        binary.ShouldBe(bytes("keep me"));
    }

    [Fact]
    public async Task identity_map_returns_the_same_instance_with_the_payload()
    {
        await storeOptions(_ => { });

        var file = newFile("mapped.txt", "mapped");
        await storeAsync(file);

        await using var session = theStore.IdentitySession();
        var first = await session.LoadAsync<StoredFile>(file.Id, Ct);
        var second = await session.Query<StoredFile>().SingleAsync(x => x.Id == file.Id, Ct);
        second.ShouldBeSameAs(first);
        second.BinaryData.ShouldBe(bytes("mapped"));
    }

    [Fact]
    public async Task dirty_tracking_saves_a_change_to_the_payload_alone()
    {
        await storeOptions(_ => { });

        var file = newFile("dirty.txt", "before");
        await storeAsync(file);

        // A new array
        await using (var session = theStore.DirtyTrackedSession())
        {
            var loaded = await session.LoadAsync<StoredFile>(file.Id, Ct);
            loaded!.BinaryData = bytes("after");
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("after"));

        // The same array, changed in place
        await using (var session = theStore.DirtyTrackedSession())
        {
            var loaded = await session.LoadAsync<StoredFile>(file.Id, Ct);
            loaded!.BinaryData![0] = (byte)'A';
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("After"));

        // Cleared
        await using (var session = theStore.DirtyTrackedSession())
        {
            var loaded = await session.LoadAsync<StoredFile>(file.Id, Ct);
            loaded!.BinaryData = null;
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBeNull();
    }

    [Fact]
    public async Task dirty_tracking_writes_nothing_when_nothing_changed()
    {
        await storeOptions(_ => { });

        var file = newFile("unchanged.txt", "same");
        await storeAsync(file);

        var before = await lastModifiedAsync(file.Id);
        await Task.Delay(20, Ct);

        await using var session = theStore.DirtyTrackedSession();
        var loaded = await session.LoadAsync<StoredFile>(file.Id, Ct);
        loaded!.BinaryData = bytes("same"); // equal content in a different array
        await session.SaveChangesAsync(Ct);

        (await lastModifiedAsync(file.Id)).ShouldBe(before);
    }

    [Fact]
    public async Task dirty_tracking_follows_the_payload_after_a_save()
    {
        await storeOptions(_ => { });

        var file = newFile("tracked.txt", "one");

        await using var session = theStore.DirtyTrackedSession();
        session.Store(file);
        await session.SaveChangesAsync(Ct);

        // The re-baseline after the save tracks the stored document, payload included
        file.BinaryData = bytes("two");
        await session.SaveChangesAsync(Ct);
        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("two"));

        file.BinaryData = bytes("three");
        await session.SaveChangesAsync(Ct);
        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("three"));
    }

    [Fact]
    public async Task soft_deleted_binary_documents_keep_their_payload()
    {
        await storeOptions(opts => opts.Schema.For<StoredFile>().SoftDeleted());

        var file = newFile("deleted.txt", "still here");
        await storeAsync(file);

        await using (var session = theStore.LightweightSession())
        {
            session.Delete<StoredFile>(file.Id);
            await session.SaveChangesAsync(Ct);
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.Query<StoredFile>().Where(x => x.Id == file.Id).ToListAsync(Ct)).ShouldBeEmpty();

            var deleted = await query.Query<StoredFile>().IsDeleted().Where(x => x.Id == file.Id).SingleAsync(Ct);
            deleted.BinaryData.ShouldBe(bytes("still here"));
        }

        await using (var session = theStore.LightweightSession())
        {
            session.UndoDeleteWhere<StoredFile>(x => x.Id == file.Id);
            await session.SaveChangesAsync(Ct);
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<StoredFile>(file.Id, Ct))!.BinaryData.ShouldBe(bytes("still here"));
        }
    }

    [Fact]
    public async Task conjoined_tenancy_keeps_each_tenants_payload()
    {
        await storeOptions(opts => opts.Schema.For<StoredFile>().MultiTenanted());

        var id = Guid.NewGuid();

        await using (var red = theStore.LightweightSession("red"))
        {
            red.Store(new StoredFile { Id = id, FileName = "shared.txt", BinaryData = bytes("red") });
            await red.SaveChangesAsync(Ct);
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            blue.Store(new StoredFile { Id = id, FileName = "shared.txt", BinaryData = bytes("blue") });
            await blue.SaveChangesAsync(Ct);
        }

        await using (var red = theStore.QuerySession("red"))
        {
            (await red.LoadAsync<StoredFile>(id, Ct))!.BinaryData.ShouldBe(bytes("red"));
            (await red.Query<StoredFile>().SingleAsync(Ct)).BinaryData.ShouldBe(bytes("red"));
        }

        await using (var blue = theStore.QuerySession("blue"))
        {
            (await blue.LoadAsync<StoredFile>(id, Ct))!.BinaryData.ShouldBe(bytes("blue"));
        }

        (await rawRowAsync<StoredFile>(id, "red")).Binary.ShouldBe(bytes("red"));

        await theStore.Advanced.BulkInsertAsync(
            [new StoredFile { Id = id, FileName = "shared.txt", BinaryData = bytes("green") }], tenantId: "green",
            token: Ct);

        await using (var green = theStore.QuerySession("green"))
        {
            (await green.LoadAsync<StoredFile>(id, Ct))!.BinaryData.ShouldBe(bytes("green"));
        }
    }

    [Theory]
    [InlineData(DocumentTracking.None)]
    [InlineData(DocumentTracking.IdentityOnly)]
    [InlineData(DocumentTracking.DirtyTracking)]
    public async Task works_with_numeric_revisions(DocumentTracking tracking)
    {
        await storeOptions(opts => opts.Schema.For<RevisionedFile>());

        var doc = new RevisionedFile { Id = Guid.NewGuid(), Name = "rev", BinaryData = bytes("r1") };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = openSession(tracking))
        {
            var loaded = await session.LoadAsync<RevisionedFile>(doc.Id, Ct);
            loaded!.Version.ShouldBe(1);
            loaded.BinaryData.ShouldBe(bytes("r1"));

            loaded.BinaryData = bytes("r2");
            loaded.Version = 0; // let the store assign the next revision

            // A dirty-tracked session writes the change on its own. Storing it as well would write it twice
            // and move the revision by two, which a plain IRevisioned document does too in a Fisher dirty-tracked
            // session: the detected change is queued beside the pending Store() rather than replacing it.
            if (tracking != DocumentTracking.DirtyTracking)
            {
                session.Store(loaded);
            }

            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();
        var reloaded = await query.LoadAsync<RevisionedFile>(doc.Id, Ct);
        reloaded!.Version.ShouldBe(2);
        reloaded.BinaryData.ShouldBe(bytes("r2"));
    }

    [Fact]
    public async Task works_with_optimistic_concurrency()
    {
        await storeOptions(opts => opts.Schema.For<VersionedFile>());

        var doc = new VersionedFile { Id = Guid.NewGuid(), Name = "ver", BinaryData = bytes("v1") };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = theStore.LightweightSession())
        {
            var loaded = await session.LoadAsync<VersionedFile>(doc.Id, Ct);
            loaded!.Version.ShouldNotBe(Guid.Empty);
            loaded.BinaryData = bytes("v2");
            session.Store(loaded);
            await session.SaveChangesAsync(Ct);
        }

        (await rawRowAsync<VersionedFile>(doc.Id)).Binary.ShouldBe(bytes("v2"));
    }

    [Fact]
    public async Task works_with_a_string_identity()
    {
        await storeOptions(opts => opts.Schema.For<NamedBlob>());

        var doc = new NamedBlob { Id = "blobs/one", BinaryData = bytes("named") };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(doc);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<NamedBlob>("blobs/one", Ct))!.BinaryData.ShouldBe(bytes("named"));
    }

    [Fact]
    public async Task hierarchies_store_the_payload_on_the_root_table()
    {
        await storeOptions(opts => opts.Schema.For<Attachment>().AddSubClass<ImageAttachment>());

        var image = new ImageAttachment { Id = Guid.NewGuid(), Name = "cat.png", Width = 10, BinaryData = bytes("png") };
        var plain = new Attachment { Id = Guid.NewGuid(), Name = "notes.txt", BinaryData = bytes("txt") };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(image);
            session.Store(plain);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();

        var loadedImage = await query.LoadAsync<ImageAttachment>(image.Id, Ct);
        loadedImage!.Width.ShouldBe(10);
        loadedImage.BinaryData.ShouldBe(bytes("png"));

        var all = await query.Query<Attachment>().OrderBy(x => x.Name).ToListAsync(Ct);
        all.Count.ShouldBe(2);
        all[0].ShouldBeOfType<ImageAttachment>().BinaryData.ShouldBe(bytes("png"));
        all[1].BinaryData.ShouldBe(bytes("txt"));

        (await query.Query<ImageAttachment>().SingleAsync(Ct)).BinaryData.ShouldBe(bytes("png"));
    }

    [Fact]
    public void a_sub_class_cannot_be_binary_under_a_root_that_is_not()
    {
        var ex = Should.Throw<InvalidOperationException>(() =>
        {
            var store = DocumentStore.For(opts =>
            {
                opts.ConnectionString = _database.ConnectionString;
                opts.Schema.For<PlainRoot>().AddSubClass<BinarySubClass>();
            });
            _stores.Add(store);
        });

        ex.Message.ShouldContain(nameof(BinarySubClass));
        ex.Message.ShouldContain(nameof(IBinaryDocument));
    }

    [Fact]
    public async Task include_carries_the_payload_of_the_included_document()
    {
        await storeOptions(opts => opts.Schema.For<FileReference>());

        var file = newFile("included.txt", "included");
        var reference = new FileReference { Id = Guid.NewGuid(), FileId = file.Id };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(file);
            session.Store(reference);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();
        StoredFile? included = null;
        var references = await query.Query<FileReference>()
            .Include<FileReference, StoredFile>(x => x.FileId, x => included = x)
            .ToListAsync(Ct);

        references.Count.ShouldBe(1);
        included.ShouldNotBeNull();
        included.BinaryData.ShouldBe(bytes("included"));
    }

    [Fact]
    public async Task the_column_is_added_to_an_existing_table_by_a_migration()
    {
        // The same table, before its document type implemented IBinaryDocument
        var before = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Schema.For<FileBeforeBinary>().DocumentAlias("migrated_file");
        });
        _stores.Add(before);
        await before.ApplyAllConfiguredChangesToDatabaseAsync(Ct);

        var existingId = Guid.NewGuid();
        await using (var session = before.LightweightSession())
        {
            session.Store(new FileBeforeBinary { Id = existingId, FileName = "old.txt" });
            await session.SaveChangesAsync(Ct);
        }

        var store = DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Schema.For<StoredFile>().DocumentAlias("migrated_file");
        });
        _stores.Add(store);

        var table = store.Options.Schema.MappingFor(typeof(StoredFile)).TableName;
        await store.ApplyAllConfiguredChangesToDatabaseAsync(Ct);
        await store.Database.AssertDatabaseMatchesConfigurationAsync(Ct);

        await using (var conn = new SqliteConnection(_database.ConnectionString))
        {
            await conn.OpenAsync(Ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select type from pragma_table_xinfo('{table.Name}') where name = 'binary_data'";
            (await cmd.ExecuteScalarAsync(Ct)).ShouldBe("BLOB");
        }

        await using (var session = store.LightweightSession())
        {
            var existing = await session.LoadAsync<StoredFile>(existingId, Ct);
            existing!.FileName.ShouldBe("old.txt");
            existing.BinaryData.ShouldBeNull();

            existing.BinaryData = bytes("added later");
            session.Store(existing);
            await session.SaveChangesAsync(Ct);
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<StoredFile>(existingId, Ct))!.BinaryData.ShouldBe(bytes("added later"));
        }
    }

    [Fact]
    public async Task the_mapping_has_the_column_only_for_a_binary_document()
    {
        await storeOptions(opts => opts.Schema.For<FileBeforeBinary>());

        var binary = theStore.Options.Schema.MappingFor(typeof(StoredFile));
        binary.StoresBinaryData.ShouldBeTrue();
        new Fisher.Storage.DocumentTable(binary).HasColumn("binary_data").ShouldBeTrue();

        var plain = theStore.Options.Schema.MappingFor(typeof(FileBeforeBinary));
        plain.StoresBinaryData.ShouldBeFalse();
        new Fisher.Storage.DocumentTable(plain).HasColumn("binary_data").ShouldBeFalse();
    }
}

public record FileSummary(Guid Id, string FileName);

[JsonSerializable(typeof(StoredFile))]
internal partial class BinaryDocumentsJsonContext : JsonSerializerContext;

public class FileBeforeBinary
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
}

public class RevisionedFile : IBinaryDocument, IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
    public int Version { get; set; }
}

public class VersionedFile : IBinaryDocument, IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
    public Guid Version { get; set; }
}

public class NamedBlob : IBinaryDocument
{
    public string Id { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

public class Attachment : IBinaryDocument
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

public class ImageAttachment : Attachment
{
    public int Width { get; set; }
}

public class PlainRoot
{
    public Guid Id { get; set; }
}

public class BinarySubClass : PlainRoot, IBinaryDocument
{
    public byte[]? BinaryData { get; set; }
}

public class FileReference
{
    public Guid Id { get; set; }
    public Guid FileId { get; set; }
}
