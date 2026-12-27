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
