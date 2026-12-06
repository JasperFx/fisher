using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Fisher.Storage;

/// <summary>
///     One tenant, and where its data lives (fisher#58).
/// </summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="ConnectionString">The SQLite connection string for that tenant's file.</param>
/// <param name="IsActive">
///     Whether the tenant may be used. A suspended tenant is refused rather than forgotten — see
///     <see cref="ITenantSource" />.
/// </param>
public sealed record TenantRegistration(string TenantId, string ConnectionString, bool IsActive = true);

/// <summary>
///     Where the set of tenants comes from, when it is not fixed at configuration time (fisher#58).
/// </summary>
/// <remarks>
///     <para>
///         <b>This shape is viable on SQLite in a way it is not on either sibling.</b> Provisioning a
///         tenant here is a file plus a migration — cheap enough to do on first use, which is exactly
///         what makes "a tenant appears without a restart" a reasonable thing to offer. On PostgreSQL
///         or SQL Server the same act is a CREATE DATABASE and an operational decision.
///     </para>
///     <para>
///         <b><see cref="TryFind" /> is synchronous and <see cref="AllAsync" /> is not, and the split is
///         forced rather than untidy.</b> <see cref="ITenancy.DatabaseFor" /> is reached from
///         <c>OpenSession</c>, which has no <c>await</c> to offer — so the hot path has to be answerable
///         without I/O. The convention source manages that trivially (a tenant id maps to a path);
///         a source backed by an application's own tenants table caches, and refreshes through
///         <see cref="AllAsync" />. Enumerating every tenant, by contrast, is a startup and daemon
///         concern where an <c>await</c> is available.
///     </para>
///     <para>
///         <b>Nothing here deletes anything, deliberately.</b> Deprovisioning a tenant on SQLite means
///         deleting a file, which is the cheapest and the most irreversible operation any Critter Stack
///         store could offer — and Fisher cannot know whether that file is backed up. So a tenant is
///         suspended (<see cref="TenantRegistration.IsActive" />) or dropped from the source, and its
///         file stays where an operator can archive it, copy it, or remove it themselves.
///     </para>
/// </remarks>
public interface ITenantSource
{
    /// <summary>
    ///     Resolve one tenant without I/O, for the session path.
    /// </summary>
    /// <returns>False when this source does not know the tenant.</returns>
    bool TryFind(string tenantId, out TenantRegistration registration);

    /// <summary>
    ///     Every tenant known right now — read at startup, and whenever the daemon looks for databases
    ///     that have appeared since.
    /// </summary>
    ValueTask<IReadOnlyList<TenantRegistration>> AllAsync(CancellationToken token = default);

    /// <summary>
    ///     Find a tenant only if it already exists — a lookup that must not bring one into being
    ///     (fisher#390).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         What a diagnostic, explorer or monitoring read asks, where <see cref="TryFind" /> is what a
    ///         session asks. The two differ only for a source that answers for ids nobody registered:
    ///         <see cref="DirectoryTenantSource" /> resolves any valid id so that a new tenant works with
    ///         no registration step, which is right for a session and wrong for a console. A typo in a
    ///         tenant picker would otherwise create a database file, and from then on a permanent tenant
    ///         the daemon's poller starts projecting.
    ///     </para>
    ///     <para>
    ///         Default-implemented as <see cref="TryFind" />, because every other source already refuses
    ///         an id it was not told about — and because this interface is public, so an abstract member
    ///         would be a breaking change.
    ///     </para>
    /// </remarks>
    bool TryFindExisting(string tenantId, out TenantRegistration registration)
        => TryFind(tenantId, out registration);

    /// <summary>
    ///     Set by <see cref="DynamicTenancy" />, for a source to call when a tenant stops being
    ///     routable — suspended, or dropped from the source (fisher#213).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Without it, suspending a tenant the store has already resolved does nothing.</b>
    ///         <see cref="DynamicTenancy" /> caches a <see cref="FisherDatabase" /> per tenant and
    ///         <see cref="ITenancy.DatabaseFor" /> answers from that cache, so a suspension used to take
    ///         effect only for a tenant nothing had opened yet — which is the opposite of what an
    ///         operator switching a tenant off means, and it made "restart the process" part of the
    ///         procedure.
    ///     </para>
    ///     <para>
    ///         <b>A callback rather than a check on the resolution path</b>, because
    ///         <see cref="TryFind" /> is on the session-open hot path and the convention source builds
    ///         a connection string on every call — consulting it per session would be a real cost to
    ///         make a rare event immediate. Revocation is rare, so it pays for itself.
    ///     </para>
    ///     <para>
    ///         Default-implemented as a no-op pair, so a source written before this — or one that
    ///         genuinely never revokes — needs no change.
    ///     </para>
    /// </remarks>
    Action<string>? OnTenantRevoked
    {
        get => null;
        set { }
    }
}

/// <summary>
///     Tenants as files in one directory, named <c>&lt;tenantId&gt;.db</c> (fisher#58).
/// </summary>
/// <remarks>
///     <para>
///         The default, and the reason <c>TenantDatabases.InDirectory</c> existed in stage 1 before
///         anything needed it: a tenant that appears at runtime has no configuration line to carry a
///         path, so a convention is the only thing that can name its file.
///     </para>
///     <para>
///         <b>Any tenant id resolves</b>, whether or not its file exists yet — which is what makes a new
///         tenant work with no registration step at all. The file and its schema are created the first
///         time something opens a connection to it. Enumeration, by contrast, reports only the files
///         that are actually there.
///     </para>
/// </remarks>
public sealed class DirectoryTenantSource : ITenantSource
{
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, bool> _suspended = new(StringComparer.OrdinalIgnoreCase);

    public DirectoryTenantSource(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    /// <inheritdoc />
    public Action<string>? OnTenantRevoked { get; set; }

    /// <summary>
    ///     Suspend a tenant. Its file is untouched; sessions for it are refused until it is resumed.
    /// </summary>
    /// <remarks>
    ///     Takes effect immediately, including for a tenant the store has already resolved — see
    ///     <see cref="ITenantSource.OnTenantRevoked" />.
    /// </remarks>
    public void Suspend(string tenantId)
    {
        _suspended[tenantId] = true;
        OnTenantRevoked?.Invoke(tenantId);
    }

    /// <inheritdoc cref="Suspend" />
    public void Resume(string tenantId) => _suspended.TryRemove(tenantId, out _);

    public bool TryFind(string tenantId, out TenantRegistration registration)
    {
        registration = new TenantRegistration(tenantId, PathFor(tenantId),
            IsActive: !_suspended.ContainsKey(tenantId));

        return true;
    }

    /// <summary>
    ///     A tenant exists under this convention when its file does (fisher#390).
    /// </summary>
    /// <remarks>
    ///     The same test <see cref="AllAsync" /> enumerates by, so the tenants a console can open are
    ///     exactly the tenants the daemon's poller would find. <see cref="TenantFileName.PathFor" />
    ///     resolves the default tenant's legacy file name too (fisher#325), and still refuses an id that
    ///     is not a valid file name before anything touches the disk.
    /// </remarks>
    public bool TryFindExisting(string tenantId, out TenantRegistration registration)
    {
        TryFind(tenantId, out registration);
        return File.Exists(TenantFileName.PathFor(_directory, tenantId));
    }

    public ValueTask<IReadOnlyList<TenantRegistration>> AllAsync(CancellationToken token = default)
    {
        var found = Directory.Exists(_directory)
            ? Directory.EnumerateFiles(_directory, "*.db")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(x => !string.IsNullOrEmpty(x))
                // The default tenant's file is not named for its id (fisher#325), and a store that
                // predates the rename may hold the legacy name as well — one registration either way.
                .Select(x => TenantFileName.TenantIdForFileStem(x!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(x => new TenantRegistration(x, PathFor(x), !_suspended.ContainsKey(x)))
                .ToList()
            : [];

        return ValueTask.FromResult<IReadOnlyList<TenantRegistration>>(found);
    }

    /// <summary>
    ///     The connection string for a tenant's file, refusing an id that would not be a safe file name
    ///     (fisher#318).
    /// </summary>
    /// <remarks>
    ///     <b>Any tenant id resolving is what makes this convention work, and it is also what makes the
    ///     check necessary</b> — there is no registration step to act as a gate, so this is the only
    ///     place between a caller's string and a file on disk. See <see cref="TenantFileName" />.
    /// </remarks>
    private string PathFor(string tenantId)
        => new SqliteConnectionStringBuilder { DataSource = TenantFileName.PathFor(_directory, tenantId) }
            .ToString();
}

/// <summary>
///     Tenants an application registers by hand, at any time (fisher#58).
/// </summary>
/// <remarks>
///     For the common case the issue anticipated — the application already has a tenants table of its
///     own and pushes into this as it changes — and for tests. A source reading that table directly is
///     an application's to write; the interface is small precisely so that it can be.
/// </remarks>
public sealed class InMemoryTenantSource : ITenantSource
{
    private readonly ConcurrentDictionary<string, TenantRegistration> _tenants =
        new(StringComparer.OrdinalIgnoreCase);

    public InMemoryTenantSource Add(string tenantId, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _tenants[tenantId] = new TenantRegistration(tenantId, connectionString);

        return this;
    }

    /// <summary>
    ///     Suspend or resume a tenant, leaving its file alone.
    /// </summary>
    public void SetActive(string tenantId, bool isActive)
    {
        if (_tenants.TryGetValue(tenantId, out var existing))
        {
            _tenants[tenantId] = existing with { IsActive = isActive };

            if (!isActive)
            {
                OnTenantRevoked?.Invoke(tenantId);
            }
        }
    }

    /// <summary>
    ///     Stop resolving a tenant. Its file is not deleted — see <see cref="ITenantSource" />.
    /// </summary>
    public void Remove(string tenantId)
    {
        if (_tenants.TryRemove(tenantId, out _))
        {
            OnTenantRevoked?.Invoke(tenantId);
        }
    }

    /// <inheritdoc />
    public Action<string>? OnTenantRevoked { get; set; }

    public bool TryFind(string tenantId, out TenantRegistration registration)
        => _tenants.TryGetValue(tenantId, out registration!);

    /// <summary>
    ///     Every tenant registered so far, read without I/O while the store is being built (fisher#733).
    /// </summary>
    internal IEnumerable<TenantRegistration> Registrations => _tenants.Values;

    public ValueTask<IReadOnlyList<TenantRegistration>> AllAsync(CancellationToken token = default)
        => ValueTask.FromResult<IReadOnlyList<TenantRegistration>>(_tenants.Values.ToList());
}

/// <summary>
///     A tenant that exists but has been suspended.
/// </summary>
/// <remarks>
///     <para>
///         Distinct from <see cref="UnknownTenantException" /> on purpose: "this tenant is switched
///         off" and "there is no such tenant" are different operational situations, and an application
///         handling one should not have to guess which it got.
///     </para>
///     <para>
///         <b>Subclasses the shared <see cref="JasperFx.MultiTenancy.DisabledTenantException" /></b>
///         (jasperfx#875 / #882, in JasperFx 2.74.0) — and, like fisher#307's archiving exception, the
///         lift took <em>this</em> type as its canonical shape. Marten's and Polecat's master-table
///         tenancies both report a disabled row as <c>UnknownTenantIdException</c>, so the operator who
///         just disabled a tenant reads "Unknown tenant id" about one that is still there and was
///         turned off on purpose.
///     </para>
///     <para>
///         <b>The shared type derives from <see cref="JasperFx.MultiTenancy.UnknownTenantIdException" />,
///         so this now does too — and that is a widening rather than a change of meaning.</b> A
///         disabled tenant still refuses the session; it refuses it for a reason the store can name. An
///         existing <c>catch (UnknownTenantIdException)</c> starts catching it, which is the upstream
///         intent, and the distinction this type exists for is untouched: Fisher's own
///         <see cref="UnknownTenantException" /> is a different class, so nothing that told the two
///         apart stops being able to.
///     </para>
///     <para>
///         Through the protected message-overriding constructor, so the canonical wording cannot
///         silently move Fisher's.
///         The two do differ, and deliberately: Fisher's names the tenant's <em>database file</em> and
///         says it is untouched, which is the thing an operator actually wants to know about a store
///         whose tenants are files and which never deletes one.
///     </para>
///     <para>
///         ⚠️ <b>The name still collides.</b> A file importing both <c>Fisher.Storage</c> and
///         <c>JasperFx.MultiTenancy</c> gets CS0104 and has to qualify — subclassing does not fix
///         that, and could not. Kept in <c>Fisher.Storage</c> beside
///         <see cref="UnknownTenantException" /> rather than moved to <c>Fisher.Exceptions</c>:
///         the two answer the same question and should be found in the same place, and moving either
///         is a breaking change to a <c>using</c> for no behavioural gain (fisher#321).
///     </para>
/// </remarks>
public class DisabledTenantException : JasperFx.MultiTenancy.DisabledTenantException
{
    internal DisabledTenantException(string tenantId)
        : base($"Tenant '{tenantId}' is registered but suspended, so this store will not open a session "
               + "for it. Resume it through the ITenantSource that owns it. Its database file is "
               + "untouched — Fisher never deletes a tenant's data.", tenantId)
    {
        // fisher#719: Fisher's own page rather than the shared one the base sets, since the wording is Fisher's.
        // The base's Message appends whichever link is set, once.
        HelpLink = Fisher.Exceptions.FisherErrorReference.DisabledTenant;
    }
}
