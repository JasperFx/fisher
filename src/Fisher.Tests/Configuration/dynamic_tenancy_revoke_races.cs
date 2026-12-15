using Fisher.Storage;
using JasperFx;
using JasperFx.Events;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#761: <see cref="DynamicTenancy" /> against concurrent revokes and descriptor reads.
/// </summary>
/// <remarks>
///     <para>
///         <b>A revoke racing a resolve.</b> <c>DatabaseFor</c>, <c>ExistingDatabaseFor</c> and <c>RefreshAsync</c> read
///         the source outside the registration lock and register under it. A revoke landing in between used to
///         be lost: the resolve registered the tenant it had just revoked, and it went on resolving until something
///         revoked it again. The gated source below holds a resolve at exactly that point, so these fail every time
///         without the fix rather than now and then.
///     </para>
///     <para>
///         <b><c>Describe</c> concurrent with registration.</b> The tenancy adds and removes Weasel's <c>TenantIds</c> under
///         its lock while the daemon's database poll copies the list from another thread.
///     </para>
/// </remarks>
public class dynamic_tenancy_revoke_races : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "fisher-761-" + Guid.NewGuid().ToString("N"));

    public dynamic_tenancy_revoke_races()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string ConnectionStringFor(string name) => $"Data Source={Path.Combine(_directory, name)}";

    private static DocumentStore StoreFor(ITenantSource source, bool conjoined = false)
        => DocumentStore.For(o =>
        {
            o.AutoCreateSchemaObjects = AutoCreate.All;
            if (conjoined)
            {
                o.Events.TenancyStyle = JasperFx.MultiTenancy.TenancyStyle.Conjoined;
                o.Schema.For<Catch>().MultiTenanted();
            }

            o.MultiTenantedDatabasesFrom(source);
        });

    private GatedTenantSource SourceWithAcme()
        => new(new InMemoryTenantSource()
            .Add(StorageConstants.DefaultTenantId, ConnectionStringFor("main.db"))
            .Add("acme", ConnectionStringFor("acme.db")));

    // ---- a revoke racing a resolve ----

    [Fact]
    public async Task a_tenant_revoked_while_DatabaseFor_resolves_it_stays_revoked()
    {
        var source = SourceWithAcme();
        using var store = StoreFor(source);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        var resolving = source.HoldNextFind("acme", () => tenancy.DatabaseFor("acme"));

        // The source has answered "active"; the resolve has not registered yet. Suspend it now.
        source.Inner.SetActive("acme", false);
        source.Release();

        await Should.ThrowAsync<DisabledTenantException>(resolving);
        Should.Throw<DisabledTenantException>(() => tenancy.DatabaseFor("acme"));
        tenancy.AllDatabases().ShouldNotContain(x => x.ConnectionString == ConnectionStringFor("acme.db"));
    }

    [Fact]
    public async Task a_tenant_removed_while_ExistingDatabaseFor_resolves_it_stays_removed()
    {
        var source = SourceWithAcme();
        using var store = StoreFor(source);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        var resolving = source.HoldNextFind("acme", () => tenancy.ExistingDatabaseFor("acme"));

        source.Inner.Remove("acme");
        source.Release();

        await Should.ThrowAsync<UnknownTenantException>(resolving);
        Should.Throw<UnknownTenantException>(() => tenancy.DatabaseFor("acme"));
        tenancy.AllDatabases().ShouldNotContain(x => x.ConnectionString == ConnectionStringFor("acme.db"));
    }

    [Fact]
    public async Task a_tenant_revoked_while_RefreshAsync_lists_it_is_not_registered()
    {
        var source = SourceWithAcme();
        await using var store = StoreFor(source);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        var refreshing = source.HoldNextList(() => tenancy.RefreshAsync(Token).AsTask().GetAwaiter().GetResult());

        // The listing said acme is active; suspend it before the refresh registers from it.
        source.Inner.SetActive("acme", false);
        source.Release();

        await refreshing;

        tenancy.AllDatabases().ShouldNotContain(x => x.ConnectionString == ConnectionStringFor("acme.db"));
        Should.Throw<DisabledTenantException>(() => tenancy.DatabaseFor("acme"));
    }

    /// <summary>The other side of the tombstone: a tenant resumed after its revoke resolves again.</summary>
    [Fact]
    public void a_tenant_resumed_after_its_revoke_resolves_again()
    {
        var source = SourceWithAcme();
        using var store = StoreFor(source);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        var first = tenancy.DatabaseFor("acme");
        source.Inner.SetActive("acme", false);
        Should.Throw<DisabledTenantException>(() => tenancy.DatabaseFor("acme"));

        source.Inner.SetActive("acme", true);

        var again = tenancy.DatabaseFor("acme");
        again.ShouldNotBeSameAs(first);
        tenancy.AllDatabases().ShouldContain(again);
    }

    /// <summary>A revoke of one tenant does not turn away a resolve of another that was in flight.</summary>
    [Fact]
    public async Task a_revoke_of_another_tenant_does_not_refuse_a_resolve_in_flight()
    {
        var source = SourceWithAcme();
        source.Inner.Add("globex", ConnectionStringFor("globex.db"));
        using var store = StoreFor(source);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        var resolving = source.HoldNextFind("acme", () => tenancy.DatabaseFor("acme"));

        source.Inner.SetActive("globex", false);
        source.Release();

        (await resolving).ConnectionString.ShouldBe(ConnectionStringFor("acme.db"));
    }

    // ---- Describe concurrent with registration ----

    /// <summary>
    ///     Tenants joining and leaving a shared file while another thread describes its database. Weasel's
    ///     <c>Describe</c> copies <c>TenantIds</c> with <c>AddRange</c>; unlocked, that copy threw when the list grew
    ///     under it, and came out with a tenant twice, a null, or the anchor tenant missing when it shrank.
    /// </summary>
    [Fact]
    public async Task describing_a_shared_database_while_its_tenants_come_and_go()
    {
        var tenants = Enumerable.Range(1, 8).Select(i => "t" + i).ToArray();

        var inner = new InMemoryTenantSource()
            .Add(StorageConstants.DefaultTenantId, ConnectionStringFor("main.db"))
            .Add("t0", ConnectionStringFor("shared.db"));
        foreach (var tenant in tenants)
        {
            inner.Add(tenant, ConnectionStringFor("shared.db"));
        }

        await using var store = StoreFor(inner, conjoined: true);
        var tenancy = store.Tenancy.ShouldBeOfType<DynamicTenancy>();

        // The anchor: the database outlives every other tenant leaving it.
        var shared = tenancy.DatabaseFor("t0");

        const int rounds = 2_000;
        using var barrier = new Barrier(2);
        var registering = true;
        var failures = new List<string>();
        Exception? registrationFailure = null;

        var registrar = new Thread(() =>
        {
            barrier.SignalAndWait();
            try
            {
                for (var round = 0; round < rounds; round++)
                {
                    foreach (var tenant in tenants)
                    {
                        tenancy.DatabaseFor(tenant).ShouldBeSameAs(shared);
                    }

                    foreach (var tenant in tenants)
                    {
                        tenancy.ForgetTenantAsync(tenant).AsTask().GetAwaiter().GetResult().ShouldBeTrue();
                    }
                }
            }
            catch (Exception e)
            {
                registrationFailure = e;
            }
            finally
            {
                Volatile.Write(ref registering, false);
            }
        });

        var describer = new Thread(() =>
        {
            barrier.SignalAndWait();
            while (Volatile.Read(ref registering) && failures.Count < 5)
            {
                try
                {
                    var ids = shared.Describe().TenantIds;

                    if (ids.Any(x => x is null))
                    {
                        failures.Add("a null tenant id: " + string.Join(",", ids));
                    }
                    else if (ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
                    {
                        failures.Add("a tenant twice: " + string.Join(",", ids));
                    }
                    else if (!ids.Contains("t0"))
                    {
                        failures.Add("the anchor tenant missing: " + string.Join(",", ids));
                    }
                }
                catch (Exception e)
                {
                    failures.Add(e.GetType().Name + ": " + e.Message);
                }
            }
        });

        registrar.Start();
        describer.Start();
        registrar.Join();
        describer.Join();

        registrationFailure.ShouldBeNull();
        failures.ShouldBeEmpty();
        shared.Describe().TenantIds.ShouldBe(new[] { "t0" });
    }

    public class Catch
    {
        public Guid Id { get; set; }
    }

    /// <summary>
    ///     An <see cref="InMemoryTenantSource" /> that can hold one lookup after it has read its answer and before it
    ///     hands it back, which is the window fisher#761 is about.
    /// </summary>
    private sealed class GatedTenantSource(InMemoryTenantSource inner) : ITenantSource
    {
        private Barrier? _gate;
        private string? _heldTenant;
        private bool _holdList;

        public InMemoryTenantSource Inner { get; } = inner;

        public Action<string>? OnTenantRevoked
        {
            get => Inner.OnTenantRevoked;
            set => Inner.OnTenantRevoked = value;
        }

        /// <summary>
        ///     Start <paramref name="resolve" /> on a thread of its own and return once the source has answered it,
        ///     with the answer held back until <see cref="Release" />.
        /// </summary>
        public Task<T> HoldNextFind<T>(string tenantId, Func<T> resolve)
        {
            _gate = new Barrier(2);
            Volatile.Write(ref _heldTenant, tenantId);

            return startHeld(resolve);
        }

        /// <summary>As <see cref="HoldNextFind{T}" />, for the next <see cref="AllAsync" />.</summary>
        public Task HoldNextList(Action refresh)
        {
            _gate = new Barrier(2);
            Volatile.Write(ref _holdList, true);

            return startHeld(() =>
            {
                refresh();
                return true;
            });
        }

        private Task<T> startHeld<T>(Func<T> resolve)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    completion.SetResult(resolve());
                }
                catch (Exception e)
                {
                    completion.SetException(e);
                }
            });
            thread.Start();

            // The source has read its answer.
            _gate!.SignalAndWait(TimeSpan.FromSeconds(30)).ShouldBeTrue("The resolve never reached the source.");

            return completion.Task;
        }

        /// <summary>Hand the held answer back.</summary>
        public void Release() => _gate!.SignalAndWait(TimeSpan.FromSeconds(30)).ShouldBeTrue();

        public bool TryFind(string tenantId, out TenantRegistration registration)
        {
            var found = Inner.TryFind(tenantId, out registration);

            var held = Volatile.Read(ref _heldTenant);
            holdIf(held is not null && string.Equals(held, tenantId, StringComparison.OrdinalIgnoreCase)
                                    && Interlocked.CompareExchange(ref _heldTenant, null, held) == held);
            return found;
        }

        public bool TryFindExisting(string tenantId, out TenantRegistration registration)
            => TryFind(tenantId, out registration);

        public async ValueTask<IReadOnlyList<TenantRegistration>> AllAsync(CancellationToken token = default)
        {
            var all = await Inner.AllAsync(token);
            holdIf(Interlocked.Exchange(ref _holdList, false));
            return all;
        }

        private void holdIf(bool held)
        {
            if (!held)
            {
                return;
            }

            _gate!.SignalAndWait(); // answered
            _gate.SignalAndWait(); // released
        }
    }
}
