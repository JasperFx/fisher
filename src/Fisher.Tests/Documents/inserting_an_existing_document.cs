using Fisher.Attributes;
using JasperFx;
using Microsoft.Data.Sqlite;
using Weasel.Core;

namespace Fisher.Tests.Documents;

/// <summary>
///     fisher#751: <c>Insert()</c> of a document whose id is already stored throws
///     <see cref="DocumentAlreadyExistsException" />, as Marten and Polecat do, rather than SQLite's own
///     <c>UNIQUE constraint failed</c> exception.
/// </summary>
/// <remarks>
///     <para>
///         The parity matters beyond tidiness: code written against the shared abstraction catches
///         <see cref="DocumentAlreadyExistsException" />, and a Wolverine error policy such as
///         <c>OnException&lt;DocumentAlreadyExistsException&gt;()</c> never matched on Fisher before this.
///     </para>
///     <para>
///         Only the primary key is translated. A user's unique index keeps surfacing SQLite's exception, and
///         the last two tests pin that, so the narrower rule cannot be widened by accident.
///     </para>
/// </remarks>
public class inserting_an_existing_document : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("insert-existing");
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Schema.For<Booking>();
            options.Schema.For<Berth>();
            options.Schema.For<Mooring>();
            options.Schema.For<Skipper>();
            options.Schema.For<Charter>().MultiTenanted();
            options.Schema.For<Ticket>().UseOptimisticConcurrency();
            options.Schema.For<Permit>().UseNumericRevisions();
        });

        await _store.ApplyAllConfiguredChangesToDatabaseAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task SeedAsync<T>(T document, string? tenantId = null) where T : notnull
    {
        await using var session = _store.LightweightSession(tenantId);
        session.Store(document);
        await session.SaveChangesAsync(Token);
    }

    private static void ShouldNameTheDocument(DocumentAlreadyExistsException ex, Type documentType, object id)
    {
        ex.DocumentType.ShouldBe(documentType);
        ex.Id.ShouldBe(id);

        // SQLite's own account of the refusal stays reachable for whoever needs the constraint name.
        var inner = ex.InnerException.ShouldBeOfType<SqliteException>();
        inner.SqliteExtendedErrorCode.ShouldBe(1555); // SQLITE_CONSTRAINT_PRIMARYKEY
    }

    // ---- one insert ----

    [Fact]
    public async Task inserting_an_existing_guid_id_throws_document_already_exists()
    {
        var id = Guid.NewGuid();
        await SeedAsync(new Booking { Id = id, Name = "First" });

        await using var session = _store.LightweightSession();
        session.Insert(new Booking { Id = id, Name = "Second" });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        ShouldNameTheDocument(ex, typeof(Booking), id);

        await using var query = _store.QuerySession();
        (await query.LoadAsync<Booking>(id, Token))!.Name.ShouldBe("First");
    }

    [Fact]
    public async Task inserting_an_existing_string_id_throws_document_already_exists()
    {
        await SeedAsync(new Berth { Id = "pontoon-a/12", Harbour = "Whitby" });

        await using var session = _store.LightweightSession();
        session.Insert(new Berth { Id = "pontoon-a/12", Harbour = "Scarborough" });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        ShouldNameTheDocument(ex, typeof(Berth), "pontoon-a/12");
    }

    /// <summary>
    ///     An integer id is the table's rowid alias (<c>INTEGER PRIMARY KEY</c>) rather than a separate
    ///     unique index, which SQLite reports through a different code path. Same extended code, same answer.
    /// </summary>
    [Fact]
    public async Task inserting_an_existing_numeric_id_throws_document_already_exists()
    {
        await SeedAsync(new Mooring { Id = 4242, Buoy = "Red" });

        await using var session = _store.LightweightSession();
        session.Insert(new Mooring { Id = 4242, Buoy = "Green" });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        ShouldNameTheDocument(ex, typeof(Mooring), 4242);
    }

    /// <summary>
    ///     Optimistic concurrency and numeric revisions run Weasel's other two insert operations; all three
    ///     share the transform.
    /// </summary>
    [Fact]
    public async Task inserting_an_existing_id_under_optimistic_concurrency_throws_document_already_exists()
    {
        var id = Guid.NewGuid();
        await SeedAsync(new Ticket { Id = id });

        await using var session = _store.LightweightSession();
        session.Insert(new Ticket { Id = id });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        ShouldNameTheDocument(ex, typeof(Ticket), id);
    }

    [Fact]
    public async Task inserting_an_existing_id_under_numeric_revisions_throws_document_already_exists()
    {
        var id = Guid.NewGuid();
        await SeedAsync(new Permit { Id = id });

        await using var session = _store.LightweightSession();
        session.Insert(new Permit { Id = id });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        ShouldNameTheDocument(ex, typeof(Permit), id);
    }

    // ---- among other operations ----

    [Fact]
    public async Task inserting_an_existing_id_among_other_operations_throws_and_rolls_back_the_session()
    {
        var existing = Guid.NewGuid();
        await SeedAsync(new Booking { Id = existing, Name = "Already here" });

        var before = Guid.NewGuid();
        var after = Guid.NewGuid();

        await using (var session = _store.LightweightSession())
        {
            session.Store(new Booking { Id = before, Name = "Queued before" });
            session.Insert(new Berth { Id = "pontoon-b/1", Harbour = "Staithes" });
            session.Insert(new Booking { Id = existing, Name = "Duplicate" });
            session.Store(new Booking { Id = after, Name = "Queued after" });

            var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
            ShouldNameTheDocument(ex, typeof(Booking), existing);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<Booking>(before, Token)).ShouldBeNull();
        (await query.LoadAsync<Booking>(after, Token)).ShouldBeNull();
        (await query.LoadAsync<Berth>("pontoon-b/1", Token)).ShouldBeNull();
        (await query.LoadAsync<Booking>(existing, Token))!.Name.ShouldBe("Already here");
    }

    [Fact]
    public async Task inserting_the_same_new_id_twice_in_one_session_throws_document_already_exists()
    {
        var id = Guid.NewGuid();

        await using (var session = _store.LightweightSession())
        {
            session.Insert(new Booking { Id = id, Name = "Once" });
            session.Insert(new Booking { Id = id, Name = "Twice" });

            var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
            ShouldNameTheDocument(ex, typeof(Booking), id);
        }

        await using var query = _store.QuerySession();
        (await query.LoadAsync<Booking>(id, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task bulk_insert_of_an_existing_id_throws_document_already_exists()
    {
        var id = Guid.NewGuid();
        await SeedAsync(new Booking { Id = id, Name = "First" });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => _store.Advanced.BulkInsertAsync(
            [new Booking { Id = Guid.NewGuid(), Name = "New" }, new Booking { Id = id, Name = "Again" }],
            BulkInsertMode.InsertsOnly, token: Token));

        ShouldNameTheDocument(ex, typeof(Booking), id);
    }

    // ---- conjoined tenancy ----

    [Fact]
    public async Task inserting_an_existing_id_in_the_same_tenant_throws_document_already_exists()
    {
        var id = Guid.NewGuid();
        await SeedAsync(new Charter { Id = id, Vessel = "Grace Darling" }, "north");

        await using var session = _store.LightweightSession("north");
        session.Insert(new Charter { Id = id, Vessel = "Duplicate" });

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(() => session.SaveChangesAsync(Token));
        ShouldNameTheDocument(ex, typeof(Charter), id);
    }

    [Fact]
    public async Task the_same_id_in_another_tenant_is_not_a_duplicate()
    {
        var id = Guid.NewGuid();
        await SeedAsync(new Charter { Id = id, Vessel = "Grace Darling" }, "north");

        await using (var session = _store.LightweightSession("south"))
        {
            session.Insert(new Charter { Id = id, Vessel = "Southern Belle" });
            await session.SaveChangesAsync(Token);
        }

        await using var south = _store.QuerySession("south");
        (await south.LoadAsync<Charter>(id, Token))!.Vessel.ShouldBe("Southern Belle");

        await using var north = _store.QuerySession("north");
        (await north.LoadAsync<Charter>(id, Token))!.Vessel.ShouldBe("Grace Darling");
    }

    // ---- what is NOT translated ----

    /// <summary>
    ///     A user's unique index is a different constraint. Fisher has always surfaced it as SQLite's own
    ///     exception, and #751 leaves that alone: <c>SQLITE_CONSTRAINT_UNIQUE</c> (2067), not the primary key.
    /// </summary>
    [Fact]
    public async Task a_unique_index_violation_on_insert_is_not_reported_as_document_already_exists()
    {
        await SeedAsync(new Skipper { Id = Guid.NewGuid(), Licence = "YM-1001" });

        await using var session = _store.LightweightSession();
        session.Insert(new Skipper { Id = Guid.NewGuid(), Licence = "YM-1001" });

        var ex = await Should.ThrowAsync<SqliteException>(() => session.SaveChangesAsync(Token));
        ex.SqliteExtendedErrorCode.ShouldBe(2067); // SQLITE_CONSTRAINT_UNIQUE
        ex.Message.ShouldContain("UNIQUE constraint failed");
    }

    [Fact]
    public async Task a_unique_index_violation_on_store_is_not_reported_as_document_already_exists()
    {
        await SeedAsync(new Skipper { Id = Guid.NewGuid(), Licence = "YM-2002" });

        await using var session = _store.LightweightSession();
        session.Store(new Skipper { Id = Guid.NewGuid(), Licence = "YM-2002" });

        var ex = await Should.ThrowAsync<SqliteException>(() => session.SaveChangesAsync(Token));
        ex.SqliteExtendedErrorCode.ShouldBe(2067); // SQLITE_CONSTRAINT_UNIQUE
    }

    public class Booking
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Berth
    {
        public string Id { get; set; } = "";
        public string Harbour { get; set; } = "";
    }

    public class Mooring
    {
        public int Id { get; set; }
        public string Buoy { get; set; } = "";
    }

    public class Skipper
    {
        public Guid Id { get; set; }

        [UniqueIndex]
        public string Licence { get; set; } = "";
    }

    public class Charter
    {
        public Guid Id { get; set; }
        public string Vessel { get; set; } = "";
    }

    public class Ticket
    {
        public Guid Id { get; set; }
    }

    public class Permit
    {
        public Guid Id { get; set; }
    }
}
