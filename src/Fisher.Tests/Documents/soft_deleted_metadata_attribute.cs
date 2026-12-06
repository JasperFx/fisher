using Fisher.Attributes;
using Fisher.Linq;
using Fisher.Linq.SoftDeletes;
using JasperFx;

namespace Fisher.Tests.Documents;

[SoftDeleted]
public class WadingBoot
{
    public Guid Id { get; set; }
    public string Brand { get; set; } = string.Empty;

    // fisher#731: the name Marten 10 gave this attribute (marten#6194)
    [SoftDeletedMetadata] public bool Retired { get; set; }
}

[SoftDeleted]
public class LandingNet
{
    public Guid Id { get; set; }
    public string Brand { get; set; } = string.Empty;

    // The older name, which still works
    [IsSoftDeletedMetadata] public bool Retired { get; set; }
}

[SoftDeleted]
public class Bobber
{
    public Guid Id { get; set; }
    public string Brand = string.Empty;

    [SoftDeletedMetadata] public bool Retired;
}

/// <summary>
///     fisher#731: <c>[SoftDeletedMetadata]</c> and <c>[IsSoftDeletedMetadata]</c> are one attribute under two
///     names. Both project <c>is_deleted</c> onto the member they mark, a property or a field.
/// </summary>
public class soft_deleted_metadata_attribute : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("soft_deleted_metadata_attribute");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<WadingBoot>();
            options.Schema.For<LandingNet>();
            options.Schema.For<Bobber>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Theory]
    [InlineData(typeof(WadingBoot))]
    [InlineData(typeof(LandingNet))]
    [InlineData(typeof(Bobber))]
    public void either_attribute_maps_is_deleted_onto_the_member(Type documentType)
    {
        _store.Options.Schema.MappingFor(documentType).Metadata.IsSoftDeleted.Member.ShouldNotBeNull()
            .Name.ShouldBe("Retired");
    }

    [Fact]
    public async Task soft_deleted_metadata_reads_the_flag_back()
    {
        var (live, gone) = await storeAndDeleteOne(new WadingBoot { Id = Guid.NewGuid() }, new WadingBoot { Id = Guid.NewGuid() },
            x => x.Id);

        live.Retired.ShouldBeFalse();
        gone.Retired.ShouldBeTrue();
    }

    [Fact]
    public async Task is_soft_deleted_metadata_still_reads_the_flag_back()
    {
        var (live, gone) = await storeAndDeleteOne(new LandingNet { Id = Guid.NewGuid() }, new LandingNet { Id = Guid.NewGuid() },
            x => x.Id);

        live.Retired.ShouldBeFalse();
        gone.Retired.ShouldBeTrue();
    }

    [Fact]
    public async Task soft_deleted_metadata_reads_the_flag_back_into_a_field()
    {
        var (live, gone) = await storeAndDeleteOne(new Bobber { Id = Guid.NewGuid() }, new Bobber { Id = Guid.NewGuid() },
            x => x.Id);

        live.Retired.ShouldBeFalse();
        gone.Retired.ShouldBeTrue();
    }

    private async Task<(T Live, T Gone)> storeAndDeleteOne<T>(T live, T gone, Func<T, Guid> id) where T : notnull
    {
        await using (var session = _store.LightweightSession())
        {
            session.Store(live);
            session.Store(gone);
            await session.SaveChangesAsync(Token);
        }

        await using (var session = _store.LightweightSession())
        {
            session.Delete(gone);
            await session.SaveChangesAsync(Token);
        }

        // A soft-deleted document is hidden from ordinary reads, so MaybeDeleted() is where its flag shows
        await using var query = _store.QuerySession();
        var all = (await query.Query<T>().MaybeDeleted().ToListAsync(Token)).ToDictionary(id);
        return (all[id(live)], all[id(gone)]);
    }
}
