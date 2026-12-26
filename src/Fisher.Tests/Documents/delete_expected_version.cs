using Fisher.Attributes;
using Fisher.Linq;
using JasperFx;
using JasperFx.Metadata;

namespace Fisher.Tests.Documents;

public class GuardedNet : IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

public class GuardedStringNet : IVersioned
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

public class GuardedLongNet : IVersioned
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

public class RevisedNet : IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; }
}

[SoftDeleted]
public class SoftGuardedNet : IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

[SoftDeleted]
public class SoftRevisedNet : IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; }
}

public class TenantGuardedNet : IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

public class UnguardedNet
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public readonly record struct GuardedNetId(Guid Value);

public class StrongGuardedNet : IVersioned
{
    public GuardedNetId Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

public class GuardedTackle : IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid Version { get; set; }
}

public class GuardedSpinner : GuardedTackle
{
    public int Blades { get; set; }
}

/// <summary>
///     fisher#806 (port of marten#6285): <c>DeleteExpectedVersion</c> / <c>DeleteExpectedRevision</c> delete a
///     document only while it is still at the expected Guid version or numeric revision, on Weasel's version-checked
///     delete (weasel#962, <c>SqliteVersionCheckedDeleteDialect</c>). Ported from Marten's
///     <c>delete_expected_version</c> facts by way of Polecat's (polecat#1273).
/// </summary>
/// <remarks>
///     The contract (Jeremy, 2026-12-22): a missing or already-deleted row is a concurrency failure, a soft delete only
///     matches a row that is not deleted yet, and a revision matches on equality only.
/// </remarks>
public class delete_expected_version : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("delete_expected_version");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<GuardedNet>();
            options.Schema.For<GuardedStringNet>();
            options.Schema.For<GuardedLongNet>();
            options.Schema.For<RevisedNet>();
            options.Schema.For<SoftGuardedNet>();
            options.Schema.For<SoftRevisedNet>();
            options.Schema.For<TenantGuardedNet>().MultiTenanted();
            options.Schema.For<UnguardedNet>();
            options.Schema.For<StrongGuardedNet>();
            options.Schema.For<GuardedTackle>().AddSubClass<GuardedSpinner>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<Guid> VersionOf<T>(T document) where T : notnull
    {
        await using var query = _store.QuerySession();
        return (await query.MetadataForAsync(document, Token)).ShouldNotBeNull().Version!.Value;
    }

    private async Task PersistAsync(params object[] documents)
    {
        await using var session = _store.LightweightSession();
        session.StoreObjects(documents);
        await session.SaveChangesAsync(Token);
    }

    [Fact]
    public void the_new_interface_members_have_default_bodies()
    {
        // Added to a public interface in a minor release, so an implementation outside Fisher must still compile
        var methods = typeof(IDocumentOperations).GetMethods()
            .Where(m => m.Name is nameof(IDocumentOperations.DeleteExpectedVersion)
                or nameof(IDocumentOperations.DeleteExpectedRevision))
            .ToArray();

        methods.Length.ShouldBe(12);
        foreach (var method in methods)
        {
            method.IsAbstract.ShouldBeFalse(method.ToString());
            method.IsGenericMethod.ShouldBeTrue(method.ToString());
        }
    }

    [Fact]
    public async Task delete_expected_version_on_a_type_without_concurrency_throws()
    {
        await using var session = _store.LightweightSession();
        var ex = Should.Throw<InvalidOperationException>(() =>
            session.DeleteExpectedVersion(new UnguardedNet { Id = Guid.NewGuid() }, Guid.NewGuid()));
        ex.Message.ShouldContain("DeleteExpectedVersion");
    }

    [Fact]
    public async Task delete_expected_revision_on_a_guid_versioned_type_throws()
    {
        await using var session = _store.LightweightSession();
        var ex = Should.Throw<InvalidOperationException>(() =>
            session.DeleteExpectedRevision(new GuardedNet { Id = Guid.NewGuid() }, 1));
        ex.Message.ShouldContain("DeleteExpectedRevision");
    }

    [Fact]
    public async Task matching_version_deletes_the_document()
    {
        var doc = new GuardedNet { Id = Guid.NewGuid(), Name = "keep-until-delete" };
        await PersistAsync(doc);
        var version = await VersionOf(doc);

        #region sample_fisher_delete_expected_version
        await using (var session = _store.LightweightSession())
        {
            // Deletes the document only if it is still at the version that was read. Otherwise the
            // whole save fails with a ConcurrencyException and nothing is deleted
            session.DeleteExpectedVersion<GuardedNet>(doc.Id, version);

            await session.SaveChangesAsync(Token);
        }
        #endregion

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task stale_version_throws_and_leaves_the_document()
    {
        var doc = new GuardedNet { Id = Guid.NewGuid(), Name = "original" };
        await PersistAsync(doc);
        var version = await VersionOf(doc);

        await using (var session = _store.LightweightSession())
        {
            var loaded = (await session.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull();
            loaded.Name = "changed";
            session.Store(loaded);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<GuardedNet>(doc.Id, version);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull().Name.ShouldBe("changed");
    }

    [Fact]
    public async Task ordinary_delete_still_succeeds_after_a_concurrent_update()
    {
        var doc = new GuardedNet { Id = Guid.NewGuid(), Name = "original" };
        await PersistAsync(doc);

        await using var first = _store.LightweightSession();
        var loaded = (await first.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull();

        await using (var second = _store.LightweightSession())
        {
            var other = (await second.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull();
            other.Name = "from-other";
            second.Store(other);
            await second.SaveChangesAsync(Token);
        }

        first.Delete(loaded);
        await first.SaveChangesAsync(Token);

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task missing_document_throws_concurrency_exception()
    {
        await using var session = _store.LightweightSession();
        session.DeleteExpectedVersion<GuardedNet>(Guid.NewGuid(), Guid.NewGuid());
        await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
    }

    [Fact]
    public async Task entity_overload_deletes_when_the_version_matches()
    {
        var doc = new GuardedNet { Id = Guid.NewGuid(), Name = "by-entity" };
        await PersistAsync(doc);

        await using (var session = _store.LightweightSession())
        {
            var loaded = (await session.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull();
            session.DeleteExpectedVersion(loaded, loaded.Version);
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task matching_revision_deletes_the_document()
    {
        var doc = new RevisedNet { Id = Guid.NewGuid(), Name = "rev" };
        await PersistAsync(doc);
        doc.Version.ShouldBe(1);

        #region sample_fisher_delete_expected_revision
        await using (var session = _store.LightweightSession())
        {
            // Deletes the document only while its revision still equals 1
            session.DeleteExpectedRevision<RevisedNet>(doc.Id, 1);

            await session.SaveChangesAsync(Token);
        }
        #endregion

        await using var query = _store.QuerySession();
        (await query.LoadAsync<RevisedNet>(doc.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task stale_revision_throws_and_leaves_the_document()
    {
        var doc = new RevisedNet { Id = Guid.NewGuid(), Name = "rev" };
        await PersistAsync(doc);

        await using (var session = _store.LightweightSession())
        {
            var loaded = (await session.LoadAsync<RevisedNet>(doc.Id, Token)).ShouldNotBeNull();
            loaded.Name = "next";
            session.UpdateRevision(loaded, 2);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisedNet>(doc.Id, 1);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<RevisedNet>(doc.Id, Token)).ShouldNotBeNull().Name.ShouldBe("next");
    }

    [Fact]
    public async Task soft_delete_with_matching_version_marks_the_row_deleted_without_changing_version()
    {
        var doc = new SoftGuardedNet { Id = Guid.NewGuid(), Name = "soft" };
        await PersistAsync(doc);
        var version = await VersionOf(doc);

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<SoftGuardedNet>(doc.Id, version);
            await session.SaveChangesAsync(Token);
        }

        await using (var query = _store.QuerySession())
        {
            (await query.Query<SoftGuardedNet>().AnyAsync(x => x.Id == doc.Id, Token)).ShouldBeFalse();
            var metadata = (await query.MetadataForAsync(doc, Token)).ShouldNotBeNull();
            metadata.Deleted.ShouldBeTrue();
            metadata.DeletedAt.ShouldNotBeNull();
            metadata.Version.ShouldBe(version);
        }

        // Soft deleting it again is a failure, the same as a stale version
        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<SoftGuardedNet>(doc.Id, version);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }
    }

    [Fact]
    public async Task the_entity_overload_soft_deletes_a_soft_deleted_type()
    {
        var doc = new SoftRevisedNet { Id = Guid.NewGuid(), Name = "soft" };
        await PersistAsync(doc);

        await using (var session = _store.LightweightSession())
        {
            var loaded = (await session.LoadAsync<SoftRevisedNet>(doc.Id, Token)).ShouldNotBeNull();
            session.DeleteExpectedRevision(loaded, 1);
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.MetadataForAsync(doc, Token)).ShouldNotBeNull().Deleted.ShouldBeTrue();
    }

    [Fact]
    public async Task mixed_batch_with_a_revisioned_update_keeps_working()
    {
        var versioned = new GuardedNet { Id = Guid.NewGuid(), Name = "gone" };
        var revisioned = new RevisedNet { Id = Guid.NewGuid(), Name = "one" };
        await PersistAsync(versioned, revisioned);
        var version = await VersionOf(versioned);

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<GuardedNet>(versioned.Id, version);
            revisioned.Name = "two";
            session.UpdateRevision(revisioned, 2);
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedNet>(versioned.Id, Token)).ShouldBeNull();
        (await query.LoadAsync<RevisedNet>(revisioned.Id, Token)).ShouldNotBeNull().Name.ShouldBe("two");
        (await query.MetadataForAsync(revisioned, Token)).ShouldNotBeNull().Revision.ShouldBe(2);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public async Task a_revision_is_matched_on_equality(long expected)
    {
        var doc = new RevisedNet { Id = Guid.NewGuid(), Name = "rev" };
        await PersistAsync(doc);

        // Stored at revision 1: neither a later nor an earlier expected revision matches
        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedRevision<RevisedNet>(doc.Id, expected);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<RevisedNet>(doc.Id, Token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_soft_deleted_row_is_refused_by_the_revision_check_too()
    {
        var doc = new SoftRevisedNet { Id = Guid.NewGuid(), Name = "rev" };
        await PersistAsync(doc);

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedRevision<SoftRevisedNet>(doc.Id, 1);
            await session.SaveChangesAsync(Token);
        }

        await using (var query = _store.QuerySession())
        {
            var metadata = (await query.MetadataForAsync(doc, Token)).ShouldNotBeNull();
            metadata.Deleted.ShouldBeTrue();
            metadata.Revision.ShouldBe(1);
        }

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedRevision<SoftRevisedNet>(doc.Id, 1);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }
    }

    [Fact]
    public async Task a_failed_check_rolls_back_the_rest_of_the_unit_of_work()
    {
        var doc = new GuardedNet { Id = Guid.NewGuid(), Name = "original" };
        await PersistAsync(doc);

        var bystander = new GuardedNet { Id = Guid.NewGuid(), Name = "bystander" };
        await using (var session = _store.LightweightSession())
        {
            session.Store(bystander);
            session.DeleteExpectedVersion<GuardedNet>(doc.Id, Guid.NewGuid());
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull();
        (await query.LoadAsync<GuardedNet>(bystander.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task the_check_is_scoped_to_the_tenant_on_a_conjoined_table()
    {
        var id = Guid.NewGuid();
        foreach (var tenant in new[] { "red", "blue" })
        {
            await using var session = _store.LightweightSession(tenant);
            session.Store(new TenantGuardedNet { Id = id, Name = tenant });
            await session.SaveChangesAsync(Token);
        }

        Guid redVersion, blueVersion;
        await using (var red = _store.QuerySession("red"))
        {
            redVersion = (await red.LoadAsync<TenantGuardedNet>(id, Token)).ShouldNotBeNull().Version;
        }

        await using (var blue = _store.QuerySession("blue"))
        {
            blueVersion = (await blue.LoadAsync<TenantGuardedNet>(id, Token)).ShouldNotBeNull().Version;
        }

        redVersion.ShouldNotBe(blueVersion);

        // blue's version does not match red's row
        await using (var session = _store.LightweightSession("red"))
        {
            session.DeleteExpectedVersion<TenantGuardedNet>(id, blueVersion);
            await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Token));
        }

        // red's own version deletes red's row only, here through a tenant scope of another tenant's session
        await using (var session = _store.LightweightSession("blue"))
        {
            session.ForTenant("red").DeleteExpectedVersion<TenantGuardedNet>(id, redVersion);
            await session.SaveChangesAsync(Token);
        }

        await using (var red = _store.QuerySession("red"))
        {
            (await red.LoadAsync<TenantGuardedNet>(id, Token)).ShouldBeNull();
        }

        await using var stillBlue = _store.QuerySession("blue");
        (await stillBlue.LoadAsync<TenantGuardedNet>(id, Token)).ShouldNotBeNull().Name.ShouldBe("blue");
    }

    [Fact]
    public async Task object_string_long_and_int_id_overloads()
    {
        var guidDoc = new GuardedNet { Id = Guid.NewGuid(), Name = "guid" };
        var stringDoc = new GuardedStringNet { Id = "s-" + Guid.NewGuid(), Name = "string" };
        var longDoc = new GuardedLongNet { Name = "long" };
        var intDoc = new GuardedLongNet { Name = "int" };
        await PersistAsync(guidDoc, stringDoc, longDoc, intDoc);
        intDoc.Id.ShouldBeLessThan(int.MaxValue);

        var guidVersion = await VersionOf(guidDoc);
        var stringVersion = await VersionOf(stringDoc);
        var longVersion = await VersionOf(longDoc);
        var intVersion = await VersionOf(intDoc);

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<GuardedNet>((object)guidDoc.Id, guidVersion);
            session.DeleteExpectedVersion<GuardedStringNet>(stringDoc.Id, stringVersion);
            session.DeleteExpectedVersion<GuardedLongNet>(longDoc.Id, longVersion);

            // As Delete<T>(int) does, an int id is accepted for a long-keyed document
            session.DeleteExpectedVersion<GuardedLongNet>((int)intDoc.Id, intVersion);
            await session.SaveChangesAsync(Token);
        }

        await using var after = _store.QuerySession();
        (await after.LoadAsync<GuardedNet>(guidDoc.Id, Token)).ShouldBeNull();
        (await after.LoadAsync<GuardedStringNet>(stringDoc.Id, Token)).ShouldBeNull();
        (await after.LoadAsync<GuardedLongNet>(longDoc.Id, Token)).ShouldBeNull();
        (await after.LoadAsync<GuardedLongNet>(intDoc.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task two_version_checked_deletes_in_one_save()
    {
        // Character-identical SQL back to back: the second reuses the first's prepared command (fisher#171), so
        // this is the shape that proves the parameters move across correctly
        var first = new GuardedNet { Id = Guid.NewGuid(), Name = "first" };
        var second = new GuardedNet { Id = Guid.NewGuid(), Name = "second" };
        await PersistAsync(first, second);

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<GuardedNet>(first.Id, await VersionOf(first));
            session.DeleteExpectedVersion<GuardedNet>(second.Id, await VersionOf(second));
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.LoadManyAsync<GuardedNet>(Token, first.Id, second.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_strong_typed_id_is_deleted_by_its_wrapper_or_its_value()
    {
        var byWrapper = new StrongGuardedNet { Id = new GuardedNetId(Guid.NewGuid()), Name = "wrapper" };
        var byValue = new StrongGuardedNet { Id = new GuardedNetId(Guid.NewGuid()), Name = "value" };
        await PersistAsync(byWrapper, byValue);

        await using (var session = _store.LightweightSession())
        {
            session.DeleteExpectedVersion<StrongGuardedNet>((object)byWrapper.Id, await VersionOf(byWrapper));
            session.DeleteExpectedVersion<StrongGuardedNet>(byValue.Id.Value, await VersionOf(byValue));
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<StrongGuardedNet, GuardedNetId>(byWrapper.Id, Token)).ShouldBeNull();
        (await query.LoadAsync<StrongGuardedNet, GuardedNetId>(byValue.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task a_sub_class_is_deleted_from_the_hierarchy_table()
    {
        var spinner = new GuardedSpinner { Id = Guid.NewGuid(), Name = "spinner", Blades = 2 };
        await PersistAsync(spinner);

        await using (var session = _store.LightweightSession())
        {
            var loaded = (await session.LoadAsync<GuardedSpinner>(spinner.Id, Token)).ShouldNotBeNull();
            session.DeleteExpectedVersion(loaded, loaded.Version);
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<GuardedTackle>(spinner.Id, Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task a_tracked_session_forgets_the_deleted_document(string kind)
    {
        var doc = new GuardedNet { Id = Guid.NewGuid(), Name = "tracked" };
        await PersistAsync(doc);

        await using var tracked = kind == "identity" ? _store.IdentitySession() : _store.DirtyTrackedSession();
        var loaded = (await tracked.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldNotBeNull();

        tracked.DeleteExpectedVersion(loaded, loaded.Version);
        await tracked.SaveChangesAsync(Token);

        (await tracked.LoadAsync<GuardedNet>(doc.Id, Token)).ShouldBeNull();
    }
}
