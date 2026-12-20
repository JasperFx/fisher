using JasperFx.Events;
using JasperFx.MultiTenancy;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Microsoft.EntityFrameworkCore;

namespace Fisher.EntityFrameworkCore;

/// <summary>
///     A projection's documents as EF Core entities rather than as rows in a Fisher document table
///     (fisher#50).
/// </summary>
/// <remarks>
///     <para>
///         Registered through <c>ProjectToEfCore</c>, which is the only thing a projection needs: an
///         ordinary <c>SingleStreamProjection&lt;TDoc, TId&gt;</c> or
///         <c>MultiStreamProjection&lt;TDoc, TId&gt;</c> with conventional <c>Apply</c> methods writes
///         into EF without knowing it does. That is the divergence from Polecat, whose EF path is
///         reachable only by deriving from one of its <c>EfCore*Projection</c> base classes.
///     </para>
///     <para>
///         <b>Every mutation goes into EF's change tracker and nothing is written until the batch
///         commits</b>, which is the same discipline <c>FisherProjectionStorage</c> follows by queueing
///         storage operations onto the session. On SQLite it is not merely tidy: writing as we went
///         would mean a second connection writing while the batch holds the file's one write lock,
///         which blocks from inside the transaction it is waiting on.
///     </para>
///     <para>
///         <b>This storage declares itself not thread-safe, and that — not the
///         <see cref="SemaphoreSlim" /> — is what makes it correct</b> (fisher#108, over
///         jasperfx#683). <c>AggregationRunner</c> applies a range's slices through a fixed ten-wide
///         block against one storage instance, and a <c>DbContext</c> is explicitly not thread-safe;
///         for a multi-stream projection whose grouping fans one event into many slices, up to ten of
///         them concurrently call <c>Entry()</c> / <c>Find</c> and mutate one change tracker. Reported
///         on Marten as <c>InvalidOperationException</c> out of <c>Dictionary.TryInsert</c> and
///         <c>NullReferenceException</c> out of <c>ChangeDetector.DetectChanges</c> (marten#5266).
///     </para>
///     <para>
///         <b>A lock inside the storage does not close it</b>, which is the part worth keeping: it
///         serializes each individual call, but between two calls the aggregation running on one
///         thread mutates entities that another thread's <c>Entry()</c> is running
///         <c>DetectChanges</c> over — precisely the second exception above. The fan-out itself has to
///         stop and nothing reachable from inside the storage can stop it, which is why the seam is
///         upstream rather than here.
///     </para>
///     <para>
///         The <see cref="SemaphoreSlim" /> stays regardless. With <see cref="IsThreadSafe" /> false
///         the runner applies slices one at a time, but that is the runner's promise rather than
///         something this class can observe; the gate costs an uncontended lock per call and keeps the
///         invariant local to the thing that depends on it. fisher#13 is why that caution is cheap at
///         the price — the same fan-out silently lost a slice's write when the session's operation
///         queue was an unguarded <c>List&lt;T&gt;</c>.
///     </para>
/// </remarks>
internal sealed class EfCoreProjectionStorage<TDoc, TId, TContext> : IProjectionStorage<TDoc, TId>
    where TDoc : class
    where TId : notnull
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal EfCoreProjectionStorage(TContext context, string tenantId)
    {
        _context = context;
        TenantId = tenantId;
    }

    /// <summary>
    ///     The context this storage writes through, for a projection that wants it while applying.
    /// </summary>
    internal TContext Context => _context;

    public string TenantId { get; }

    /// <summary>
    ///     False, because this storage wraps one <see cref="DbContext" /> and a <c>DbContext</c> is not
    ///     thread-safe. The daemon then applies a range's slices one at a time instead of ten-wide.
    /// </summary>
    /// <remarks>
    ///     See the remarks on the class for why the <see cref="SemaphoreSlim" /> below is not an
    ///     alternative to this. <c>FisherProjectionStorage</c> leaves the default of <c>true</c>: it
    ///     queues operations onto the session, whose queue was made thread-safe by fisher#13 for
    ///     exactly this fan-out.
    /// </remarks>
    public bool IsThreadSafe => false;

    public void SetIdentity(TDoc document, TId identity) => Locked(() => SetIdentityUnsafe(document, identity));

    public TId Identity(TDoc document) => Locked(() => IdentityUnsafe(document));

    public void Store(TDoc snapshot) => Locked(() => AddOrUpdateUnsafe(snapshot));

    public void Store(TDoc snapshot, TId id, string tenantId) => Locked(() =>
    {
        SetIdentityUnsafe(snapshot, id);
        AddOrUpdateUnsafe(snapshot);
    });

    public void StoreProjection(TDoc aggregate, IEvent? lastEvent, AggregationScope scope)
        => Locked(() => AddOrUpdateUnsafe(aggregate));

    public void Delete(TId identity) => Locked(() =>
    {
        var existing = FindUnsafe(identity);

        if (existing is not null)
        {
            _context.Remove(existing);
        }
    });

    public void Delete(TId identity, string tenantId) => Delete(identity);

    public void HardDelete(TDoc snapshot) => Locked(() => _context.Remove(snapshot));

    public void HardDelete(TDoc snapshot, string tenantId) => HardDelete(snapshot);

    /// <summary>
    ///     No-op: an EF entity has no soft-delete column for Fisher to flip back.
    /// </summary>
    /// <remarks>
    ///     A no-op rather than a throw for the reason <c>FisherProjectionStorage</c> gives: this is
    ///     reached through shared aggregation code that a <c>ShouldDelete</c> convention can trigger, so
    ///     a projection written against a store where every document is soft-deleted must not fail here
    ///     merely for saying so. A projection that wants the entity back stores it again.
    /// </remarks>
    public void UnDelete(TDoc snapshot)
    {
    }

    public void UnDelete(TDoc snapshot, string tenantId)
    {
    }

    /// <summary>
    ///     Archiving a stream leaves its entity alone, matching Fisher's own projection storage: Fisher
    ///     archives events, and a projection wanting its row removed says so with a <c>ShouldDelete</c>.
    /// </summary>
    public void ArchiveStream(TId sliceId, string tenantId)
    {
    }

    public async Task<TDoc> LoadAsync(TId id, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);

        try
        {
            return (await FindUnsafeAsync(id, cancellation).ConfigureAwait(false))!;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Ids per LoadManyAsync query: one round trip per thousand slices, and an IN list well inside SQLite's
    // parameter limit however the provider translates a parameterized collection.
    private const int LoadManyChunkSize = 1000;

    /// <summary>
    ///     marten#6345 / #6346, Fisher 2.2: the aggregates of every slice in a page, in one query per thousand ids rather
    ///     than one <c>FindAsync</c> round trip each, which made rebuilds of EF Core projections bound by round trips,
    ///     especially for custom groupings that fan one event out into many slices.
    /// </summary>
    /// <remarks>
    ///     The change tracker is still asked first, as <c>FindAsync</c> asked it: a slice whose entity this batch has
    ///     already loaded or created costs no query, and more importantly comes back as the <em>same instance</em> the
    ///     earlier slice mutated. The query for the rest is a tracking query, so EF's identity resolution hands back a
    ///     tracked instance rather than a second copy that would race the first at commit. Rows another tenant owns
    ///     are left out, as <see cref="OwnedByThisTenant" /> leaves them out of a single load.
    /// </remarks>
    public async Task<IReadOnlyDictionary<TId, TDoc>> LoadManyAsync(TId[] identities,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var found = new Dictionary<TId, TDoc>();
            if (identities.Length == 0)
            {
                return found;
            }

            var local = _context.Set<TDoc>().Local;
            var untracked = new List<TId>();

            foreach (var id in identities.Distinct())
            {
                if (local.FindEntryUntyped(KeyValuesFor(id)) is { } entry)
                {
                    if (OwnedByThisTenant(entry.Entity) is { } document)
                    {
                        found[id] = document;
                    }
                }
                else
                {
                    untracked.Add(id);
                }
            }

            var keyName = IdentityPropertyName;
            var compositeTenantKey = IsTenanted && KeyProperties.Contains(TenantIdProperty);
            var tenantId = TenantId;

            foreach (var chunk in untracked.Chunk(LoadManyChunkSize))
            {
                // A list rather than the chunk array: with C# 14's first-class spans, array.Contains can bind to
                // MemoryExtensions.Contains, which not every supported EF Core version translates
                var ids = chunk.ToList();
                var query = _context.Set<TDoc>()
                    .AsTracking()
                    .Where(x => ids.Contains(EF.Property<TId>(x, keyName)));

                if (compositeTenantKey)
                {
                    query = query.Where(x => EF.Property<string>(x, TenantIdProperty) == tenantId);
                }

                foreach (var entity in await query.ToListAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (OwnedByThisTenant(entity) is { } document)
                    {
                        found[IdentityUnsafe(document)] = document;
                    }
                }
            }

            return found;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Locked(Action action)
    {
        _gate.Wait();

        try
        {
            action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private T Locked<T>(Func<T> func)
    {
        _gate.Wait();

        try
        {
            return func();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetIdentityUnsafe(TDoc document, TId identity)
    {
        _context.Entry(document).Property(IdentityPropertyName).CurrentValue = identity;
    }

    private TId IdentityUnsafe(TDoc document)
        => (TId)_context.Entry(document).Property(IdentityPropertyName).CurrentValue!;

    /// <summary>
    ///     The name of <see cref="IHasTenantId.TenantId" />, which is what an entity carrying its tenant
    ///     exposes to EF — and which may be part of its primary key (fisher#334).
    /// </summary>
    private const string TenantIdProperty = nameof(IHasTenantId.TenantId);

    /// <summary>
    ///     Whether the entity carries its tenant, in which case every write stamps it and every read is
    ///     scoped by it (fisher#334).
    /// </summary>
    private static readonly bool IsTenanted = typeof(IHasTenantId).IsAssignableFrom(typeof(TDoc));

    private IReadOnlyList<string>? _keyProperties;

    /// <summary>
    ///     The primary key's properties in EF's order, which is the order <c>Find</c> takes values in.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Named rather than assumed to be called <c>Id</c>, and refused rather than guessed when the
    ///         entity has no key, or a composite one that is not "the identity plus the tenant" — a
    ///         projection keyed on something EF does not consider the identity would write rows that no
    ///         later slice could ever find again.
    ///     </para>
    ///     <para>
    ///         <b>A composite <c>(TenantId, Id)</c> key is accepted for a tenanted entity</b>, and is what
    ///         lets two tenants' streams share an id under conjoined tenancy — the key the Fisher document
    ///         table uses for the same reason.
    ///     </para>
    /// </remarks>
    private IReadOnlyList<string> KeyProperties
    {
        get
        {
            if (_keyProperties is not null)
            {
                return _keyProperties;
            }

            var key = _context.Model.FindEntityType(typeof(TDoc))?.FindPrimaryKey();
            var names = key?.Properties.Select(x => x.Name).ToArray() ?? [];

            var identities = names.Where(x => !(IsTenanted && x == TenantIdProperty)).ToArray();

            if (names.Length == 0 || identities.Length != 1)
            {
                throw new InvalidOperationException(
                    $"'{typeof(TDoc).Name}' needs a single-property primary key to be projected into by "
                    + $"Fisher, and EF Core reports {(names.Length == 0 ? "none" : string.Join(", ", names))}. "
                    + "A projection's identity is one value, so the only composite key Fisher can map is "
                    + $"({TenantIdProperty}, Id) on an entity implementing ITenanted.");
            }

            return _keyProperties = names;
        }
    }

    private string IdentityPropertyName => KeyProperties.Single(x => !(IsTenanted && x == TenantIdProperty));

    private object?[] KeyValuesFor(object identity)
        => KeyProperties.Select(x => IsTenanted && x == TenantIdProperty ? TenantId : identity).ToArray();

    /// <summary>
    ///     This tenant's row for an identity, or null.
    /// </summary>
    /// <remarks>
    ///     With an id-only key, a row another tenant wrote under the same id is <em>not</em> this
    ///     tenant's and is not handed back: folding onto it would silently rewrite another tenant's
    ///     entity. The later insert then fails on the key, which is the loud answer — and the reason a
    ///     conjoined store sharing stream ids between tenants wants the composite key.
    /// </remarks>
    private TDoc? FindUnsafe(object identity) => OwnedByThisTenant(_context.Find<TDoc>(KeyValuesFor(identity)));

    private async Task<TDoc?> FindUnsafeAsync(object identity, CancellationToken token)
        => OwnedByThisTenant(await _context.FindAsync<TDoc>(KeyValuesFor(identity), token).ConfigureAwait(false));

    private TDoc? OwnedByThisTenant(TDoc? document)
        => document is IHasTenantId tenanted && tenanted.TenantId is { } owner && owner != TenantId
            ? null
            : document;

    /// <remarks>
    ///     A projection hands over whatever its <c>Apply</c> methods produced, which may be an instance
    ///     EF has never seen — a <c>Create</c> method's return value, or a record rebuilt by a
    ///     <c>with</c> expression. Detached means "look for the row this replaces", and copying onto the
    ///     tracked instance rather than attaching the new one is what keeps a second slice's reference
    ///     to the same entity valid.
    /// </remarks>
    private void AddOrUpdateUnsafe(TDoc entity)
    {
        // Stamped before EF looks at the key, since the tenant may be half of it (fisher#334).
        if (entity is IHasTenantId tenanted)
        {
            tenanted.TenantId = TenantId;
        }

        var entry = _context.Entry(entity);

        switch (entry.State)
        {
            case EntityState.Detached:
                var identity = entry.Property(IdentityPropertyName).CurrentValue;
                var existing = identity is null ? null : FindUnsafe(identity);

                if (existing is not null && !ReferenceEquals(existing, entity))
                {
                    _context.Entry(existing).CurrentValues.SetValues(entity);
                }
                else
                {
                    _context.Add(entity);
                }

                break;

            case EntityState.Deleted:
                // A slice that deleted and then re-stored means the row should be there.
                entry.State = EntityState.Modified;
                break;

            case EntityState.Unchanged:
                entry.State = EntityState.Modified;
                break;

            // Added and Modified are already what they need to be.
        }
    }
}
