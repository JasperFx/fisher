using Fisher.Linq;
using Fisher.Patching;
using JasperFx.Events;
using Fisher.Linq.SoftDeletes;
using JasperFx;

namespace Fisher.Tests.Documents;

/// <summary>
///     Patching — fisher#35.
/// </summary>
/// <remarks>
///     The cases that carry weight are the absent-member ones. <c>json_extract</c> of a missing key is
///     SQL NULL, so an increment without <c>coalesce</c> silently nulls the member and an append to a
///     missing array has to create it. Everything else is the happy path.
/// </remarks>
public class patching_documents : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("patching");
    private DocumentStore _store = null!;
    private readonly Guid _frodo = Guid.NewGuid();
    private readonly Guid _sam = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            o.Schema.For<Angler>().Duplicate(x => x.Catches);
            o.Schema.For<Guarded>().UseOptimisticConcurrency();
            o.Schema.For<Gone>().SoftDeleted();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
        await Reseed();
    }

    private async Task Reseed()
    {
        await using var session = _store.LightweightSession();
        session.Store(new Angler
        {
            Id = _frodo, Name = "Frodo", Catches = 3, Fee = 12.5m,
            Flies = ["dun", "olive"], Home = new Water { Name = "Brandywine" },
            Mixed = [1, null, true, false, "keep"]
        });
        session.Store(new Angler { Id = _sam, Name = "Sam", Catches = 9, Flies = [] });
        await session.SaveChangesAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<Angler> Reload(Guid id)
    {
        await using var session = _store.LightweightSession();
        return (await session.LoadAsync<Angler>(id, Token))!;
    }

    // ---- the operations ----

    [Fact]
    public async Task set_a_member_and_a_nested_one()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Set(x => x.Name, "Mr Underhill")
                .Set(x => x.Home.Name, "Withywindle");
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Name.ShouldBe("Mr Underhill");
        angler.Home.Name.ShouldBe("Withywindle");
    }

    /// <summary>
    ///     A value goes in through the store's serializer, not through fisher#34's column conversions —
    ///     it lands inside <c>data</c>, so it must match what a full write would have produced.
    /// </summary>
    [Fact]
    public async Task set_values_of_every_shape()
    {
        var landed = new DateTimeOffset(2026, 8, 8, 9, 0, 0, TimeSpan.Zero);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Set(x => x.Fee, 99.25m)
                .Set(x => x.LandedAt, landed)
                .Set(x => x.Home, new Water { Name = "Sea" })
                .Set(x => x.Flies, ["nymph"]);
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Fee.ShouldBe(99.25m);
        angler.LandedAt.ShouldBe(landed);
        angler.Home.Name.ShouldBe("Sea");
        angler.Flies.ShouldBe(["nymph"]);
    }

    [Fact]
    public async Task increment()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Increment(x => x.Catches, 4);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Catches.ShouldBe(7);
    }

    /// <summary>
    ///     Without <c>coalesce</c> this is <c>NULL + 5</c>, so the member silently becomes null rather
    ///     than 5 — and only for documents whose key is absent or null.
    /// </summary>
    /// <remarks>
    ///     The member is <c>int?</c> deliberately. A non-nullable <c>int</c> serializes as 0 rather
    ///     than being absent, so the test would pass with or without the coalesce — which is what the
    ///     first version of it did.
    /// </remarks>
    [Fact]
    public async Task increment_an_absent_member()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Increment(x => x.Untouched, 5);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Untouched.ShouldBe(5);
    }

    [Fact]
    public async Task append_and_append_if_not_exists()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Append(x => x.Flies, "sedge")
                .AppendIfNotExists(x => x.Flies, "dun")
                .AppendIfNotExists(x => x.Flies, "hopper");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["dun", "olive", "sedge", "hopper"]);
    }

    [Fact]
    public async Task append_to_an_empty_array()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam).Append(x => x.Flies, "first");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_sam)).Flies.ShouldBe(["first"]);
    }

    [Fact]
    public async Task remove_all_takes_every_match()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Append(x => x.Flies, "dun");
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Remove(x => x.Flies, "dun", RemoveAction.RemoveAll);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["olive"]);
    }

    /// <summary>
    ///     The shared interface's default (fisher#465). Fisher 1.x only ever removed every match.
    /// </summary>
    [Fact]
    public async Task remove_takes_the_first_match_by_default()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Append(x => x.Flies, "dun");
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Remove(x => x.Flies, "dun");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["olive", "dun"]);
    }

    /// <summary>
    ///     marten#6406's ruling, which Fisher already followed: the predicate form honours <c>RemoveFirst</c> (the
    ///     default, as for the value form) and <c>RemoveAll</c> exactly as the value form does.
    /// </summary>
    [Fact]
    public async Task remove_by_predicate()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Append(x => x.Spots, new Spot { Name = "Brandywine" })
                .Append(x => x.Spots, new Spot { Name = "Withywindle" })
                .Append(x => x.Spots, new Spot { Name = "Brandywine" });
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Remove(x => x.Spots, w => w.Name == "Brandywine");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Spots.Select(x => x.Name).ShouldBe(["Withywindle", "Brandywine"]);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Remove(x => x.Spots, w => w.Name == "Brandywine", RemoveAction.RemoveAll);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Spots.Select(x => x.Name).ShouldBe(["Withywindle"]);
    }

    [Fact]
    public async Task append_and_insert_if_not_exists_by_predicate()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .AppendIfNotExists(x => x.Spots, new Spot { Name = "Brandywine" }, w => w.Name == "Brandywine")
                .AppendIfNotExists(x => x.Spots, new Spot { Name = "Brandywine", Depth = 9 }, w => w.Name == "Brandywine")
                .InsertIfNotExists(x => x.Spots, new Spot { Name = "Withywindle" }, w => w.Name == "Withywindle", 0)
                .InsertIfNotExists(x => x.Spots, new Spot { Name = "Withywindle" }, w => w.Name == "Withywindle", 0);
            await session.SaveChangesAsync(Token);
        }

        var spots = (await Reload(_frodo)).Spots;
        spots.Select(x => x.Name).ShouldBe(["Withywindle", "Brandywine"]);
        spots[1].Depth.ShouldBe(0);
    }

    [Fact]
    public async Task insert_if_not_exists_by_value()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .InsertIfNotExists(x => x.Flies, "dun", 0)
                .InsertIfNotExists(x => x.Flies, "first", 0)
                .InsertIfNotExists(x => x.Flies, "last");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["first", "dun", "olive", "last"]);
    }

    /// <summary>
    ///     fisher#799: <c>Increment</c> on one entry of a dictionary member, by a constant key, a captured key and a
    ///     Guid key, and an absent entry starts from zero. It used to be refused: a patch target had to be a member.
    /// </summary>
    [Fact]
    public async Task increment_a_dictionary_entry()
    {
        var spot = Guid.NewGuid();
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Append(x => x.Licences, "shire", 1);
            await session.SaveChangesAsync(Token);
        }

        var key = "bree.land";
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Increment(x => x.Licences["shire"])
                .Increment(x => x.Licences[key], 5)
                .Increment(x => x.CatchesBySpot[spot], 2);
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Licences.ShouldBe(new Dictionary<string, int> { ["shire"] = 2, ["bree.land"] = 5 });
        angler.CatchesBySpot[spot].ShouldBe(2);
    }

    [Fact]
    public async Task dictionary_append_and_remove()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Append(x => x.Licences, "shire", 1)
                .Append(x => x.Licences, "bree.land", 2)
                .AppendIfNotExists(x => x.Licences, "shire", 99)
                .AppendIfNotExists(x => x.Licences, "rivendell", 3);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Licences.ShouldBe(new Dictionary<string, int>
        {
            ["shire"] = 1, ["bree.land"] = 2, ["rivendell"] = 3
        });

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Remove(x => x.Licences, "bree.land");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Licences.Keys.ShouldBe(["shire", "rivendell"], ignoreOrder: true);
    }

    [Fact]
    public async Task set_and_delete_relative_to_a_parent()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Set("name", x => x.Home, "Withywindle");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Home.Name.ShouldBe("Withywindle");

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Delete("name", x => x.Home);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Home.Name.ShouldBe("");
    }

    [Fact]
    public async Task increment_a_float()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Increment(x => x.Weight, 1.5f);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Weight.ShouldBe(1.5f);
    }

    // ---- Insert at an index, and what the rebuild has to preserve (fisher#52) ----

    [Fact]
    public async Task insert_at_the_front_the_middle_and_the_end()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "first", 0);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["first", "dun", "olive"]);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "middle", 2);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["first", "dun", "middle", "olive"]);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "last", 4);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["first", "dun", "middle", "olive", "last"]);
    }

    /// <summary>
    ///     Past the end appends rather than throwing: a patch does not read the document, so there is
    ///     no length to check without the round trip patching exists to avoid.
    /// </summary>
    /// <summary>
    ///     The shared interface's meaning of no index, which is Marten's (fisher#465). Fisher 1.x inserted
    ///     at the front.
    /// </summary>
    [Fact]
    public async Task insert_with_no_index_appends()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "last");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["dun", "olive", "last"]);
    }

    [Fact]
    public async Task insert_past_the_end_appends()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "way out", 99);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["dun", "olive", "way out"]);
    }

    [Fact]
    public async Task insert_into_an_empty_array()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam).Insert(x => x.Flies, "only", 3);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_sam)).Flies.ShouldBe(["only"]);
    }

    /// <summary>
    ///     fisher#802 (marten#6407, polecat#1267): a Remove from a member the stored document does not have leaves the
    ///     document unchanged, the member still absent, for both remove actions and the value and predicate forms. It
    ///     used to rebuild the array from nothing and write an empty one there.
    /// </summary>
    [Fact]
    public async Task remove_from_an_absent_member_leaves_it_absent()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Delete(x => x.Flies).Delete(x => x.Spots);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Remove(x => x.Flies, "dun")
                .Remove(x => x.Flies, "olive", RemoveAction.RemoveAll)
                .Remove(x => x.Spots, s => s.Name == "Brandywine")
                .Remove(x => x.Spots, s => s.Depth > 1, RemoveAction.RemoveAll);
            await session.SaveChangesAsync(Token);
        }

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "select json_type(data, '$.flies'), json_type(data, '$.spots') from fi_doc_angler where id = $id";
        command.Parameters.AddWithValue("$id", _frodo.ToString());
        await using var reader = await command.ExecuteReaderAsync(Token);
        (await reader.ReadAsync(Token)).ShouldBeTrue();
        reader.IsDBNull(0).ShouldBeTrue();
        reader.IsDBNull(1).ShouldBeTrue();
    }

    /// <summary>
    ///     A member the stored document has no key for at all, which is the case
    ///     <c>json_extract</c> answers with SQL NULL — <c>json_each</c> over that yields no rows, so the
    ///     rebuild produces the one-element array.
    /// </summary>
    [Fact]
    public async Task insert_into_an_absent_member()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Delete(x => x.Flies);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "reborn");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["reborn"]);
    }

    [Fact]
    public async Task insert_into_an_array_of_objects()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Insert(x => x.Mixed, new Water { Name = "Withywindle" }, 1);
            await session.SaveChangesAsync(Token);
        }

        // A naive rebuild re-quotes an object as a string; this is what says it did not.
        (await MixedJson(_frodo)).ShouldBe("""[1,{"name":"Withywindle"},null,true,false,"keep"]""");
    }

    /// <summary>
    ///     The two things the rebuild has to carry that no single-typed array can show: a JSON boolean,
    ///     which SQLite hands back as an integer, and a JSON null, which comes back as SQL NULL.
    /// </summary>
    [Fact]
    public async Task the_rebuild_keeps_booleans_and_nulls()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Insert(x => x.Mixed, 42, 5);
            await session.SaveChangesAsync(Token);
        }

        (await MixedJson(_frodo)).ShouldBe("""[1,null,true,false,"keep",42]""");

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Remove(x => x.Mixed, "keep");
            await session.SaveChangesAsync(Token);
        }

        // Without the type-keyed element expression the booleans come back as 1 and 0; without the
        // NULL-safe comparison the null is dropped along with the element actually named.
        (await MixedJson(_frodo)).ShouldBe("[1,null,true,false,42]");
    }

    [Fact]
    public void a_negative_index_is_refused()
    {
        using var session = _store.LightweightSession();

        Should.Throw<ArgumentOutOfRangeException>(() =>
            session.Patch<Angler>(_frodo).Insert(x => x.Flies, "nowhere", -1));
    }

    /// <summary>The stored array, byte-exact, without deserializing it into <c>JsonElement</c>s.</summary>
    private async Task<string> MixedJson(Guid id)
    {
        await using var session = _store.LightweightSession();
        var json = await session.LoadJsonAsync<Angler>(id, Token);

        var start = json!.IndexOf("\"mixed\":", StringComparison.Ordinal) + "\"mixed\":".Length;
        var depth = 0;

        for (var i = start; i < json.Length; i++)
        {
            if (json[i] == '[') depth++;
            if (json[i] == ']' && --depth == 0) return json[start..(i + 1)];
        }

        throw new InvalidOperationException($"No 'mixed' array in {json}");
    }

    [Fact]
    public async Task delete_and_rename()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Delete(x => x.Fee);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Fee.ShouldBe(0m);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Rename("name", x => x.Nickname);
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Nickname.ShouldBe("Frodo");
        angler.Name.ShouldBe("");
    }

    [Fact]
    public async Task duplicate_copies_the_stored_value_to_every_destination()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Duplicate(x => x.Name, x => x.Nickname);
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Name.ShouldBe("Frodo");
        angler.Nickname.ShouldBe("Frodo");

        // Set then Duplicate is the Fisher 1.x Duplicate(source, value, destinations): the copy reads the
        // accumulated expression, so it sees the value the Set just wrote.
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Set(x => x.Name, "Ring-bearer")
                .Duplicate(x => x.Name, x => x.Nickname);
            await session.SaveChangesAsync(Token);
        }

        angler = await Reload(_frodo);
        angler.Name.ShouldBe("Ring-bearer");
        angler.Nickname.ShouldBe("Ring-bearer");
    }

    // ---- composition ----

    /// <summary>
    ///     Steps that read what they change read the accumulated expression, not the bare column, so a
    ///     chain sees its own earlier work.
    /// </summary>
    [Fact]
    public async Task chained_steps_compose_in_one_statement()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Increment(x => x.Catches, 1)
                .Increment(x => x.Catches, 1)
                .Append(x => x.Flies, "a")
                .AppendIfNotExists(x => x.Flies, "a");
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Catches.ShouldBe(5);
        angler.Flies.ShouldBe(["dun", "olive", "a"]);
    }

    [Fact]
    public async Task patch_by_predicate_touches_every_match()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(x => x.Catches > 0).Increment(x => x.Catches, 10);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Catches.ShouldBe(13);
        (await Reload(_sam)).Catches.ShouldBe(19);
    }

    [Fact]
    public async Task a_patch_commits_with_the_rest_of_the_unit_of_work()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Increment(x => x.Catches, 1);
            session.Store(new Angler { Id = Guid.NewGuid(), Name = "Merry" });
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Catches.ShouldBe(4);

        await using var check = _store.LightweightSession();
        (await check.Query<Angler>().CountAsync(Token)).ShouldBe(3);
    }

    // ---- the metadata a patch has to maintain ----

    /// <summary>
    ///     fisher#2's dividend: a duplicated field is a <c>VIRTUAL</c> generated column over
    ///     <c>data</c>, so it follows a patch with nothing to refresh. Marten and Polecat must update
    ///     theirs inside the patch SQL.
    /// </summary>
    [Fact]
    public async Task a_duplicated_column_follows_a_patch_with_no_refresh()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Set(x => x.Catches, 42);
            await session.SaveChangesAsync(Token);
        }

        await using var check = _store.LightweightSession();

        // Queried through the duplicated column, not through json_extract.
        (await check.Query<Angler>().Where(x => x.Catches == 42).CountAsync(Token)).ShouldBe(1);
    }

    /// <summary>
    ///     The version is not in the JSON, so nothing about the json1 expression moves it. Without the
    ///     explicit assignment an optimistic-concurrency type would silently stop seeing patched writes.
    /// </summary>
    [Fact]
    public async Task a_patch_moves_the_version_and_the_timestamp()
    {
        var id = Guid.NewGuid();

        await using (var session = _store.LightweightSession())
        {
            session.Store(new Guarded { Id = id, Label = "one" });
            await session.SaveChangesAsync(Token);
        }

        var before = await VersionAndModified(id);

        await Task.Delay(20, Token);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Guarded>(id).Set(x => x.Label, "two");
            await session.SaveChangesAsync(Token);
        }

        var after = await VersionAndModified(id);

        after.Version.ShouldNotBe(before.Version);
        after.Modified.ShouldBeGreaterThan(before.Modified);
    }

    private async Task<(string Version, string Modified)> VersionAndModified(Guid id)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "select guid_version, last_modified from fi_doc_guarded where id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(Token);
        await reader.ReadAsync(Token);

        return (reader.GetString(0), reader.GetString(1));
    }

    /// <summary>
    ///     A soft-deleted row is not there as far as every other read is concerned, so a patch must not
    ///     reach one either.
    /// </summary>
    [Fact]
    public async Task a_patch_does_not_reach_a_soft_deleted_document()
    {
        var id = Guid.NewGuid();

        await using (var session = _store.LightweightSession())
        {
            session.Store(new Gone { Id = id, Label = "here" });
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Delete<Gone>(id);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Gone>(id).Set(x => x.Label, "changed");
            await session.SaveChangesAsync(Token);
        }

        await using var check = _store.LightweightSession();
        var row = await check.Query<Gone>().MaybeDeleted().Where(x => x.Id == id).SingleAsync(Token);
        row!.Label.ShouldBe("here");
    }

    [Fact]
    public async Task an_empty_patch_does_nothing()
    {
        await using var session = _store.LightweightSession();
        session.Patch<Angler>(_frodo);

        await Should.NotThrowAsync(() => session.SaveChangesAsync(Token));

        (await Reload(_frodo)).Catches.ShouldBe(3);
    }

    // ---- Marten parity (the 2026-12-25 sweep) ----

    private async Task SetRawJsonNull(Guid id, string member)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"update fi_doc_angler set data = json_set(data, '$.{member}', json('null')) where id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        (await command.ExecuteNonQueryAsync(Token)).ShouldBe(1);
    }

    private async Task<string?> RawJsonType(Guid id, string path)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select json_type(data, '{path}') from fi_doc_angler where id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        var value = await command.ExecuteScalarAsync(Token);
        return value is DBNull or null ? null : (string)value;
    }

    /// <summary>
    ///     marten#6384 parity: adding to a list the stored document holds as a JSON <c>null</c> (a serializer that
    ///     writes nulls) starts the list, every way of adding. Polecat left it null for the append forms.
    /// </summary>
    [Theory]
    [InlineData("append")]
    [InlineData("append-if-not-exists")]
    [InlineData("insert")]
    [InlineData("insert-at-zero")]
    [InlineData("insert-if-not-exists")]
    public async Task adding_to_a_list_stored_as_json_null_starts_the_list(string how)
    {
        await SetRawJsonNull(_frodo, "flies");
        (await RawJsonType(_frodo, "$.flies")).ShouldBe("null");

        await using (var session = _store.LightweightSession())
        {
            var patch = session.Patch<Angler>(_frodo);
            _ = how switch
            {
                "append" => patch.Append(x => x.Flies, "wulff"),
                "append-if-not-exists" => patch.AppendIfNotExists(x => x.Flies, "wulff"),
                "insert" => patch.Insert(x => x.Flies, "wulff"),
                "insert-at-zero" => patch.Insert(x => x.Flies, "wulff", 0),
                "insert-if-not-exists" => patch.InsertIfNotExists(x => x.Flies, "wulff"),
                _ => throw new ArgumentOutOfRangeException(nameof(how))
            };
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Flies.ShouldBe(["wulff"]);
    }

    /// <summary>
    ///     marten#6383 parity: the default <c>RemoveFirst</c> removes only the first match of a repeated string and of
    ///     a repeated object, and <c>RemoveAll</c> every one. (<c>remove_takes_the_first_match_by_default</c> covers the
    ///     shape the shared fact does.)
    /// </summary>
    [Fact]
    public async Task remove_first_takes_only_the_first_repeated_string_or_object()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam)
                .Set(x => x.Flies, ["dun", "olive", "dun", "dun"])
                .Set(x => x.Spots, [new Spot { Name = "Pool", Depth = 2 }, new Spot { Name = "Run", Depth = 1 },
                    new Spot { Name = "Pool", Depth = 2 }]);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam)
                .Remove(x => x.Flies, "dun")
                .Remove(x => x.Spots, new Spot { Name = "Pool", Depth = 2 });
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_sam);
        angler.Flies.ShouldBe(["olive", "dun", "dun"]);
        angler.Spots.Select(x => x.Name).ShouldBe(["Run", "Pool"]);

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam).Remove(x => x.Flies, "dun", RemoveAction.RemoveAll);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_sam)).Flies.ShouldBe(["olive"]);
    }

    /// <summary>
    ///     marten#6437 parity: a Rename or Duplicate whose source the stored document does not hold (a member never
    ///     written, or one under an absent parent) does not fail the save, and the rest of the unit of work commits.
    ///     Marten set <c>data</c> to NULL and failed the whole save with a not-null violation.
    /// </summary>
    [Fact]
    public async Task rename_or_duplicate_of_an_absent_source_leaves_the_document_and_saves_the_rest()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo).Delete(x => x.Nickname).Delete(x => x.Home);
            await session.SaveChangesAsync(Token);
        }

        var bystander = Guid.NewGuid();
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_frodo)
                .Rename("neverWritten", x => x.Nickname)
                .Duplicate(x => x.Home.Name, x => x.Nickname);
            session.Store(new Angler { Id = bystander, Name = "Pippin" });
            await session.SaveChangesAsync(Token);
        }

        var angler = await Reload(_frodo);
        angler.Name.ShouldBe("Frodo");
        angler.Catches.ShouldBe(3);
        (await Reload(bystander)).Name.ShouldBe("Pippin");
    }

    /// <summary>
    ///     marten#6438 parity: a patch through a dictionary key holding a <c>.</c> addresses that entry. Marten split the
    ///     key at the dot and silently changed nothing. <c>increment_a_dictionary_entry</c> and
    ///     <c>dictionary_append_and_remove</c> already reach a dotted key; this adds a key of two dotted segments, and
    ///     that a <c>Set</c> through an entry, which Fisher does not translate, is refused rather than ignored.
    /// </summary>
    [Fact]
    public async Task a_dictionary_key_holding_a_dot_is_patched()
    {
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam).Set(x => x.Licences, new Dictionary<string, int> { ["north.east"] = 1, ["west"] = 5 });
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam).Increment(x => x.Licences["north.east"], 2);
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_sam)).Licences.ShouldBe(new Dictionary<string, int> { ["north.east"] = 3, ["west"] = 5 });

        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(_sam).Remove(x => x.Licences, "north.east");
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_sam)).Licences.ShouldBe(new Dictionary<string, int> { ["west"] = 5 });

        await using var refused = _store.LightweightSession();
        Should.Throw<BadLinqExpressionException>(() => refused.Patch<Angler>(_sam).Set(x => x.Licences["north.east"], 10));
    }

    /// <summary>
    ///     marten#6361 parity: an empty patch by a where clause is a no-op too, and the rest of the unit of work commits.
    ///     <c>an_empty_patch_does_nothing</c> covers the by-id form.
    /// </summary>
    [Fact]
    public async Task an_empty_patch_by_a_where_clause_does_nothing_and_saves_the_rest()
    {
        var bystander = Guid.NewGuid();
        await using (var session = _store.LightweightSession())
        {
            session.Patch<Angler>(x => x.Catches > 0);
            session.Patch<Angler>(_frodo);
            session.Store(new Angler { Id = bystander, Name = "Merry" });
            await session.SaveChangesAsync(Token);
        }

        (await Reload(_frodo)).Catches.ShouldBe(3);
        (await Reload(bystander)).Name.ShouldBe("Merry");
    }

    public class Water
    {
        public string Name { get; set; } = "";
    }

    public class Spot
    {
        public string Name { get; set; } = "";
        public int Depth { get; set; }
    }

    public class Angler
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Nickname { get; set; } = "";
        public int Catches { get; set; }
        /// <summary>
        ///     Nullable so it serializes as JSON <c>null</c>, which <c>json_extract</c> returns as SQL
        ///     NULL — the shape an increment has to survive. A non-nullable int would serialize as 0
        ///     and the test would pass with or without the coalesce.
        /// </summary>
        public int? Untouched { get; set; }
        public decimal Fee { get; set; }
        public DateTimeOffset LandedAt { get; set; }
        public string[] Flies { get; set; } = [];

        /// <summary>
        ///     Deliberately mixed, and read back as raw JSON rather than deserialized. SQLite has no
        ///     boolean and json_each hands a JSON <c>true</c> back as the integer 1, so a rebuild that
        ///     went through the value alone would turn it into a number — and a JSON <c>null</c> reads
        ///     back as SQL NULL, which a <c>&lt;&gt;</c> filter drops silently. An array of one type
        ///     cannot see either.
        /// </summary>
        public object?[] Mixed { get; set; } = [];

        public Water Home { get; set; } = new();

        public List<Spot> Spots { get; set; } = [];

        public Dictionary<string, int> Licences { get; set; } = [];

        public Dictionary<Guid, int> CatchesBySpot { get; set; } = [];

        public float Weight { get; set; }
    }

    public class Guarded
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = "";
    }

    public class Gone
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = "";
    }
}
