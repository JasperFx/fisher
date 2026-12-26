using Fisher.Attributes;
using JasperFx;

namespace Fisher.Tests.Documents;

public class ForgottenNet
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

[SoftDeleted]
public class ForgottenSoftNet
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public class ForgottenStringNet
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public class ForgottenIntNet
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public class ForgottenLongNet
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public class ForgottenTenantNet
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>
///     fisher#809 (a Polecat parity check): a document deleted in an identity-map or dirty-tracked session is gone from
///     that same session once the delete is saved. Polecat handed the cached instance back after the delete; Marten and
///     Fisher eject it in <c>Delete</c> / <c>HardDelete</c>.
/// </summary>
/// <remarks>
///     <para>
///         Every read-back is in the <b>same</b> session, which is the whole point:
///         <c>session_tracking.deleting_a_changed_document_by_id_does_not_resurrect_it</c> reads through a new session
///         and would still pass with the eject dropped.
///     </para>
///     <para>
///         The strong-typed facts found a real gap: <c>Delete&lt;T&gt;(Guid)</c> and its siblings cast the storage to
///         <c>IDocumentStorage&lt;T, Guid&gt;</c>, and a strong-typed id's storage is keyed by the wrapper, so the
///         call threw <see cref="InvalidCastException" /> before anything was queued.
///     </para>
/// </remarks>
public class identity_map_forgets_deleted_documents : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("forget_deleted");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<ForgottenNet>();
            options.Schema.For<ForgottenSoftNet>();
            options.Schema.For<ForgottenStringNet>();
            options.Schema.For<ForgottenIntNet>();
            options.Schema.For<ForgottenLongNet>();
            options.Schema.For<ForgottenTenantNet>().MultiTenanted();
            options.Schema.For<TaggedRod>();
            options.Schema.For<Swivel>();
            options.Schema.For<Hook>();
            options.Schema.For<Spoon>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IDocumentSession OpenSession(string kind, string? tenantId = null) => kind switch
    {
        "identity" => _store.IdentitySession(tenantId),
        "dirty" => _store.DirtyTrackedSession(tenantId),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    private async Task PersistAsync(object document, string? tenantId = null)
    {
        await using var session = _store.LightweightSession(tenantId);
        session.StoreObjects([document]);
        await session.SaveChangesAsync(Token);
    }

    private static void DeleteNet<T>(IDocumentOperations session, T document, Guid id, string how) where T : notnull
    {
        switch (how)
        {
            case "delete-document":
                session.Delete(document);
                break;
            case "delete-id":
                session.Delete<T>(id);
                break;
            case "hard-delete-document":
                session.HardDelete(document);
                break;
            case "hard-delete-id":
                session.HardDelete<T>(id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    public static TheoryData<string, string> SessionsAndDeletes()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "identity", "dirty" })
        {
            foreach (var how in new[] { "delete-document", "delete-id", "hard-delete-document", "hard-delete-id" })
            {
                data.Add(kind, how);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SessionsAndDeletes))]
    public async Task a_deleted_document_is_not_loaded_again_by_the_same_session(string kind, string how)
    {
        var net = new ForgottenNet { Id = Guid.NewGuid(), Name = "Landing" };
        await PersistAsync(net);

        await using var session = OpenSession(kind);
        var loaded = (await session.LoadAsync<ForgottenNet>(net.Id, Token)).ShouldNotBeNull();

        DeleteNet(session, loaded, net.Id, how);
        await session.SaveChangesAsync(Token);

        (await session.LoadAsync<ForgottenNet>(net.Id, Token)).ShouldBeNull();
        (await session.LoadManyAsync<ForgottenNet>(Token, net.Id)).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(SessionsAndDeletes))]
    public async Task a_deleted_soft_deleted_type_is_not_loaded_again_by_the_same_session(string kind, string how)
    {
        var net = new ForgottenSoftNet { Id = Guid.NewGuid(), Name = "Cast" };
        await PersistAsync(net);

        await using var session = OpenSession(kind);
        var loaded = (await session.LoadAsync<ForgottenSoftNet>(net.Id, Token)).ShouldNotBeNull();

        DeleteNet(session, loaded, net.Id, how);
        await session.SaveChangesAsync(Token);

        (await session.LoadAsync<ForgottenSoftNet>(net.Id, Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task the_delete_is_forgotten_before_the_save_too(string kind)
    {
        var net = new ForgottenNet { Id = Guid.NewGuid(), Name = "Before" };
        await PersistAsync(net);

        await using var session = OpenSession(kind);
        var loaded = (await session.LoadAsync<ForgottenNet>(net.Id, Token)).ShouldNotBeNull();

        session.Delete(loaded);

        // The row is still there until the commit, so this read goes to the database and finds it; what matters is
        // that it is not the cached instance the caller just deleted, and the commit still deletes it
        var reread = await session.LoadAsync<ForgottenNet>(net.Id, Token);
        reread.ShouldNotBeSameAs(loaded);

        await session.SaveChangesAsync(Token);

        await using var query = _store.QuerySession();
        (await query.LoadAsync<ForgottenNet>(net.Id, Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task string_int_and_long_ids_are_forgotten(string kind)
    {
        var text = new ForgottenStringNet { Id = "net-" + Guid.NewGuid(), Name = "text" };
        var small = new ForgottenIntNet { Name = "int" };
        var large = new ForgottenLongNet { Name = "long" };
        await PersistAsync(text);
        await PersistAsync(small);
        await PersistAsync(large);

        await using var session = OpenSession(kind);
        (await session.LoadAsync<ForgottenStringNet>(text.Id, Token)).ShouldNotBeNull();
        (await session.LoadAsync<ForgottenIntNet>(small.Id, Token)).ShouldNotBeNull();
        (await session.LoadAsync<ForgottenLongNet>(large.Id, Token)).ShouldNotBeNull();

        session.Delete<ForgottenStringNet>(text.Id);
        session.Delete<ForgottenIntNet>(small.Id);
        session.HardDelete<ForgottenLongNet>(large.Id);
        await session.SaveChangesAsync(Token);

        (await session.LoadAsync<ForgottenStringNet>(text.Id, Token)).ShouldBeNull();
        (await session.LoadAsync<ForgottenIntNet>(small.Id, Token)).ShouldBeNull();
        (await session.LoadAsync<ForgottenLongNet>(large.Id, Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task a_tenant_scope_forgets_what_it_deleted(string kind)
    {
        var net = new ForgottenTenantNet { Id = Guid.NewGuid(), Name = "red" };
        await PersistAsync(net, "red");

        await using var session = OpenSession(kind, "blue");
        var red = session.ForTenant("red");

        var loaded = (await red.LoadAsync<ForgottenTenantNet>(net.Id, Token)).ShouldNotBeNull();
        red.Delete(loaded);
        await session.SaveChangesAsync(Token);

        (await red.LoadAsync<ForgottenTenantNet>(net.Id, Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task the_session_tenant_forgets_a_conjoined_document_deleted_by_id(string kind)
    {
        var net = new ForgottenTenantNet { Id = Guid.NewGuid(), Name = "red" };
        await PersistAsync(net, "red");

        await using var session = OpenSession(kind, "red");
        (await session.LoadAsync<ForgottenTenantNet>(net.Id, Token)).ShouldNotBeNull();

        session.Delete<ForgottenTenantNet>(net.Id);
        await session.SaveChangesAsync(Token);

        (await session.LoadAsync<ForgottenTenantNet>(net.Id, Token)).ShouldBeNull();
    }

    // ---- strong-typed ids ----

    [Theory]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task a_strong_typed_document_deleted_by_document_is_forgotten(string kind)
    {
        var rod = new TaggedRod { Id = new RodId(Guid.NewGuid()), Name = "Sage" };
        await PersistAsync(rod);

        await using var session = OpenSession(kind);
        var loaded = (await session.LoadAsync<TaggedRod, RodId>(rod.Id, Token)).ShouldNotBeNull();

        session.Delete(loaded);
        await session.SaveChangesAsync(Token);

        (await session.LoadAsync<TaggedRod, RodId>(rod.Id, Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("identity", "delete")]
    [InlineData("identity", "hard-delete")]
    [InlineData("dirty", "delete")]
    [InlineData("dirty", "hard-delete")]
    public async Task a_strong_typed_document_deleted_by_its_inner_value_is_deleted_and_forgotten(string kind, string how)
    {
        var rod = new TaggedRod { Id = new RodId(Guid.NewGuid()), Name = "Sage" };
        var swivel = new Swivel { Id = new SwivelId(Random.Shared.Next(1, int.MaxValue)), Size = "7" };
        var hook = new Hook { Id = new HookId("hook-" + Guid.NewGuid()), Pattern = "Circle" };
        var spoon = new Spoon { Id = SpoonId.From(Random.Shared.NextInt64(1, long.MaxValue)), Finish = "Brass" };
        await PersistAsync(rod);
        await PersistAsync(swivel);
        await PersistAsync(hook);
        await PersistAsync(spoon);

        await using (var session = OpenSession(kind))
        {
            (await session.LoadAsync<TaggedRod, RodId>(rod.Id, Token)).ShouldNotBeNull();
            (await session.LoadAsync<Swivel, SwivelId>(swivel.Id, Token)).ShouldNotBeNull();
            (await session.LoadAsync<Hook, HookId>(hook.Id, Token)).ShouldNotBeNull();
            (await session.LoadAsync<Spoon, SpoonId>(spoon.Id, Token)).ShouldNotBeNull();

            if (how == "delete")
            {
                session.Delete<TaggedRod>(rod.Id.Value);
                session.Delete<Swivel>(swivel.Id.Value);
                session.Delete<Hook>(hook.Id.Value);
                session.Delete<Spoon>(spoon.Id.Value);
            }
            else
            {
                session.HardDelete<TaggedRod>(rod.Id.Value);
                session.HardDelete<Swivel>(swivel.Id.Value);
                session.HardDelete<Hook>(hook.Id.Value);
                session.HardDelete<Spoon>(spoon.Id.Value);
            }

            await session.SaveChangesAsync(Token);

            // The map is keyed by the wrapper, so the eject has to hand it the wrapper, not the raw value
            (await session.LoadAsync<TaggedRod, RodId>(rod.Id, Token)).ShouldBeNull();
            (await session.LoadAsync<Swivel, SwivelId>(swivel.Id, Token)).ShouldBeNull();
            (await session.LoadAsync<Hook, HookId>(hook.Id, Token)).ShouldBeNull();
            (await session.LoadAsync<Spoon, SpoonId>(spoon.Id, Token)).ShouldBeNull();
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<TaggedRod, RodId>(rod.Id, Token)).ShouldBeNull();
        (await query.LoadAsync<Swivel, SwivelId>(swivel.Id, Token)).ShouldBeNull();
        (await query.LoadAsync<Hook, HookId>(hook.Id, Token)).ShouldBeNull();
        (await query.LoadAsync<Spoon, SpoonId>(spoon.Id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task an_inner_value_of_the_wrong_type_is_refused_clearly()
    {
        await using var session = _store.LightweightSession();

        // The message LoadAsync<T>(object) gives for the same mistake, where this used to be an InvalidCastException
        // naming two storage types
        var ex = Should.Throw<InvalidOperationException>(() => session.Delete<TaggedRod>("not-a-guid-id"));
        ex.Message.ShouldContain($"Cannot delete a {typeof(TaggedRod).FullName}");
    }
}
