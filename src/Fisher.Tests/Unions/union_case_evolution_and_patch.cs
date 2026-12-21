#if NET11_0_OR_GREATER
using System.Text.Json.Serialization;
using JasperFx;
using Fisher.Linq;

namespace Fisher.Tests.Unions
{
    public record EvolvingCash(decimal Amount);
}

// Two versions of one application, reading and writing the same file. Version 2 adds ExpiryYear to the card case.
// A value type on purpose: Fisher's serializer leaves a null reference out of the JSON, so only a property like this
// one is "always written", and only an always-written property was ever required.
namespace Fisher.Tests.Unions.EvolvingV1
{
    public record EvolvingCard(string Last4);

    [JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
    public union EvolvingPayment(EvolvingCard, EvolvingCash);

    public class EvolvingInvoice
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public EvolvingPayment Payment { get; set; }
    }
}

namespace Fisher.Tests.Unions.EvolvingV2
{
    public record EvolvingCard(string Last4, int ExpiryYear);

    [JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
    public union EvolvingPayment(EvolvingCard, EvolvingCash);

    public class EvolvingInvoice
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public EvolvingPayment Payment { get; set; }
    }

    // A case the absent properties cannot rule out: Withdrawal has everything Deposit has, so a Withdrawal is told
    // from a Deposit only by Code and Teller. Those stay required; Amount, which both write, does not.
    public record Deposit(decimal Amount);

    public record Withdrawal(decimal Amount, int Code, int Teller);

    public union LedgerEntry(Deposit, Withdrawal);

    public class EvolvingLedger
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public LedgerEntry Entry { get; set; }
    }
}

namespace Fisher.Tests.Unions
{
    /// <summary>
    ///     marten#6329 (polecat#1235), Fisher 2.2. A union case was recognised in SQL by requiring every property it
    ///     always writes that no other case has. Adding a property to the case hid every row stored before the change
    ///     from LINQ, with no error, and moved them to the other side of a negated type test, while the same rows still
    ///     loaded as that case. A case now requires only the properties needed to tell it from another case.
    /// </summary>
    public class union_case_gains_a_property : IAsyncLifetime
    {
        private readonly TemporaryDatabase _database = TemporaryDatabase.Create("union_case_evolution");
        private DocumentStore _store = null!;

        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public async ValueTask InitializeAsync()
        {
            // Version 1 writes EvolvingCard(Last4), into the same document table version 2 reads
            await using (var v1 = DocumentStore.For(options =>
                         {
                             options.ConnectionString = _database.ConnectionString;
                             options.AutoCreateSchemaObjects = AutoCreate.All;
                         }))
            {
                await using var session = v1.LightweightSession();
                session.Store(new EvolvingV1.EvolvingInvoice
                {
                    Id = Guid.NewGuid(), Name = "old card", Payment = new EvolvingV1.EvolvingCard("1234")
                });
                session.Store(new EvolvingV1.EvolvingInvoice
                {
                    Id = Guid.NewGuid(), Name = "old cash", Payment = new EvolvingCash(1m)
                });
                await session.SaveChangesAsync(Token);
            }

            _store = DocumentStore.For(options =>
            {
                options.ConnectionString = _database.ConnectionString;
                options.AutoCreateSchemaObjects = AutoCreate.All;
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _store.DisposeAsync();
            _database.Dispose();
        }

        private static async Task<string[]> names(IQueryable<EvolvingV2.EvolvingInvoice> query)
            => (await query.Select(x => x.Name).ToListAsync(Token)).Order().ToArray();

        [Fact]
        public async Task rows_stored_before_a_case_gained_a_property_are_still_that_case()
        {
            // Version 2 adds ExpiryYear to the card and reads the same table
            await using (var session = _store.LightweightSession())
            {
                session.Store(new EvolvingV2.EvolvingInvoice
                {
                    Id = Guid.NewGuid(), Name = "new card", Payment = new EvolvingV2.EvolvingCard("1234", 2029)
                });
                await session.SaveChangesAsync(Token);
            }

            await using var query = _store.QuerySession();
            var docs = query.Query<EvolvingV2.EvolvingInvoice>();

            // What loads, and what LINQ now agrees with
            var loaded = await docs.ToListAsync(Token);
            loaded.Where(x => x.Payment.Value is EvolvingV2.EvolvingCard).Select(x => x.Name).Order()
                .ShouldBe(["new card", "old card"]);

            (await names(docs.Where(x => x.Payment.Value is EvolvingV2.EvolvingCard))).ShouldBe(["new card", "old card"]);
            (await names(docs.Where(x => !(x.Payment.Value is EvolvingV2.EvolvingCard)))).ShouldBe(["old cash"]);
            (await names(docs.Where(x => x.Payment.Value is EvolvingCash))).ShouldBe(["old cash"]);

            // A member that did not change still finds the old row
            (await names(docs.Where(x => ((EvolvingV2.EvolvingCard)x.Payment.Value!).Last4 == "1234")))
                .ShouldBe(["new card", "old card"]);
        }

        [Fact]
        public async Task a_case_still_requires_the_property_that_tells_it_from_another_case()
        {
            await using (var session = _store.LightweightSession())
            {
                session.Store(new EvolvingV2.EvolvingLedger
                {
                    Id = Guid.NewGuid(), Name = "deposit", Entry = new EvolvingV2.Deposit(10m)
                });
                session.Store(new EvolvingV2.EvolvingLedger
                {
                    Id = Guid.NewGuid(), Name = "withdrawal", Entry = new EvolvingV2.Withdrawal(5m, 3, 12)
                });
                await session.SaveChangesAsync(Token);
            }

            await using var query = _store.QuerySession();
            var docs = query.Query<EvolvingV2.EvolvingLedger>();

            (await docs.Where(x => x.Entry.Value is EvolvingV2.Deposit).Select(x => x.Name).ToListAsync(Token))
                .ShouldBe(["deposit"]);
            (await docs.Where(x => x.Entry.Value is EvolvingV2.Withdrawal).Select(x => x.Name).ToListAsync(Token))
                .ShouldBe(["withdrawal"]);

            // Withdrawal is told from Deposit by what Deposit lacks, Code and Teller, so those stay required;
            // Amount, which Deposit writes too, tells nothing apart and is not required
            var sql = query.ToSql(docs.Where(x => x.Entry.Value is EvolvingV2.Withdrawal));
            sql.ShouldContain("Code", Case.Insensitive);
            sql.ShouldContain("Teller", Case.Insensitive);
            sql.ShouldNotContain("Amount", Case.Insensitive);
        }
    }

    /// <summary>
    ///     marten#6352 / polecat#1234, Fisher 2.2. A union is stored as its bare active case, so a member of a case has no
    ///     fixed path. Fisher already refused <c>Patch().Set(x =&gt; x.Union.Value, ...)</c>; this pins it, and pins that
    ///     nothing is written.
    /// </summary>
    public class patching_through_a_union_value : IAsyncLifetime
    {
        private readonly TemporaryDatabase _database = TemporaryDatabase.Create("union_patch");
        private DocumentStore _store = null!;

        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public ValueTask InitializeAsync()
        {
            _store = DocumentStore.For(options =>
            {
                options.ConnectionString = _database.ConnectionString;
                options.AutoCreateSchemaObjects = AutoCreate.All;
            });

            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await _store.DisposeAsync();
            _database.Dispose();
        }

        private async Task<Guid> storeAsync()
        {
            var id = Guid.NewGuid();
            await using var session = _store.LightweightSession();
            session.Store(new Till { Id = id, Name = "x", Tender = new Card("1234", DateTimeOffset.UnixEpoch) });
            await session.SaveChangesAsync(Token);
            return id;
        }

        [Fact]
        public async Task patching_the_value_of_a_union_is_refused_and_nothing_is_written()
        {
            var id = await storeAsync();

            await using (var session = _store.LightweightSession())
            {
                // fisher#782: the patch's own wording, the one Marten and Polecat use, not the LINQ one
                Should.Throw<BadLinqExpressionException>(() =>
                        session.Patch<Till>(id).Set(x => x.Tender.Value, (object)7))
                    .Message.ShouldContain("a member of a case has no fixed path");

                Should.Throw<BadLinqExpressionException>(() =>
                        session.Patch<Till>(id).Set(x => ((Card)x.Tender.Value!).Last4, "9999"))
                    .Message.ShouldContain("a member of a case has no fixed path");

                Should.Throw<BadLinqExpressionException>(() =>
                        session.Patch<Till>(id).Set(x => (x.Tender.Value as Card)!.Last4, "9999"))
                    .Message.ShouldContain("a member of a case has no fixed path");

                await session.SaveChangesAsync(Token);
            }

            await using var query = _store.QuerySession();
            (await query.LoadAsync<Till>(id, Token))!.Tender.Value.ShouldBe(new Card("1234", DateTimeOffset.UnixEpoch));
        }

        /// <summary>
        ///     fisher#782. The whole union member has a fixed path, so <c>Set</c> writes the new active case in place of
        ///     the old one, as Marten and Polecat do (polecat#1234's <c>patching_the_whole_union_member_still_works</c>).
        /// </summary>
        [Fact]
        public async Task patching_the_whole_union_member_writes_the_new_case()
        {
            var id = await storeAsync();

            await using (var session = _store.LightweightSession())
            {
                session.Patch<Till>(id).Set(x => x.Tender, new Tender(7));
                await session.SaveChangesAsync(Token);
            }

            await using (var query = _store.QuerySession())
            {
                (await query.LoadAsync<Till>(id, Token))!.Tender.Value.ShouldBe(7);
            }

            // Back to an object case, and the LINQ type test sees the new case too
            var card = new Card("5678", DateTimeOffset.UnixEpoch);
            await using (var session = _store.LightweightSession())
            {
                session.Patch<Till>(id).Set(x => x.Tender, new Tender(card));
                await session.SaveChangesAsync(Token);
            }

            await using (var query = _store.QuerySession())
            {
                (await query.LoadAsync<Till>(id, Token))!.Tender.Value.ShouldBe(card);
                (await query.Query<Till>().Where(x => x.Tender.Value is Card).Select(x => x.Id).ToListAsync(Token))
                    .ShouldBe([id]);
            }
        }

        [Fact]
        public async Task patching_a_nullable_union_member_writes_and_clears_it()
        {
            var id = await storeAsync();

            await using (var session = _store.LightweightSession())
            {
                session.Patch<Till>(id).Set(x => x.Maybe, new Tender("voucher"));
                await session.SaveChangesAsync(Token);
            }

            await using (var query = _store.QuerySession())
            {
                (await query.LoadAsync<Till>(id, Token))!.Maybe!.Value.Value.ShouldBe("voucher");
            }

            await using (var session = _store.LightweightSession())
            {
                session.Patch<Till>(id).Set(x => x.Maybe, null);
                await session.SaveChangesAsync(Token);
            }

            await using (var query = _store.QuerySession())
            {
                (await query.LoadAsync<Till>(id, Token))!.Maybe.ShouldBeNull();
            }
        }
    }
}
#endif
