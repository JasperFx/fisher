using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Fisher.Storage;

/// <summary>
///     The <see cref="IEventDatabase" /> half of <see cref="FisherDatabase" /> — everything the async
///     daemon needs to read and record progress.
/// </summary>
/// <remarks>
///     <para>
///         The daemon machinery itself is JasperFx's: the coordinator, the subscription agents, the
///         shard tracker, the throttling and retry loaders are all shared. What a store supplies is the
///         storage seam, which is this plus the high-water detector, the event loader and the
///         projection batch.
///     </para>
///     <para>
///         Every read here opens its own connection through the store's resilience pipeline. The
///         database has no session to borrow one from, and the daemon runs on its own threads — sharing
///         a session's connection would put daemon reads and application writes on the same SQLite
///         handle, which is exactly what WAL exists to avoid.
///     </para>
/// </remarks>
public partial class FisherDatabase : IEventDatabase
{
    private ShardStateTracker? _tracker;
    private object? _trackerLock;

    /// <summary>
    ///     The daemon's in-memory view of where each shard has reached.
    /// </summary>
    /// <remarks>
    ///     Created lazily with a null logger. The daemon replaces it with a logging one when it starts,
    ///     which is why the setter exists — the tracker outlives any single daemon run.
    ///     <para>
    ///         Created once under a lock rather than by <c>??=</c> (fisher#762): the daemon's constructor reads it
    ///         while sessions and status reads may be reading it for the first time too, and two trackers would leave
    ///         one side watching a tracker the daemon never publishes to.
    ///     </para>
    /// </remarks>
    public ShardStateTracker Tracker
    {
        get => Volatile.Read(ref _tracker) ?? LazyInitializer.EnsureInitialized(ref _tracker, ref _trackerLock,
            () => new ShardStateTracker(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
        internal set => Volatile.Write(ref _tracker, value);
    }

    public Uri DatabaseUri => Describe().DatabaseUri();

    public string StorageIdentifier => Identifier;

    /// <summary>
    ///     Run <paramref name="action" /> through <see cref="StoreOptions.ResiliencePipeline" />, for a
    ///     collaborator such as the high-water detector that holds this database but not its options.
    /// </summary>
    internal async Task<T> ExecuteResilientlyAsync<T>(Func<CancellationToken, ValueTask<T>> action,
        CancellationToken token)
        => await _options.ResiliencePipeline.ExecuteAsync(action, token).ConfigureAwait(false);

    /// <summary>
    ///     Run a diagnostic read, answering <paramref name="whenStorageIsMissing" /> rather than throwing
    ///     when the table or column it reads does not exist (fisher#332).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         These are the reads a monitoring console makes, usually on a timer, and the likeliest reason
    ///         one fails is that the schema has not been applied yet — which is precisely when a console
    ///         is most likely to be pointed at the store, in the window before
    ///         <c>ApplyAllDatabaseChangesOnStartup()</c> has run. "No shards, no dead letters, sequence
    ///         zero" is the true answer about a store with no event tables; a raw
    ///         <c>no such table</c> answers nothing and fails the whole page over one number. Marten
    ///         made the same call in marten#5512.
    ///     </para>
    ///     <para>
    ///         <b>Keyed on the exception rather than on configuration</b>, because configuration cannot
    ///         say whether the schema has been applied yet. And narrowed to the two missing-storage
    ///         errors, where the call-site wrappers this replaced caught bare <see cref="Exception" /> and
    ///         so swallowed a genuine connection or corruption failure just as readily.
    ///     </para>
    ///     <para>
    ///         <b>Outside the resilience pipeline</b>, so a missing table is answered at once rather than
    ///         being offered to a retry policy first. <b>Reads only</b>: a progression or dead-letter
    ///         <em>write</em> that silently did nothing would be far worse than one that failed.
    ///     </para>
    /// </remarks>
    private async Task<T> ReadWhenStorageExistsAsync<T>(Func<CancellationToken, ValueTask<T>> read,
        T whenStorageIsMissing, CancellationToken token)
    {
        try
        {
            return await _options.ResiliencePipeline.ExecuteAsync(read, token).ConfigureAwait(false);
        }
        catch (Exception e) when (SqliteSchemaErrors.IsMissingStorage(e))
        {
            return whenStorageIsMissing;
        }
    }

    /// <summary>
    ///     How far one shard has processed.
    /// </summary>
    /// <remarks>
    ///     Zero for a shard with no row yet, which is what the daemon reads as "start from the
    ///     beginning" — a missing row and a row at zero mean the same thing and neither is an error.
    /// </remarks>
    public async Task<long> ProjectionProgressFor(ShardName name, CancellationToken token = default)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"select last_seq_id from {_events.ProgressionTableName} where name = @name";
            command.Parameters.AddWithValue("@name", name.Identity);

            var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is null or DBNull ? 0L : Convert.ToInt64(result);
        }, 0L, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     One shard's progression row, with what says whether an agent is running it, or null when there is
    ///     no row (fisher#629).
    /// </summary>
    /// <remarks>
    ///     The input to <see cref="JasperFx.Events.Daemon.IdentityRebuildGuard.IsLive" /> for
    ///     <c>Advanced.RebuildSingleStreamAsync</c>: <c>last_updated</c> always, and the agent status,
    ///     heartbeat and node only under extended progression tracking, which is the only time they are
    ///     written.
    /// </remarks>
    internal async Task<ShardState?> ReadShardLivenessAsync(string shardIdentity, CancellationToken token)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            var extended = _events.EnableExtendedProgressionTracking;
            var columns = extended
                ? "last_seq_id, last_updated, agent_status, heartbeat, running_on_node"
                : "last_seq_id, last_updated";

            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"select {columns} from {_events.ProgressionTableName} where name = @name";
            command.Parameters.AddWithValue("@name", shardIdentity);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;

            var state = new ShardState(shardIdentity, reader.GetInt64(0))
            {
                LastUpdated = reader.IsDBNull(1) ? null : SqliteTimestamp.FromDatabaseValue(reader.GetString(1))
            };

            if (extended)
            {
                state.AgentStatus = reader.IsDBNull(2) ? null : reader.GetString(2);
                state.LastHeartbeat = reader.IsDBNull(3) ? null : SqliteTimestamp.FromDatabaseValue(reader.GetString(3));
                state.RunningOnNode = reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4));
            }

            return state;
        }, (ShardState?)null, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Every shard's progress, including the high-water row.
    /// </summary>
    /// <remarks>
    ///     Under extended progression tracking each state also carries the agent status, pause reason, heartbeat,
    ///     node, parked count and the shard's failure, as Marten's does (fisher#661, marten#6122). That is what lets
    ///     a monitor reading the database, rather than a live daemon, see that a shard is paused and why.
    /// </remarks>
    public async Task<IReadOnlyList<ShardState>> AllProjectionProgress(CancellationToken token = default)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            // fisher#654: parked_count is written only under extended progression tracking, so it is read only
            // then. Null is a shard that doesn't park, or a row no agent has written it to yet.
            // fisher#661: the same for the status and failure columns. The columns themselves are always
            // created (fisher#664), but a file shaped by Fisher 1 under AutoCreate.None may not have them yet.
            var extended = _events.EnableExtendedProgressionTracking;
            var columns = extended
                ? "name, last_seq_id, last_updated, parked_count, heartbeat, agent_status, pause_reason, " +
                  "running_on_node, failure_category, failure_event_sequence, failure_event_type, failure_event_tenant_id"
                : "name, last_seq_id, last_updated";

            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"select {columns} from {_events.ProgressionTableName}";

            var states = new List<ShardState>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // fisher#363 / jasperfx#924: the row's own last_updated, which is liveness rather than
                // progress — on the high-water row it moves on an idle cycle too (fisher#60), so a
                // monitor can tell "caught up, nothing new" from "no longer maintained". Parsed through
                // SqliteTimestamp, whose AssumeUniversal is what keeps the zone-less text UTC rather than
                // local; the column is NOT NULL with a default, so the null arm is only a guard.
                var state = new ShardState(reader.GetString(0), reader.GetInt64(1))
                {
                    LastUpdated = reader.IsDBNull(2) ? null : SqliteTimestamp.FromDatabaseValue(reader.GetString(2))
                };

                if (extended)
                {
                    readExtendedProgression(reader, state);
                }

                states.Add(state);
            }

            return (IReadOnlyList<ShardState>)states;
        }, (IReadOnlyList<ShardState>)Array.Empty<ShardState>(), token).ConfigureAwait(false);
    }

    // fisher#661: the extended progression columns of AllProjectionProgress, from ordinal 3 on
    private static void readExtendedProgression(SqliteDataReader reader, ShardState state)
    {
        state.ParkedCount = reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3));
        state.LastHeartbeat = reader.IsDBNull(4) ? null : SqliteTimestamp.FromDatabaseValue(reader.GetString(4));
        state.AgentStatus = reader.IsDBNull(5) ? null : reader.GetString(5);
        state.PauseReason = reader.IsDBNull(6) ? null : reader.GetString(6);
        state.RunningOnNode = reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7));

        state.Failure = buildFailure(
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            state);
    }

    /// <summary>
    ///     The exception type of a failure read back from the progression row, where exception types are not stored.
    ///     The same sentinel Marten uses.
    /// </summary>
    internal const string UnknownExceptionType = "Unknown";

    // fisher#661, as Marten's ShardStateSelector does it: the row holds less than a ShardFailure, by design.
    // failure_category says whether there is a failure at all, and is stored by enum name. PauseReason is the
    // failure's detail, and the heartbeat is stamped when the failure is classified, so it stands in for OccurredAt.
    private static ShardFailure? buildFailure(string? category, long? sequence, string? eventTypeName,
        string? tenantId, ShardState state)
    {
        if (string.IsNullOrEmpty(category) || !Enum.TryParse<ShardFailureCategory>(category, out var parsed))
        {
            return null;
        }

        var detail = state.PauseReason ?? string.Empty;

        return new ShardFailure
        {
            Category = parsed,
            ExceptionType = UnknownExceptionType,
            RootExceptionType = UnknownExceptionType,
            Message = detail,
            Detail = detail,
            OccurredAt = state.LastHeartbeat ?? default,
            Event = sequence.HasValue
                ? new EventFailureDetails { Sequence = sequence.Value, EventTypeName = eventTypeName, TenantId = tenantId }
                : null
        };
    }

    /// <summary>
    ///     The high-water poll's two inputs — the mark's recorded position and the highest sequence
    ///     physically present — in one statement on one connection.
    /// </summary>
    /// <remarks>
    ///     The high-water agent asks both questions on every poll cycle, forever. Reading them through
    ///     <see cref="ProjectionProgressFor" /> and <see cref="FetchHighestEventSequenceNumber" />
    ///     costs two pooled connections per tick, each paying the per-connection PRAGMA batch
    ///     <c>SqliteDataSource</c> applies — pure overhead for a loop that idles at
    ///     <c>SlowPollingTime</c>. Those two methods stay for their other callers; this read exists for
    ///     the poll loop. The subselects preserve their semantics exactly: a missing progression row
    ///     reads as zero, and an empty events table reads as zero.
    /// </remarks>
    internal async Task<(long LastMark, long HighestSequence)> FetchHighWaterInputsAsync(ShardName name,
        CancellationToken token)
    {
        return await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   select coalesce((select last_seq_id from {_events.ProgressionTableName} where name = @name), 0),
                                          (select coalesce(max(seq_id), 0) from {_events.EventsTableName})
                                   """;
            command.Parameters.AddWithValue("@name", name.Identity);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);

            return (reader.GetInt64(0), reader.GetInt64(1));
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The high-water row, with the time its poll loop last stamped it — or null when the daemon has
    ///     never run against this database.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         fisher#60. Separate from <see cref="AllProjectionProgress" />, which returns every shard's
    ///         row to keep one. That read carries <c>last_updated</c> too since jasperfx#924 gave
    ///         <see cref="ShardState" /> a field for it (fisher#363); this one predates the field and
    ///         stays for its caller, the health check.
    ///     </para>
    ///     <para>
    ///         The age of <c>last_updated</c> is a liveness signal precisely because
    ///         <c>FisherHighWaterDetector</c> re-stamps it on an idle cycle — see
    ///         <see cref="EventStoreOptions.HighWaterLivenessInterval" />. With that turned off it moves
    ///         only when the mark advances, which says nothing about whether the loop is running.
    ///     </para>
    /// </remarks>
    public async Task<HighWaterStatus?> FetchHighWaterStatusAsync(CancellationToken token = default)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   select last_seq_id, last_updated
                                   from {_events.ProgressionTableName}
                                   where name = @name
                                   """;
            command.Parameters.AddWithValue("@name", ShardState.HighWaterMark);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            return new HighWaterStatus(reader.GetInt64(0), SqliteTimestamp.FromDatabaseValue(reader.GetString(1)));
        }, (HighWaterStatus?)null, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Drop one shard's progress row by its exact identity.
    /// </summary>
    /// <remarks>
    ///     Exact equality rather than a prefix match, so ejecting <c>tally:All</c> cannot also drop
    ///     <c>tally:AllOther</c>. A missing row is a clean no-op — the abstraction deliberately targets
    ///     orphaned shards that may never have been registered.
    /// <para>
    ///     <b>A missing table is the same no-op as a missing row</b> (fisher#396, Marten's #5511). On a
    ///     file whose schema has not been applied there is no row to drop, so the delete answers the way
    ///     it would for an absent row rather than throwing <c>no such table</c>. That is not the
    ///     "a write that silently did nothing" hazard <see cref="ReadWhenStorageExistsAsync{T}" /> warns
    ///     about: what the caller asked for — no progress recorded for this shard — is true either way.
    ///     Deliberately does not provision the table, for fisher#332's reason.
    /// </para>
    /// </remarks>
    public async Task DeleteProjectionProgressByShardNameAsync(string shardIdentity,
        CancellationToken token = default)
    {
        try
        {
            await _options.ResiliencePipeline.ExecuteAsync(async ct =>
            {
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = $"delete from {_events.ProgressionTableName} where name = @name";
                command.Parameters.AddWithValue("@name", shardIdentity);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (Exception e) when (SqliteSchemaErrors.IsMissingStorage(e))
        {
            // Nothing to delete — see the remarks.
        }

        // fisher#652: ejecting a retired projection version takes its parked rows and its slice index rows too
        await DeleteParkedAndSliceIndexAboveAsync(shardIdentity, null, token).ConfigureAwait(false);
    }

    // ---- projection start floors (fisher#471, jasperfx#809) ----

    /// <summary>
    ///     The persisted start floor of <paramref name="projectionName" />, or null when none is stored.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Floors live in <c>fi_projection_floors</c> rather than on the progression row, because a
    ///         rebuild deletes the progression row and the floor has to survive that — see
    ///         <c>ProjectionFloorsTable</c>. Keyed by the projection name without its version, and a tenant.
    ///     </para>
    ///     <para>
    ///         A missing table answers null, as the monitoring reads do (fisher#332): a store whose schema
    ///         predates the table has no floor stored, which is the true answer.
    ///     </para>
    /// </remarks>
    public Task<long?> FetchProjectionFloorAsync(string projectionName, string? tenantId,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);

        return ReadWhenStorageExistsAsync<long?>(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"select floor from {_events.ProjectionFloorsTableName} where projection_name = @name and tenant_id = @tenant";
            BindFloorKey(command, projectionName, tenantId);

            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long floor ? floor : null;
        }, null, token);
    }

    /// <summary>
    ///     Store <paramref name="floor" /> only if no floor is stored yet, and return the floor stored
    ///     afterwards — the winner of any race.
    /// </summary>
    /// <remarks>
    ///     <b>One statement, so the insert and the read-back cannot be split by another writer.</b> The
    ///     conflict branch is a self-assignment that exists only so <c>returning</c> has a row to return:
    ///     <c>do nothing</c> returns no row at all, which would need a second statement and a window
    ///     between them. Concurrent first starts on several nodes all get the one stored value, because
    ///     SQLite takes one writer at a time and the loser's statement sees the winner's row.
    /// </remarks>
    public async Task<long> TrySetProjectionFloorAsync(string projectionName, string? tenantId, long floor,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);

        await EnsureEventStorageAsync(token).ConfigureAwait(false);

        return await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   insert into {_events.ProjectionFloorsTableName} (projection_name, tenant_id, floor, last_updated)
                                   values (@name, @tenant, @floor, {SqliteTimestamp.NowExpression})
                                   on conflict (projection_name, tenant_id) do update set floor = floor
                                   returning floor
                                   """;
            BindFloorKey(command, projectionName, tenantId);
            command.Parameters.AddWithValue("@floor", floor);

            return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The operator's override: set the floor unconditionally, or clear it with a null
    ///     <paramref name="floor" />. Reprocesses nothing by itself.
    /// </summary>
    public async Task SetProjectionFloorAsync(string projectionName, string? tenantId, long? floor,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);

        await EnsureEventStorageAsync(token).ConfigureAwait(false);

        await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();

            command.CommandText = floor is null
                ? $"delete from {_events.ProjectionFloorsTableName} where projection_name = @name and tenant_id = @tenant"
                : $"""
                   insert into {_events.ProjectionFloorsTableName} (projection_name, tenant_id, floor, last_updated)
                   values (@name, @tenant, @floor, {SqliteTimestamp.NowExpression})
                   on conflict (projection_name, tenant_id) do update
                     set floor = excluded.floor, last_updated = excluded.last_updated
                   """;

            BindFloorKey(command, projectionName, tenantId);

            if (floor is not null)
            {
                command.Parameters.AddWithValue("@floor", floor.Value);
            }

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private static void BindFloorKey(SqliteCommand command, string projectionName, string? tenantId)
    {
        command.Parameters.AddWithValue("@name", projectionName);
        command.Parameters.AddWithValue("@tenant", tenantId ?? Fisher.Events.Schema.ProjectionFloorsTable.StoreGlobalTenant);
    }

    // ---- event-range marks (jasperfx#1215 / #1222) ----

    /// <summary>
    ///     The event-range mark stored under <paramref name="key" /> for <paramref name="tenantId" />, or null when
    ///     none is stored.
    /// </summary>
    /// <remarks>
    ///     Stored in <c>fi_event_range_marks</c> the way the projection floors are stored, so a mark outlives
    ///     rebuild teardown and data cleaning. A missing table answers null, as the floors do.
    /// </remarks>
    public Task<long?> FetchEventRangeMarkAsync(string key, string? tenantId, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return ReadWhenStorageExistsAsync<long?>(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"select mark from {_events.EventRangeMarksTableName} where mark_key = @key and tenant_id = @tenant";
            BindRangeMarkKey(command, key, tenantId);

            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long mark ? mark : null;
        }, null, token);
    }

    /// <summary>
    ///     Store <paramref name="mark" /> only if no mark is stored yet, and return the mark stored afterwards, the
    ///     winner of any race.
    /// </summary>
    /// <remarks>
    ///     One statement, for the reason <see cref="TrySetProjectionFloorAsync" /> gives.
    /// </remarks>
    public async Task<long> TrySetEventRangeMarkAsync(string key, string? tenantId, long mark,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await EnsureEventStorageAsync(token).ConfigureAwait(false);

        return await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   insert into {_events.EventRangeMarksTableName} (mark_key, tenant_id, mark, last_updated)
                                   values (@key, @tenant, @mark, {SqliteTimestamp.NowExpression})
                                   on conflict (mark_key, tenant_id) do update set mark = mark
                                   returning mark
                                   """;
            BindRangeMarkKey(command, key, tenantId);
            command.Parameters.AddWithValue("@mark", mark);

            return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Set the mark under <paramref name="key" /> unconditionally, or clear it with a null
    ///     <paramref name="mark" />. Runs nothing by itself.
    /// </summary>
    public async Task SetEventRangeMarkAsync(string key, string? tenantId, long? mark,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await EnsureEventStorageAsync(token).ConfigureAwait(false);

        await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();

            ConfigureSetEventRangeMark(command, key, tenantId, mark);

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The statement <see cref="SetEventRangeMarkAsync" /> runs, for a caller that writes the mark inside a
    ///     transaction of its own: a stored-event rewrite stores its cursor with each page (jasperfx#1215).
    /// </summary>
    internal void ConfigureSetEventRangeMark(SqliteCommand command, string key, string? tenantId, long? mark)
    {
        command.CommandText = mark is null
            ? $"delete from {_events.EventRangeMarksTableName} where mark_key = @key and tenant_id = @tenant"
            : $"""
               insert into {_events.EventRangeMarksTableName} (mark_key, tenant_id, mark, last_updated)
               values (@key, @tenant, @mark, {SqliteTimestamp.NowExpression})
               on conflict (mark_key, tenant_id) do update
                 set mark = excluded.mark, last_updated = excluded.last_updated
               """;

        BindRangeMarkKey(command, key, tenantId);

        if (mark is not null)
        {
            command.Parameters.AddWithValue("@mark", mark.Value);
        }
    }

    private static void BindRangeMarkKey(SqliteCommand command, string key, string? tenantId)
    {
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@tenant", tenantId ?? Fisher.Events.Schema.EventRangeMarksTable.StoreGlobalTenant);
    }

    /// <summary>
    ///     Persist one shard's extended progression telemetry onto its progression row (fisher#395).
    /// </summary>
    /// <inheritdoc cref="WriteExtendedProgressionAsync(IReadOnlyList{ShardState},CancellationToken)" />
    public Task WriteExtendedProgressionAsync(ShardState state, CancellationToken token = default)
        => WriteExtendedProgressionAsync([state], token);

    /// <summary>
    ///     Persist a batch of shards' extended progression telemetry — agent status, pause reason,
    ///     heartbeat, running node and the classified failure — onto their progression rows, on one
    ///     connection (fisher#395).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Missing until fisher#395</b>, so the interface's no-op default answered for it: the
    ///         extended columns were created and never written. Ported from Polecat's, which is Marten's
    ///         <c>mt_mark_event_progression_extended</c> in a different dialect.
    ///     </para>
    ///     <para>
    ///         <b>Telemetry only: never <c>last_seq_id</c> or <c>last_updated</c> on an existing row.</b>
    ///         The row's position belongs to the projection batch's commit, and touching the sequence from a
    ///         throttled heartbeat could move committed progress backwards. A state without a failure is an
    ///         UPDATE of an existing row, so a shard with no row yet matches nothing, and JasperFx replays a
    ///         transition that landed before the first commit.
    ///     </para>
    ///     <para>
    ///         <b>A state that carries a <see cref="ShardFailure" /> creates the row when there isn't one</b>
    ///         (fisher#660, marten#6127). A shard that pauses on its first batch, a <c>ParkedLimitReached</c>
    ///         pause included, has never committed, so its failure was written nowhere and nothing reading
    ///         the database could see it. The row goes in at <c>max(state.Sequence, 0)</c>, which for a shard
    ///         that never committed is the floor it started from, so it does not change where the shard
    ///         starts next time. An existing row only gets the telemetry and failure columns, never a new
    ///         <c>last_seq_id</c>. The shard's first commit replaces the failure on a row at 0
    ///         (<c>ShardProgressionOperation</c>).
    ///     </para>
    ///     <para>
    ///         <b>The four <c>failure_*</c> columns follow a different rule</b> (jasperfx#565): written
    ///         when the state carries a <see cref="ShardFailure" />, cleared when a
    ///         <see cref="ShardAction.Started" /> arrives without one, and otherwise left alone. The last
    ///         case matters: an agent publishes a plain <c>Stopped</c> right behind a <c>Paused</c>, and
    ///         an unconditional write would erase the reason as soon as it was recorded. The category is
    ///         stored by enum NAME, so reordering the enum cannot relabel older rows.
    ///     </para>
    ///     <para>
    ///         <b>One autocommit statement per row, on one connection</b>, as the contract requires.
    ///         Its reason is a PostgreSQL row-lock convoy (marten#5167), and SQLite has no row locks — every
    ///         write takes the file's — so the hazard here is smaller and different. Folding the batch
    ///         into one transaction would hold the write lock across every row; one statement each holds
    ///         it for one row and lets a projection batch in between. The guard makes replaying
    ///         unchanged telemetry a zero-row write, using <c>IS NOT</c> so NULLs compare as equal.
    ///     </para>
    ///     <para>
    ///         A store without extended tracking doesn't write these columns, so the call returns without
    ///         touching the database. The columns are always created (fisher#664), but a file shaped by
    ///         Fisher 1 under <c>AutoCreate.None</c> may still lack them. The writer never calls it in that
    ///         case; a direct caller might.
    ///     </para>
    /// </remarks>
    public async Task WriteExtendedProgressionAsync(IReadOnlyList<ShardState> states,
        CancellationToken token = default)
    {
        if (states.Count == 0 || !_events.EnableExtendedProgressionTracking)
        {
            return;
        }

        // The writer hands these over sorted already; a direct caller need not.
        var ordered = states.OrderBy(x => x.ShardName, StringComparer.Ordinal).ToArray();

        await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var update = connection.CreateCommand();
            update.CommandText = ExtendedProgressionUpdateSql();
            var updateParameters = new ExtendedProgressionParameters(update, withStartPosition: false);

            // fisher#660: only built when a batch carries a failure, which is rare
            SqliteCommand? upsert = null;
            ExtendedProgressionParameters? upsertParameters = null;

            try
            {
                foreach (var state in ordered)
                {
                    if (state.Failure is null)
                    {
                        updateParameters.Apply(state);
                        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    // fisher#660: a failure must land even when the shard has never committed, so it creates the
                    // row at the position the shard started from if there isn't one. Still one row, one statement.
                    if (upsert is null)
                    {
                        upsert = connection.CreateCommand();
                        upsert.CommandText = ExtendedProgressionUpsertSql();
                        upsertParameters = new ExtendedProgressionParameters(upsert, withStartPosition: true);
                    }

                    upsertParameters!.Apply(state);
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                if (upsert is not null)
                {
                    await upsert.DisposeAsync().ConfigureAwait(false);
                }
            }
        }, token).ConfigureAwait(false);
    }

    // fisher#652: null means the shard doesn't park (or hasn't loaded its parked set), so the column is left alone.
    // fisher#794: a count the state does carry is written, zero included, as Marten and Polecat write it and as the
    // shared ExtendedProgressionCompliance requires. It used to be coalesce(parked_count, @parked_count), which only
    // filled in a null (fisher#654), so once any count was stored the writer could never change it: a state saying
    // zero left a 3 in place. The projection batch still counts the column from fi_parked_identities in the
    // transaction that parks or unparks (RefreshParkedCountsAsync), and the daemon publishes its count after that
    // commit, so a state stamped before the batch is followed by one that carries the batch's count.
    private const string ParkedCountWrite = "coalesce(@parked_count, parked_count)";

    private string ExtendedProgressionUpdateSql()
    {
        const string category = "case when @touch_failure = 1 then @failure_category else failure_category end";
        const string sequence = "case when @touch_failure = 1 then @failure_sequence else failure_event_sequence end";
        const string eventType = "case when @touch_failure = 1 then @failure_event_type else failure_event_type end";
        const string tenant = "case when @touch_failure = 1 then @failure_tenant_id else failure_event_tenant_id end";

        return $"""
                update {_events.ProgressionTableName}
                set heartbeat = @heartbeat,
                    agent_status = @status,
                    pause_reason = @reason,
                    running_on_node = @node,
                    failure_category = {category},
                    failure_event_sequence = {sequence},
                    failure_event_type = {eventType},
                    failure_event_tenant_id = {tenant},
                    parked_count = {ParkedCountWrite}
                where name = @name
                  and (heartbeat is not @heartbeat
                       or agent_status is not @status
                       or pause_reason is not @reason
                       or running_on_node is not @node
                       or failure_category is not {category}
                       or failure_event_sequence is not {sequence}
                       or failure_event_type is not {eventType}
                       or failure_event_tenant_id is not {tenant}
                       or parked_count is not {ParkedCountWrite})
                """;
    }

    // fisher#660 / marten#6127: the write for a state that carries a failure. The update branch is the statement
    // above with the failure always written; the insert branch creates the row of a shard that has not committed yet,
    // at its start position. last_seq_id is only ever set by the insert, never by the update, so a committed position
    // is never moved. Unqualified columns in the update branch are the existing row's.
    private string ExtendedProgressionUpsertSql()
    {
        return $"""
                insert into {_events.ProgressionTableName}
                    (name, last_seq_id, heartbeat, agent_status, pause_reason, running_on_node, failure_category,
                     failure_event_sequence, failure_event_type, failure_event_tenant_id, parked_count)
                values (@name, @start_position, @heartbeat, @status, @reason, @node, @failure_category,
                        @failure_sequence, @failure_event_type, @failure_tenant_id, @parked_count)
                on conflict(name) do update
                set heartbeat = @heartbeat,
                    agent_status = @status,
                    pause_reason = @reason,
                    running_on_node = @node,
                    failure_category = @failure_category,
                    failure_event_sequence = @failure_sequence,
                    failure_event_type = @failure_event_type,
                    failure_event_tenant_id = @failure_tenant_id,
                    parked_count = {ParkedCountWrite}
                where heartbeat is not @heartbeat
                   or agent_status is not @status
                   or pause_reason is not @reason
                   or running_on_node is not @node
                   or failure_category is not @failure_category
                   or failure_event_sequence is not @failure_sequence
                   or failure_event_type is not @failure_event_type
                   or failure_event_tenant_id is not @failure_tenant_id
                   or parked_count is not {ParkedCountWrite}
                """;
    }

    // The parameters both extended progression statements bind, by name
    private sealed class ExtendedProgressionParameters
    {
        private readonly SqliteParameter _name;
        private readonly SqliteParameter _heartbeat;
        private readonly SqliteParameter _status;
        private readonly SqliteParameter _reason;
        private readonly SqliteParameter _node;
        private readonly SqliteParameter? _touchFailure;
        private readonly SqliteParameter _failureCategory;
        private readonly SqliteParameter _failureSequence;
        private readonly SqliteParameter _failureEventType;
        private readonly SqliteParameter _failureTenantId;
        private readonly SqliteParameter _parkedCount;
        private readonly SqliteParameter? _startPosition;

        public ExtendedProgressionParameters(SqliteCommand command, bool withStartPosition)
        {
            _name = command.Parameters.Add("@name", SqliteType.Text);
            _heartbeat = command.Parameters.Add("@heartbeat", SqliteType.Text);
            _status = command.Parameters.Add("@status", SqliteType.Text);
            _reason = command.Parameters.Add("@reason", SqliteType.Text);
            _node = command.Parameters.Add("@node", SqliteType.Integer);
            _failureCategory = command.Parameters.Add("@failure_category", SqliteType.Text);
            _failureSequence = command.Parameters.Add("@failure_sequence", SqliteType.Integer);
            _failureEventType = command.Parameters.Add("@failure_event_type", SqliteType.Text);
            _failureTenantId = command.Parameters.Add("@failure_tenant_id", SqliteType.Text);
            _parkedCount = command.Parameters.Add("@parked_count", SqliteType.Integer);

            // The upsert always writes the failure it was handed, so it has no use for touch_failure
            if (withStartPosition)
            {
                _startPosition = command.Parameters.Add("@start_position", SqliteType.Integer);
            }
            else
            {
                _touchFailure = command.Parameters.Add("@touch_failure", SqliteType.Integer);
            }
        }

        public void Apply(ShardState state)
        {
            var failure = state.Failure;

            _name.Value = state.ShardName;
            _heartbeat.Value = state.LastHeartbeat is { } beat
                ? SqliteTimestamp.ToDatabaseValue(beat)
                : DBNull.Value;
            _status.Value = (object?)state.AgentStatus ?? DBNull.Value;
            _reason.Value = (object?)state.PauseReason ?? DBNull.Value;
            _node.Value = (object?)state.RunningOnNode ?? DBNull.Value;

            if (_touchFailure is not null)
            {
                _touchFailure.Value = failure is not null || state.Action == ShardAction.Started ? 1 : 0;
            }

            _failureCategory.Value = (object?)failure?.Category.ToString() ?? DBNull.Value;
            _failureSequence.Value = (object?)failure?.Event?.Sequence ?? DBNull.Value;
            _failureEventType.Value = (object?)failure?.Event?.EventTypeName ?? DBNull.Value;
            _failureTenantId.Value = (object?)failure?.Event?.TenantId ?? DBNull.Value;
            _parkedCount.Value = (object?)state.ParkedCount ?? DBNull.Value;

            if (_startPosition is not null)
            {
                // fisher#660: a shard that never committed publishes the floor it started from as its sequence, so
                // this is where it starts again
                _startPosition.Value = Math.Max(state.Sequence, 0);
            }
        }
    }

    /// <summary>
    ///     One (projection, tenant) progression cell, collapsed across versions and shard keys, or null
    ///     when nothing has been recorded for it (fisher#396).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Marten's semantics, so a console polling one cell reads the same answer from either store:
    ///         every row whose name parses as a shard of <paramref name="projectionName" /> for
    ///         <paramref name="tenantId" /> is a candidate, the newest version wins, and the furthest
    ///         sequence breaks a tie. Matched on the PARSED name rather than a prefix, so <c>Orders</c>
    ///         cannot answer for <c>OrdersHistory:All</c>, and a row whose name does not parse is skipped
    ///         rather than string-compared (marten#5161).
    ///     </para>
    ///     <para>
    ///         Null is the meaningful "not observed" answer, which is why the interface's default throws
    ///         rather than borrowing it. A missing table gives the same null, for fisher#332's reason —
    ///         this is a monitoring read, and the likeliest reason the table is missing is that the
    ///         schema has not been applied <em>yet</em>.
    ///     </para>
    /// </remarks>
    public async ValueTask<ProjectionProgressRow?> ReadProjectionProgressAsync(string projectionName,
        string? tenantId, CancellationToken token)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();

            // instr rather than LIKE: '_' is a LIKE wildcard and projection names may contain one. The
            // trailing ':' is a cheap pre-filter only; the parse below is what decides.
            command.CommandText =
                $"select name, {ProgressRowColumns} from {_events.ProgressionTableName} where instr(name, @prefix) = 1";
            command.Parameters.AddWithValue("@prefix", projectionName + ":");

            ShardName? best = null;
            ProjectionProgressRow? bestRow = null;

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!ShardName.TryParse(reader.GetString(0), out var shard) || shard is null ||
                    shard.Name != projectionName || shard.TenantId != tenantId)
                {
                    continue;
                }

                var row = ReadProgressRow(reader, 1, projectionName, tenantId);
                if (best is null || shard.Version > best.Version ||
                    (shard.Version == best.Version && row.Sequence > bestRow!.Sequence))
                {
                    best = shard;
                    bestRow = row;
                }
            }

            return bestRow;
        }, (ProjectionProgressRow?)null, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The progression row whose name is exactly <paramref name="name" />'s identity, or null when
    ///     there is none (fisher#396).
    /// </summary>
    /// <remarks>
    ///     No collapsing — the caller already holds the full identity, so a version, a shard key and a
    ///     tenant partition each address their own row. Same missing-table answer as the other overload.
    /// </remarks>
    public async ValueTask<ProjectionProgressRow?> ReadProjectionProgressAsync(ShardName name,
        CancellationToken token)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"select {ProgressRowColumns} from {_events.ProgressionTableName} where name = @name";
            command.Parameters.AddWithValue("@name", name.Identity);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false)
                ? ReadProgressRow(reader, 0, name.Name, name.TenantId)
                : null;
        }, (ProjectionProgressRow?)null, token).ConfigureAwait(false);
    }

    /// <remarks>
    ///     <c>agent_status</c> and <c>heartbeat</c> are written only under extended progression tracking,
    ///     so they are selected only then. The columns are always created (fisher#664), but a file shaped
    ///     by Fisher 1 under <c>AutoCreate.None</c> may lack them, and naming one the table lacks is
    ///     <c>no such column</c>, which the missing-storage guard would turn into a silent null for every
    ///     cell. Off, both stay null, which is the "this store does not persist it" answer the record
    ///     documents.
    /// </remarks>
    private string ProgressRowColumns => _events.EnableExtendedProgressionTracking
        ? "last_seq_id, last_updated, agent_status, heartbeat"
        : "last_seq_id, last_updated";

    private ProjectionProgressRow ReadProgressRow(System.Data.Common.DbDataReader reader, int first, string projectionName,
        string? tenantId)
    {
        string? agentStatus = null;
        DateTimeOffset? heartbeat = null;

        if (_events.EnableExtendedProgressionTracking)
        {
            agentStatus = reader.IsDBNull(first + 2) ? null : reader.GetString(first + 2);
            heartbeat = reader.IsDBNull(first + 3)
                ? null
                : SqliteTimestamp.FromDatabaseValue(reader.GetString(first + 3));
        }

        return new ProjectionProgressRow(projectionName, tenantId, reader.GetInt64(first), agentStatus, heartbeat)
        {
            LastUpdated = reader.IsDBNull(first + 1)
                ? null
                : SqliteTimestamp.FromDatabaseValue(reader.GetString(first + 1))
        };
    }

    /// <summary>
    ///     The highest sequence physically present in <c>fi_events</c>.
    /// </summary>
    /// <remarks>
    ///     Distinct from the high-water mark, which is the highest sequence safe to <em>read</em>. On
    ///     SQLite the two are usually equal, because one writer per file means there is no window where
    ///     a lower sequence is still uncommitted behind a higher one — the gap the sibling stores'
    ///     high-water detectors exist to handle.
    /// </remarks>
    public async Task<long> FetchHighestEventSequenceNumber(CancellationToken token)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"select coalesce(max(seq_id), 0) from {_events.EventsTableName}";

            return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }, 0L, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The highest sequence at or before a point in time, or null when the store has nothing that
    ///     old — used to floor a rebuild at a timestamp.
    /// </summary>
    /// <remarks>
    ///     Comparing ISO-8601 UTC text lexicographically is the same ordering as comparing the instants,
    ///     which is the property <see cref="SqliteTimestamp" />'s fixed-width format exists for.
    /// </remarks>
    public async Task<long?> FindEventStoreFloorAtTimeAsync(DateTimeOffset timestamp, CancellationToken token)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"select max(seq_id) from {_events.EventsTableName} where timestamp <= @timestamp";
            command.Parameters.AddWithValue("@timestamp", SqliteTimestamp.ToDatabaseValue(timestamp));

            var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is null or DBNull ? null : (long?)Convert.ToInt64(result);
        }, (long?)null, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     jasperfx#1150: for each position, the timestamp of the first event after it, which is the age
    ///     of the oldest event a shard at that position has not processed yet. Null when there is none.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>One statement for the whole list.</b> The positions go in as one JSON array that
    ///         <c>json_each</c> unpacks, the same way a load-many binds its ids, and each one gets a
    ///         correlated <c>seq_id &gt; @n order by seq_id limit 1</c>. A monitoring console asks this
    ///         for every shard and tenant on a timer, so it is one connection and one command however
    ///         many positions there are, and no parameter limit to chunk around.
    ///     </para>
    ///     <para>
    ///         <b>Each lookup is a seek, never a count or a scan.</b> <c>is_archived = 0</c> and
    ///         <c>seq_id &gt; @n</c> are exactly the two columns of the <c>(is_archived, seq_id)</c> index
    ///         the event loader pages through, so SQLite seeks to the first live event and stops.
    ///         <c>pending_event_ages.each_lookup_is_an_index_seek</c> pins the plan. Archived events are
    ///         left out because the daemon never loads them, so none can be waiting on a shard.
    ///     </para>
    ///     <para>
    ///         <b>The tenant is a predicate only under conjoined tenancy</b>, as everywhere else in Fisher's
    ///         event reads. Under a database per tenant this file already is the tenant, and under single
    ///         tenancy there is no tenant to filter by, so the tenant is ignored. A null tenant means every
    ///         tenant. The tenant term is not in the index, so a tenant whose next event sits behind other
    ///         tenants' walks the index past theirs, in seq_id order, and stops at its own.
    ///     </para>
    ///     <para>
    ///         The timestamp is parsed by <see cref="SqliteTimestamp" />, as the row readers do, so it
    ///         equals the <see cref="IEvent.Timestamp" /> a stream read gives for the same event. A file
    ///         with no event table answers every position as caught up, like the other diagnostic reads
    ///         (fisher#332).
    ///     </para>
    /// </remarks>
    public async Task<IReadOnlyList<PendingEventAge>> FetchFirstEventTimestampsAfterAsync(
        IReadOnlyList<(string? TenantId, long Sequence)> positions, CancellationToken token = default)
    {
        if (positions.Count == 0)
        {
            return Array.Empty<PendingEventAge>();
        }

        var timestamps = await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = FirstEventTimestampsAfterSql();
            command.Parameters.AddWithValue("@positions", WritePositions(positions));

            var found = new DateTimeOffset?[positions.Count];

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(1))
                {
                    found[reader.GetInt32(0)] = SqliteTimestamp.FromDatabaseValue(reader.GetString(1));
                }
            }

            return found;
        }, new DateTimeOffset?[positions.Count], token).ConfigureAwait(false);

        var ages = new PendingEventAge[positions.Count];
        for (var i = 0; i < positions.Count; i++)
        {
            ages[i] = new PendingEventAge(positions[i].TenantId, positions[i].Sequence, timestamps[i]);
        }

        return ages;
    }

    /// <summary>
    ///     jasperfx#1312 (fisher#700): for each range, how many live events this file holds with
    ///     <c>After &lt; seq_id &lt;= UpTo</c>. What lets a monitoring console report backlog, progress, rate
    ///     and ETA in events rather than in sequence distance, which overstates progress across holes.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b><see cref="FetchFirstEventTimestampsAfterAsync" />'s shape, a count instead of a seek.</b>
    ///         The ranges go in as one JSON array of <c>[after, upTo, tenant]</c> triples that <c>json_each</c>
    ///         unpacks, and each gets a correlated <c>count(*)</c>. One connection and one command for the whole
    ///         list, with no parameter limit to chunk around. Each answer is matched back by its index in the
    ///         list, so a duplicate range gets its own answer and the order is the caller's.
    ///     </para>
    ///     <para>
    ///         <b>Each count is a range over the <c>(is_archived, seq_id)</c> index</b> the event loader pages
    ///         through, so no new index. Without a tenant term the index covers the count and the table is not
    ///         read at all; with one, each event in the range is looked up for its tenant. Either way the cost
    ///         grows with the events in the range, not with the table. <c>event_range_counts.each_count_is_an_index_range</c>
    ///         pins the plan. Archived events do not count because the daemon never loads them, so they are never work.
    ///     </para>
    ///     <para>
    ///         <b>The tenant is a predicate only under conjoined tenancy</b>, as in
    ///         <see cref="FetchFirstEventTimestampsAfterAsync" />. Under a database per tenant this file already
    ///         is the tenant, and under single tenancy there is no tenant to filter by. A null tenant means every
    ///         tenant. A zero-width or inverted range counts 0, and is echoed as asked. A file with no event table
    ///         counts 0 everywhere, like the other diagnostic reads (fisher#332).
    ///     </para>
    /// </remarks>
    public async Task<IReadOnlyList<EventRangeCount>> CountEventsInRangesAsync(
        IReadOnlyList<(string? TenantId, long After, long UpTo)> ranges, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(ranges);

        if (ranges.Count == 0)
        {
            return Array.Empty<EventRangeCount>();
        }

        var counts = await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = EventsInRangesSql();
            command.Parameters.AddWithValue("@ranges", WriteRanges(ranges));

            var found = new long[ranges.Count];

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                found[reader.GetInt32(0)] = reader.GetInt64(1);
            }

            return found;
        }, new long[ranges.Count], token).ConfigureAwait(false);

        var answers = new EventRangeCount[ranges.Count];
        for (var i = 0; i < ranges.Count; i++)
        {
            var (tenantId, after, upTo) = ranges[i];
            answers[i] = new EventRangeCount(tenantId, after, upTo, counts[i]);
        }

        return answers;
    }

    /// <summary>
    ///     The statement behind <see cref="CountEventsInRangesAsync" />. Each row is a range's index in the
    ///     list and the number of live events in it.
    /// </summary>
    internal string EventsInRangesSql()
    {
        var tenantFilter = _events.TenancyStyle == JasperFx.MultiTenancy.TenancyStyle.Conjoined
            ? " and (r.tenant_id is null or e.tenant_id = r.tenant_id)"
            : "";

        return $"""
                select r.position, (
                    select count(*) from {_events.EventsTableName} e
                    where e.is_archived = 0 and e.seq_id > r.after and e.seq_id <= r.up_to{tenantFilter})
                from (
                    select key as position, json_extract(value, '$[0]') as after, json_extract(value, '$[1]') as up_to,
                        json_extract(value, '$[2]') as tenant_id
                    from json_each(@ranges)) r
                """;
    }

    /// <summary>
    ///     The ranges as a JSON array of <c>[after, upTo, tenant]</c> triples, a null tenant as JSON null.
    ///     <see cref="Utf8JsonWriter" /> for Native AOT, as <see cref="WritePositions" /> is.
    /// </summary>
    private static string WriteRanges(IReadOnlyList<(string? TenantId, long After, long UpTo)> ranges)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var (tenantId, after, upTo) in ranges)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(after);
                writer.WriteNumberValue(upTo);

                if (tenantId is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(tenantId);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    ///     jasperfx#1282 (fisher#678): this database's streams counted by aggregate type, read from
    ///     <c>fi_streams</c> alone in one round trip. One command carries the grouped count (with a conditional
    ///     count per length threshold) and, unless <see cref="AggregateStreamStatsRequest.LongestStreams" /> is
    ///     zero, a per-type ranking of the longest streams. The events table is never read.
    /// </summary>
    /// <remarks>
    ///     A monitoring read, so it answers "no streams" on a file with no event tables yet rather than
    ///     creating them (fisher#332). A tenant narrows the read only under conjoined tenancy, the rule
    ///     <see cref="FetchFirstEventTimestampsAfterAsync" /> follows: anywhere else every stream in the file is
    ///     the file's.
    /// </remarks>
    public async Task<IReadOnlyList<AggregateStreamStats>> FetchAggregateStreamStatsAsync(
        AggregateStreamStatsRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var conjoined = _events.TenancyStyle == JasperFx.MultiTenancy.TenancyStyle.Conjoined;
        var tenantId = conjoined ? request.TenantId : null;
        var thresholds = request.LengthThresholds;
        var sql = AggregateStreamStatsSql(request, tenantId != null);

        // A dictionary key can't be null, so the untagged streams get a key no alias can be
        const string untagged = "\0";

        var (stats, longest) = await ReadWhenStorageExistsAsync(async ct =>
        {
            var grouped = new Dictionary<string, (long Count, long Total, long Max, long[] Buckets)>();
            var ranked = new Dictionary<string, List<AggregateStreamLength>>();

            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            if (tenantId != null) command.Parameters.AddWithValue("@tenant_id", tenantId);
            for (var i = 0; i < thresholds.Count; i++)
            {
                command.Parameters.AddWithValue($"@t{i}", thresholds[i]);
            }

            if (request.LongestStreams > 0)
            {
                command.Parameters.AddWithValue("@longest", (long)request.LongestStreams);
            }

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var counts = new long[thresholds.Count];
                for (var i = 0; i < counts.Length; i++)
                {
                    counts[i] = reader.GetInt64(4 + i);
                }

                grouped[reader.IsDBNull(0) ? untagged : reader.GetString(0)] =
                    (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), counts);
            }

            if (request.LongestStreams > 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
                var guidIdentity = _events.StreamIdentity == StreamIdentity.AsGuid;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var alias = reader.IsDBNull(0) ? untagged : reader.GetString(0);
                    var id = reader.GetString(1);
                    var rowTenant = reader.IsDBNull(2) ? null : reader.GetString(2);

                    var stream = new AggregateStreamLength(
                        guidIdentity ? Guid.Parse(id) : Guid.Empty,
                        guidIdentity ? null : id,
                        conjoined ? rowTenant : TenantId ?? rowTenant,
                        reader.GetInt64(3));

                    if (!ranked.TryGetValue(alias, out var list))
                    {
                        ranked[alias] = list = [];
                    }

                    list.Add(stream);
                }
            }

            return (grouped, ranked);
        }, (new Dictionary<string, (long, long, long, long[])>(), new Dictionary<string, List<AggregateStreamLength>>()),
            token).ConfigureAwait(false);

        return stats
            .Select(pair =>
            {
                var alias = pair.Key == untagged ? null : pair.Key;
                var (count, total, max, counts) = pair.Value;

                return new AggregateStreamStats(
                    alias,
                    alias == null ? null : _events.TryResolveAggregateType(alias),
                    count,
                    total,
                    max,
                    thresholds.Select((threshold, i) => new StreamLengthBucket(threshold, counts[i])).ToList(),
                    longest.TryGetValue(pair.Key, out var streams) ? streams : []);
            })
            .ToList();
    }

    /// <summary>
    ///     The statements behind <see cref="FetchAggregateStreamStatsAsync" />: the grouped count, then the
    ///     ranking when one is asked for. Window functions need SQLite 3.25, which the bundled engine is past.
    /// </summary>
    internal string AggregateStreamStatsSql(AggregateStreamStatsRequest request, bool filterByTenant)
    {
        var conditions = new List<string>();
        if (!request.IncludeArchived) conditions.Add("is_archived = 0");
        if (filterByTenant) conditions.Add("tenant_id = @tenant_id");
        var where = conditions.Count == 0 ? "" : " where " + string.Join(" and ", conditions);

        var buckets = string.Concat(request.LengthThresholds.Select((_, i) =>
            $", coalesce(sum(coalesce(version, 0) >= @t{i}), 0)"));

        var sql = "select type, count(*), coalesce(sum(coalesce(version, 0)), 0), coalesce(max(version), 0)"
                  + $"{buckets} from {_events.StreamsTableName}{where} group by type;";

        if (request.LongestStreams > 0)
        {
            sql += "\nselect type, id, tenant_id, version from (select type, id, tenant_id, coalesce(version, 0) as version, "
                   + "row_number() over (partition by type order by coalesce(version, 0) desc, id) as rank "
                   + $"from {_events.StreamsTableName}{where}) ranked where rank <= @longest order by type, version desc, id;";
        }

        return sql;
    }

    /// <summary>
    ///     The statement behind <see cref="FetchFirstEventTimestampsAfterAsync" />. Each row is a
    ///     position's index in the list and the timestamp of its first event, or null.
    /// </summary>
    internal string FirstEventTimestampsAfterSql()
    {
        var tenantFilter = _events.TenancyStyle == JasperFx.MultiTenancy.TenancyStyle.Conjoined
            ? " and (p.tenant_id is null or e.tenant_id = p.tenant_id)"
            : "";

        return $"""
                select p.position, (
                    select e.timestamp from {_events.EventsTableName} e
                    where e.seq_id > p.seq_id and e.is_archived = 0{tenantFilter}
                    order by e.seq_id
                    limit 1)
                from (
                    select key as position, json_extract(value, '$[0]') as seq_id, json_extract(value, '$[1]') as tenant_id
                    from json_each(@positions)) p
                """;
    }

    /// <summary>
    ///     The positions as a JSON array of <c>[sequence, tenant]</c> pairs, a null tenant as JSON null.
    /// </summary>
    /// <remarks>
    ///     <see cref="Utf8JsonWriter" /> rather than <c>JsonSerializer</c>, for Native AOT, as in
    ///     <see cref="SqliteJsonArrays" />.
    /// </remarks>
    private static string WritePositions(IReadOnlyList<(string? TenantId, long Sequence)> positions)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var (tenantId, sequence) in positions)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(sequence);

                if (tenantId is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(tenantId);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    ///     Block until every registered async shard has caught up to the current high-water mark.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Polls rather than subscribing to the tracker, because the caller wants a definitive answer
    ///         about persisted progression rather than about what the in-memory tracker has been told.
    ///         Times out with <see cref="TimeoutException" /> rather than returning quietly, since a
    ///         caller that asked to wait for non-stale data and got stale data anyway has no way to tell.
    ///     </para>
    ///     <para>
    ///         <b>"Every registered shard" means the shards the store has registered, not the rows
    ///         <c>fi_event_progression</c> happens to hold</b> (fisher#102). Reading the answer off the
    ///         rows makes a shard that has not run yet <em>invisible</em>, because a shard with no row
    ///         has no sequence to be behind — so with two async projections the wait returned the moment
    ///         the first one reached the head, while the second had never started. That is a window
    ///         rather than a state: it lasts from the first shard committing its progression row to the
    ///         second committing its first, which is why it presented as an intermittent on a loaded
    ///         two-core CI runner and never locally. What it costs is the whole point of the call —
    ///         behind <c>QueryForNonStaleData</c> an application is told its data is current while a
    ///         projection has never run, and reads empty documents that look like answers.
    ///     </para>
    ///     <para>
    ///         The consequence worth knowing: <b>a store with a registered async projection whose daemon
    ///         is not running now waits out the timeout</b> where it used to return early. That is the
    ///         honest answer — the data really is stale — but it turns a fast bogus success into a
    ///         <see cref="TimeoutException" />, and the message names the shards that are missing rather
    ///         than only the ones that are behind, because "never started" and "still catching up" are
    ///         different operational situations.
    ///     </para>
    ///     <para>
    ///         Subscriptions are shards too and are included, since the daemon runs them and they record
    ///         progression exactly as a projection does — a subscription left behind is as much a reason
    ///         to call the data stale.
    ///     </para>
    ///     <para>
    ///         <strong>Every cancellation this method's own clock causes becomes that
    ///         <see cref="TimeoutException" />, wherever in the cycle it lands.</strong> The two reads
    ///         take the same token as the delay, so translating only the delay's cancellation meant the
    ///         caller saw an <see cref="OperationCanceledException" /> whenever the timeout happened to
    ///         elapse while a query was in flight — the same condition reported as two different
    ///         exception types depending on timing alone (fisher#7).
    ///     </para>
    ///     <para>
    ///         <b>The correlation is <see cref="ProjectionLagCalculator" />'s, not a fourth hand-rolled
    ///         one</b> (jasperfx#619). Its xmldoc names Marten's <c>WaitForNonStaleDataAsync</c> as one
    ///         of the three independent implementations the lift exists to collapse, and this is
    ///         Fisher's copy of the same semantic — anchor on the shards the store <em>registers</em>,
    ///         treat a missing row as fully behind rather than caught up, and never let a bookkeeping
    ///         row masquerade as a projection. Adopting it also buys two rules Fisher's own version did
    ///         not have: a progression row is matched at the shard's <em>current version</em>, so a
    ///         version bump reads as "no progress yet" rather than silently borrowing the previous
    ///         version's row; and a row whose name does not parse as a shard identity is dropped
    ///         rather than compared by string (marten#5161).
    ///     </para>
    ///     <para>
    ///         <b>The bar stays <c>max(seq_id)</c> rather than
    ///         <see cref="ProjectionLag.HighWaterMark" />, and that is deliberate.</b> The calculator
    ///         measures each cell against the persisted high-water row, which is the right bar for a
    ///         status endpoint — a shard cannot advance past a mark the agent has not published. It is
    ///         the wrong bar for <em>this</em> caller: a session that just committed and then asked for
    ///         non-stale data is asking about its own events, which are at <c>max(seq_id)</c> and may
    ///         sit above a mark the agent has not reached yet, so measuring against the mark would
    ///         return early on exactly the question the call exists to answer. On SQLite that ceiling
    ///         is honest with no safe-zone reasoning behind it — committed sequences are contiguous,
    ///         the same fact <c>FisherHighWaterDetector</c> rests on — so it is strictly stricter than
    ///         the mark. <see cref="ProjectionLag.HasProgressionRow" /> and
    ///         <see cref="ProjectionLag.Sequence" /> are what is read here;
    ///         <see cref="ProjectionLag.Lag" /> and <see cref="ProjectionLag.IsCaughtUp" /> are
    ///         measured against the mark and deliberately are not.
    ///     </para>
    /// </remarks>
    public async Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);

        // Resolved once: the registration is fixed for the store's lifetime, and the whole point is
        // that this set does not shrink to whatever has managed to write a row yet.
        var registered = _options.Projections.AllShards().Select(x => x.Name).ToArray();

        var highWater = 0L;
        var lags = Array.Empty<ProjectionLag>();

        try
        {
            while (true)
            {
                highWater = await FetchHighestEventSequenceNumber(cancellation.Token).ConfigureAwait(false);
                var progress = await AllProjectionProgress(cancellation.Token).ConfigureAwait(false);

                lags = ProjectionLagCalculator.Calculate(registered, progress, Identifier).ToArray();

                // No events means nothing can be stale, whatever any shard has recorded.
                if (highWater == 0)
                {
                    return;
                }

                // Every registered cell, present and at the head. A cell with no row is behind by
                // definition, which is exactly the case the row-derived version could not see.
                if (lags.All(x => x.HasProgressionRow && x.Sequence >= highWater))
                {
                    return;
                }

                await Task.Delay(50, cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException e) when (e.CancellationToken == cancellation.Token
                                                   || cancellation.IsCancellationRequested)
        {
            // Filtered on this method's own token so that if an overload ever accepts the caller's,
            // their cancellation still surfaces as a cancellation rather than as a timeout.
            var missing = lags.Where(x => !x.HasProgressionRow).Select(x => x.Shard.Identity).ToArray();

            var detail = missing.Length > 0
                ? $" Registered shards that have not recorded any progress: [{string.Join(", ", missing)}]"
                  + (_tracker is null ? " — the daemon may not be running." : ".")
                : string.Empty;

            var recorded = lags.Where(x => x.HasProgressionRow)
                .Select(x => $"{x.Shard.Identity}:{x.Sequence}");

            throw new TimeoutException(
                $"Projection data was still stale after {timeout}. High water is at {highWater}; "
                + $"shards are at [{string.Join(", ", recorded)}]."
                + detail
                + DescribeLaggingAgents(lags.Where(x => !x.HasProgressionRow || x.Sequence < highWater)));
        }
    }

    /// <summary>
    ///     What the daemon in this process last said about each lagging shard, for the timeout message
    ///     (fisher#329).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A timeout that names a shard and nothing else cannot tell "slow" from "stopped". fisher#329
    ///         was exactly that: one CI run reported <c>AggregateMemoVectors:All</c> with no progress and
    ///         "the daemon may not be running" beside a sibling shard at the head — so the daemon WAS
    ///         running, and whatever stopped that one agent was thrown away with its logger. The tracker
    ///         the daemon publishes through holds each agent's last state, including a pause reason and the
    ///         exception, so the timeout now says which.
    ///     </para>
    ///     <para>
    ///         Read, never created: a store with no daemon in this process has no tracker yet, and building
    ///         one here would claim an observation that was never made. That case keeps the old hint.
    ///     </para>
    /// </remarks>
    private string DescribeLaggingAgents(IEnumerable<ProjectionLag> lagging)
    {
        if (_tracker is null)
        {
            return string.Empty;
        }

        var described = lagging
            .Select(lag =>
            {
                var identity = lag.Shard.Identity;

                if (!_tracker.TryGetCurrentState(identity, out var state))
                {
                    return $"{identity}: no agent has reported any state in this process";
                }

                var parts = new List<string> { $"{identity}: last {state.Action} at {state.Sequence}" };

                if (state.AgentStatus is { } status)
                {
                    parts.Add($"agent {status}");
                }

                if (state.PauseReason is { } reason)
                {
                    parts.Add($"paused: {Headline(reason)}");
                }

                if (state.Exception is { } exception)
                {
                    parts.Add($"{exception.GetType().Name}: {exception.Message}");
                }
                else if (state.Failure is { } failure)
                {
                    parts.Add($"{failure.Category} failure, {failure.ExceptionType}: {failure.Message}");
                }

                return string.Join(", ", parts);
            })
            .ToArray();

        return described.Length == 0 ? string.Empty : $" Agents: [{string.Join("; ", described)}].";
    }

    /// <summary>
    ///     An exception's text without its stack trace: the outer line and every inner
    ///     <c>---&gt;</c> line.
    /// </summary>
    /// <remarks>
    ///     JasperFx records a pause reason as the whole exception, frames included, and a timeout
    ///     carrying one per lagging shard is unreadable. The inner lines have to survive, though — an
    ///     apply failure arrives wrapped in <c>ApplyEventException</c>, whose own message names the event
    ///     and not what went wrong with it.
    /// </remarks>
    private static string Headline(string exceptionText)
    {
        var lines = exceptionText.Split('\n');

        return string.Join(" ", lines
            .Where((line, index) => index == 0 || line.TrimStart().StartsWith("--->", StringComparison.Ordinal))
            .Select(line => line.Trim()));
    }

    /// <summary>
    ///     Create the storage a projection writes into, if it does not exist.
    /// </summary>
    /// <remarks>
    ///     Delegates to the same on-demand document-table path a synchronous <c>Store</c> takes, so a
    ///     snapshot type gets its table whether the first write comes from an inline projection or from
    ///     the daemon.
    ///     <para>
    ///         <b><see cref="IEvent" /> means the event store's own tables</b> (fisher#333), which is how
    ///         the daemon asks before it starts. It used to fall through to the no-op below, so a daemon
    ///         built over a fresh file started against tables nobody had created.
    ///     </para>
    ///     <para>
    ///         <b>Hides Weasel's <c>DatabaseBase.EnsureStorageExistsAsync</c> deliberately</b> (fisher#574).
    ///         That one is not virtual and returns a <c>ValueTask</c>, so this cannot override it, and this is
    ///         the <see cref="IEventDatabase" /> member carrying Fisher's rules (<c>AutoCreate.None</c> refuses
    ///         by name). A caller holding the Weasel base type still reaches Fisher's features, through
    ///         <see cref="FindFeature" />.
    ///     </para>
    /// </remarks>
    public new Task EnsureStorageExistsAsync(Type storageType, CancellationToken token)
    {
        if (storageType == typeof(IEvent) || storageType == typeof(StreamAction))
        {
            return EnsureEventStorageAsync(token);
        }

        return _options.Schema.HasMappingFor(storageType)
            ? EnsureDocumentTableAsync(storageType, token)
            : Task.CompletedTask;
    }

    /// <summary>
    ///     Quarantine an event a projection could not apply, so its shard can keep advancing.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <strong>On its own connection, outside any batch's transaction.</strong> The batch that
    ///         produced this failure is about to roll back; a dead letter written inside it would roll
    ///         back with the very failure it is recording, and the shard would skip the event with no
    ///         trace of why. That is why <paramref name="storage" /> — the session the daemon offers as
    ///         a storage context — is ignored.
    ///     </para>
    ///     <para>
    ///         The write is an upsert on the time-ordered id JasperFx assigns at construction. The daemon
    ///         retries this write in the background, so a retry that lands after a successful first
    ///         attempt must not fail on the primary key.
    ///     </para>
    /// </remarks>
    public async Task StoreDeadLetterEventAsync(object storage, DeadLetterEvent deadLetterEvent,
        CancellationToken token)
    {
        await _options.ResiliencePipeline.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   insert into {_events.DeadLetterTableName}
                                     (id, projection_name, shard_name, event_sequence, tenant_id,
                                      exception_type, exception_message, timestamp)
                                   values (@id, @projection, @shard, @seq, @tenant, @type, @message, @timestamp)
                                   on conflict (id) do update
                                     set exception_type = excluded.exception_type,
                                         exception_message = excluded.exception_message,
                                         timestamp = excluded.timestamp;
                                   """;

            // Lowercase canonical text, as every Guid in Fisher is. A raw Guid binds as a 16-byte BLOB
            // that never matches the TEXT column; the provider's own string form is uppercase and misses
            // under the case-sensitive default collation.
            command.Parameters.AddWithValue("@id", deadLetterEvent.Id.ToString("D").ToLowerInvariant());
            command.Parameters.AddWithValue("@projection", deadLetterEvent.ProjectionName);
            command.Parameters.AddWithValue("@shard", deadLetterEvent.ShardName);
            command.Parameters.AddWithValue("@seq", deadLetterEvent.EventSequence);
            command.Parameters.AddWithValue("@tenant", (object?)deadLetterEvent.TenantId ?? DBNull.Value);
            command.Parameters.AddWithValue("@type", (object?)deadLetterEvent.ExceptionType ?? DBNull.Value);
            command.Parameters.AddWithValue("@message", (object?)deadLetterEvent.ExceptionMessage ?? DBNull.Value);
            command.Parameters.AddWithValue("@timestamp",
                SqliteTimestamp.ToDatabaseValue(deadLetterEvent.Timestamp));

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     How many events one shard has quarantined — the primary "this projection is unhealthy"
    ///     signal, since a skipping shard keeps advancing and reports healthy otherwise.
    /// </summary>
    public async Task<long> CountDeadLetterEventsAsync(ShardName shard, CancellationToken token = default)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                                   select count(*) from {_events.DeadLetterTableName}
                                   where projection_name = @projection and shard_name = @shard
                                   """;
            command.Parameters.AddWithValue("@projection", shard.Name);
            command.Parameters.AddWithValue("@shard", shard.ShardKey);

            return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }, 0L, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     One shard's quarantined events, newest first, paged.
    /// </summary>
    /// <remarks>
    ///     A null <paramref name="tenantId" /> spans every tenant in the database. Fisher has no
    ///     tenant-partitioned event sequence, so in practice that is all of them — the parameter is
    ///     honoured rather than rejected because the column is there and a conjoined store can use it.
    /// </remarks>
    public async Task<IReadOnlyList<DeadLetterEvent>> QueryDeadLetterEventsAsync(ShardName shard,
        string? tenantId, int offset, int limit, CancellationToken token = default)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();

            var tenantFilter = tenantId is null ? "" : " and tenant_id = @tenant";

            // `limit`/`offset`, not TOP or FETCH NEXT. A bare offset is a parse error in SQLite, which
            // is why the limit is always emitted even when the caller wanted everything.
            command.CommandText = $"""
                                   select id, projection_name, shard_name, event_sequence, tenant_id,
                                          exception_type, exception_message, timestamp
                                   from {_events.DeadLetterTableName}
                                   where projection_name = @projection and shard_name = @shard{tenantFilter}
                                   order by event_sequence desc
                                   limit @limit offset @offset
                                   """;
            command.Parameters.AddWithValue("@projection", shard.Name);
            command.Parameters.AddWithValue("@shard", shard.ShardKey);
            command.Parameters.AddWithValue("@limit", limit <= 0 ? -1 : limit);
            command.Parameters.AddWithValue("@offset", Math.Max(0, offset));

            if (tenantId is not null)
            {
                command.Parameters.AddWithValue("@tenant", tenantId);
            }

            var results = new List<DeadLetterEvent>();

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(new DeadLetterEvent
                {
                    Id = Guid.Parse(reader.GetString(0)),
                    ProjectionName = reader.GetString(1),
                    ShardName = reader.GetString(2),
                    EventSequence = reader.GetInt64(3),
                    TenantId = await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : reader.GetString(4),
                    ExceptionType = await reader.IsDBNullAsync(5, ct).ConfigureAwait(false)
                        ? null!
                        : reader.GetString(5),
                    ExceptionMessage = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false)
                        ? null!
                        : reader.GetString(6),
                    Timestamp = SqliteTimestamp.FromDatabaseValue(reader.GetString(7))
                });
            }

            return (IReadOnlyList<DeadLetterEvent>)results;
        }, (IReadOnlyList<DeadLetterEvent>)Array.Empty<DeadLetterEvent>(), token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Every shard's dead-letter count in one read — the "give me every row" shape
    ///     <see cref="AllProjectionProgress" /> has, for the monitoring tools that render a table.
    /// </summary>
    public Task<IReadOnlyList<DeadLetterShardCount>> FetchDeadLetterCountsAsync(
        CancellationToken token = default)
        => FetchDeadLetterCountsAsync(tenantId: null, token);

    /// <summary>
    ///     The same counts scoped to one tenant, with the tenant stamped onto each row (fisher#77).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Without this the call lands on JasperFx's default, which throws
    ///         <see cref="NotSupportedException" /> for a non-null tenant — so a monitoring console
    ///         rendering per-tenant dead-letter badges got an exception where the store-global overload
    ///         beside it worked.
    ///     </para>
    ///     <para>
    ///         Cheap because Fisher's dead-letter table is store-global and records the failing event's
    ///         tenant as an ordinary data column: this is the store-global query with a
    ///         <c>where tenant_id = …</c> and the same grouping, not a second query shape. That is true
    ///         under conjoined tenancy; under database-per-tenant every tenant has its own
    ///         <c>fi_dead_letters</c>, so the filter is a no-op that costs nothing and still returns
    ///         rows stamped with the tenant a consumer keyed by.
    ///     </para>
    ///     <para>
    ///         <b>A null tenant is store-global and leaves <c>TenantId</c> null</b> rather than
    ///         defaulting it, which is what the interface asks for — a consumer keying by
    ///         <c>{ProjectionName}:{ShardKey}</c> must be able to tell "every tenant" from "the default
    ///         tenant". Rows whose <c>tenant_id</c> is NULL are counted in the store-global answer and
    ///         reachable from no tenant-scoped one, which is the honest reading of a dead letter the
    ///         daemon recorded without a tenant.
    ///     </para>
    /// </remarks>
    public async Task<IReadOnlyList<DeadLetterShardCount>> FetchDeadLetterCountsAsync(string? tenantId,
        CancellationToken token = default)
    {
        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();

            var tenantFilter = tenantId is null ? "" : " where tenant_id = @tenant";

            command.CommandText = $"""
                                   select projection_name, shard_name, count(*)
                                   from {_events.DeadLetterTableName}{tenantFilter}
                                   group by projection_name, shard_name
                                   """;

            if (tenantId is not null)
            {
                command.Parameters.AddWithValue("@tenant", tenantId);
            }

            var results = new List<DeadLetterShardCount>();

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(new DeadLetterShardCount(reader.GetString(0), reader.GetString(1),
                    reader.GetInt64(2), tenantId));
            }

            return (IReadOnlyList<DeadLetterShardCount>)results;
        }, (IReadOnlyList<DeadLetterShardCount>)Array.Empty<DeadLetterShardCount>(), token).ConfigureAwait(false);
    }
}

/// <summary>
///     Where the high-water mark stands, and when its agent last said so (fisher#60).
/// </summary>
/// <param name="Sequence">The highest event sequence the daemon has marked as safe to read.</param>
/// <param name="LastUpdated">
///     When the row was last written. Moves on every idle poll cycle while
///     <see cref="EventStoreOptions.HighWaterLivenessInterval" /> is positive, and only on an advance
///     otherwise.
/// </param>
public sealed record HighWaterStatus(long Sequence, DateTimeOffset LastUpdated);
