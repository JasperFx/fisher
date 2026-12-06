using Fisher.Attributes;
using Fisher.Linq;
using Fisher.Linq.SoftDeletes;
using JasperFx;

namespace Fisher.Tests.Documents;

[SoftDeleted]
public class FlyReel
{
    public Guid Id { get; set; }
    public string Brand { get; set; } = string.Empty;

    // fisher#734: the name Marten 10 and Polecat 6 give this attribute
    [SoftDeletedAtMetadata] public DateTimeOffset? RetiredAt { get; set; }
}

[SoftDeleted]
public class FlyLine
{
    public Guid Id { get; set; }
    public string Brand { get; set; } = string.Empty;

    // The older name, which still works
    [DeletedAtMetadata] public DateTimeOffset? RetiredAt { get; set; }
}

[SoftDeleted]
public class TippetSpool
{
    public Guid Id { get; set; }
    public string Brand = string.Empty;

    [SoftDeletedAtMetadata] public DateTimeOffset? RetiredAt;
}

/// <summary>
///     fisher#734: <c>[SoftDeletedAtMetadata]</c> and <c>[DeletedAtMetadata]</c> are one attribute under two
///     names. Both project <c>deleted_at</c> onto the member they mark, a property or a field.
/// </summary>
public class soft_deleted_at_metadata_attribute : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("soft_deleted_at_metadata_attribute");
    private DocumentStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<FlyReel>();
            options.Schema.For<FlyLine>();
            options.Schema.For<TippetSpool>();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public void the_alias_is_a_deleted_at_metadata_attribute_on_properties_and_fields()
    {
        typeof(SoftDeletedAtMetadataAttribute).IsSubclassOf(typeof(DeletedAtMetadataAttribute)).ShouldBeTrue();
        typeof(SoftDeletedAtMetadataAttribute).IsSealed.ShouldBeTrue();

        var usage = typeof(SoftDeletedAtMetadataAttribute).GetCustomAttributes(typeof(AttributeUsageAttribute), false)
            .Cast<AttributeUsageAttribute>().ShouldHaveSingleItem();
        usage.ValidOn.ShouldBe(AttributeTargets.Property | AttributeTargets.Field);
    }

    [Theory]
    [InlineData(typeof(FlyReel))]
    [InlineData(typeof(FlyLine))]
    [InlineData(typeof(TippetSpool))]
    public void either_attribute_maps_deleted_at_onto_the_member(Type documentType)
    {
        _store.Options.Schema.MappingFor(documentType).Metadata.DeletedAt.Member.ShouldNotBeNull()
            .Name.ShouldBe("RetiredAt");
    }

    [Fact]
    public async Task soft_deleted_at_metadata_reads_the_timestamp_back()
    {
        var (live, gone) = await storeAndDeleteOne(new FlyReel { Id = Guid.NewGuid() }, new FlyReel { Id = Guid.NewGuid() },
            x => x.Id);

        live.RetiredAt.ShouldBeNull();
        gone.RetiredAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task deleted_at_metadata_still_reads_the_timestamp_back()
    {
        var (live, gone) = await storeAndDeleteOne(new FlyLine { Id = Guid.NewGuid() }, new FlyLine { Id = Guid.NewGuid() },
            x => x.Id);

        live.RetiredAt.ShouldBeNull();
        gone.RetiredAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task soft_deleted_at_metadata_reads_the_timestamp_back_into_a_field()
    {
        var (live, gone) = await storeAndDeleteOne(new TippetSpool { Id = Guid.NewGuid() }, new TippetSpool { Id = Guid.NewGuid() },
            x => x.Id);

        live.RetiredAt.ShouldBeNull();
        gone.RetiredAt.ShouldNotBeNull();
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

        // A soft-deleted document is hidden from ordinary reads, so MaybeDeleted() is where its timestamp shows
        await using var query = _store.QuerySession();
        var all = (await query.Query<T>().MaybeDeleted().ToListAsync(Token)).ToDictionary(id);
        return (all[id(live)], all[id(gone)]);
    }
}
