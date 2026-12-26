using JasperFx;
using JasperFx.Events.Documents;

namespace Fisher.Tests.Documents;

public class ContractBuoy
{
    public Guid Id { get; set; }
    public string Colour { get; set; } = string.Empty;
}

/// <summary>
///     marten#6359 parity: JasperFx's store-agnostic <see cref="IDocumentWriteOperations" /> declares
///     <c>Insert&lt;T&gt;(T)</c> and <c>Update&lt;T&gt;(T)</c> as default members that throw
///     <see cref="NotSupportedException" /> unless the store implements them. Marten's sessions only had the
///     <c>params</c> overloads, so a store-agnostic caller (and F#'s <c>session.Insert(doc)</c>) reached the throwing
///     default. Fisher's sessions declare both single-document members publicly, so the contract binds them; every
///     call here goes through an <see cref="IDocumentWriteOperations" /> reference, the only route that reaches the
///     default.
/// </summary>
public class insert_and_update_through_the_store_agnostic_contract : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("agnostic-insert");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<ContractBuoy>().MultiTenanted();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private IDocumentSession OpenSession(string kind) => kind switch
    {
        "lightweight" => _store.LightweightSession(),
        "identity" => _store.IdentitySession(),
        "dirty" => _store.DirtyTrackedSession(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    [Theory]
    [InlineData("lightweight")]
    [InlineData("identity")]
    [InlineData("dirty")]
    public async Task insert_then_update_through_the_contract(string kind)
    {
        var buoy = new ContractBuoy { Id = Guid.NewGuid(), Colour = "red" };

        await using (var session = OpenSession(kind))
        {
            IDocumentWriteOperations contract = session;
            contract.Insert(buoy);
            await session.SaveChangesAsync(Token);
        }

        buoy.Colour = "green";
        await using (var session = OpenSession(kind))
        {
            IDocumentWriteOperations contract = session;
            contract.Update(buoy);
            await session.SaveChangesAsync(Token);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<ContractBuoy>(buoy.Id, Token)).ShouldNotBeNull().Colour.ShouldBe("green");
    }

    [Fact]
    public async Task an_insert_through_the_contract_refuses_an_existing_document()
    {
        var buoy = new ContractBuoy { Id = Guid.NewGuid(), Colour = "red" };
        await using (var session = _store.LightweightSession())
        {
            session.Store(buoy);
            await session.SaveChangesAsync(Token);
        }

        await using var again = _store.LightweightSession();
        IDocumentWriteOperations contract = again;
        contract.Insert(new ContractBuoy { Id = buoy.Id, Colour = "blue" });

        await Should.ThrowAsync<DocumentAlreadyExistsException>(() => again.SaveChangesAsync(Token));
    }

    [Fact]
    public async Task an_update_through_the_contract_refuses_a_missing_document()
    {
        await using var session = _store.LightweightSession();
        IDocumentWriteOperations contract = session;
        contract.Update(new ContractBuoy { Id = Guid.NewGuid(), Colour = "none" });

        // Fisher's existing refusal for an Update of a missing row, the same as through the session's own member
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync(Token));
        ex.Message.ShouldContain("Nonexistent document");
    }

    [Fact]
    public async Task a_tenant_scope_binds_the_contract_members_too()
    {
        var buoy = new ContractBuoy { Id = Guid.NewGuid(), Colour = "red" };

        await using (var session = _store.LightweightSession("north"))
        {
            IDocumentWriteOperations contract = session.ForTenant("south");
            contract.Insert(buoy);
            await session.SaveChangesAsync(Token);
        }

        buoy.Colour = "yellow";
        await using (var session = _store.LightweightSession("north"))
        {
            IDocumentWriteOperations contract = session.ForTenant("south");
            contract.Update(buoy);
            await session.SaveChangesAsync(Token);
        }

        await using var south = _store.QuerySession("south");
        (await south.LoadAsync<ContractBuoy>(buoy.Id, Token)).ShouldNotBeNull().Colour.ShouldBe("yellow");

        await using var north = _store.QuerySession("north");
        (await north.LoadAsync<ContractBuoy>(buoy.Id, Token)).ShouldBeNull();
    }
}
