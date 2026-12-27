using System.Text;
using Fisher.Events.Internal;
using Fisher.Storage;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;

namespace Fisher.Events;

/// <summary>
///     The read half of the event store surface on a session.
/// </summary>
public partial class EventOperations
{
    private bool IsGuidIdentity => Graph.StreamIdentity == StreamIdentity.AsGuid;

    private bool IsConjoined => Graph.TenancyStyle == TenancyStyle.Conjoined;

    /// <summary>
    ///     fisher#665: the tenants a session opened by <c>QueryAcrossAllDatabasesAsync</c> reads in place of
    ///     its own, for a conjoined event store. Null otherwise, and always null on a <c>ForTenant()</c>
    ///     scope, which reads its own tenant.
    /// </summary>
    /// <remarks>
    ///     Applies to <c>FetchStreamAsync</c>, <c>AggregateStreamAsync</c>, <c>LoadAsync(eventId)</c> and the raw event queries, as
    ///     Marten's does. <c>FetchStreamStateAsync</c>, natural keys and DCB tag reads keep the session's
    ///     own tenant.
    /// </remarks>
    private Fisher.Internal.SessionTenantScope? ReadScope
        => IsConjoined && _tenantId is null ? _session.TenantScope : null;

    /// <summary>
    ///     Every event in a stream, in version order.
    /// </summary>
    /// <remarks>
    ///     Archived events are left out, so an archived stream reads as empty, as it does on Marten and
    ///     Polecat. To read them, opt in on <see cref="QueryEventsAsync(System.Linq.Expressions.Expression{Func{IEvent,bool}},CancellationToken)" />:
    ///     <c>x =&gt; x.MaybeArchived() &amp;&amp; x.StreamId == id</c>. <see cref="FetchStreamStateAsync(Guid,CancellationToken)" />
    ///     still answers for the stream.
    /// </remarks>
    /// <param name="streamId">The stream to read.</param>
    /// <param name="version">When greater than 0, read only up to and including this version.</param>
    /// <param name="timestamp">When supplied, read only events at or before this time.</param>
    /// <param name="fromVersion">When greater than 0, read only from this version onward.</param>
    public Task<IReadOnlyList<IEvent>> FetchStreamAsync(Guid streamId, long version = 0,
        DateTimeOffset? timestamp = null, long fromVersion = 0, CancellationToken token = default)
    {
        AssertGuidIdentity();
        return FetchStreamAsync((object)streamId, version, timestamp, fromVersion, token);
    }

    /// <inheritdoc cref="FetchStreamAsync(Guid,long,System.Nullable{DateTimeOffset},long,CancellationToken)" />
    public Task<IReadOnlyList<IEvent>> FetchStreamAsync(string streamKey, long version = 0,
        DateTimeOffset? timestamp = null, long fromVersion = 0, CancellationToken token = default)
    {
        AssertStringIdentity();
        return FetchStreamAsync((object)streamKey, version, timestamp, fromVersion, token);
    }

    /// <summary>
    ///     A stream with its archived events left in, for the operations that have to reach every stored
    ///     row. Archiving a stream does not erase it, so masking and compacting cannot read through
    ///     <see cref="FetchStreamAsync(Guid,long,System.Nullable{DateTimeOffset},long,CancellationToken)" />.
    /// </summary>
    internal Task<IReadOnlyList<IEvent>> FetchStreamIncludingArchivedAsync(Guid streamId, long version = 0,
        DateTimeOffset? timestamp = null, CancellationToken token = default)
    {
        AssertGuidIdentity();
        return FetchStreamAsync((object)streamId, version, timestamp, 0, token, includeArchived: true);
    }

    /// <inheritdoc cref="FetchStreamIncludingArchivedAsync(Guid,long,System.Nullable{DateTimeOffset},CancellationToken)" />
    internal Task<IReadOnlyList<IEvent>> FetchStreamIncludingArchivedAsync(string streamKey, long version = 0,
        DateTimeOffset? timestamp = null, CancellationToken token = default)
    {
        AssertStringIdentity();
        return FetchStreamAsync((object)streamKey, version, timestamp, 0, token, includeArchived: true);
    }

    /// <summary>
    ///     Set only while <see cref="Protected.FisherStreamCompacting" /> runs. The shared
    ///     <see cref="JasperFx.Events.Protected.StreamCompactingExecution{TSession}" /> reads the stream through
    ///     the public <c>FetchStreamAsync</c>, which leaves archived events out, and Fisher has always compacted
    ///     an archived stream: archiving does not erase it, and the snapshot row stays archived.
    /// </summary>
    private bool _streamReadsIncludeArchived;

    internal async Task<T> WithArchivedStreamReadsAsync<T>(Func<Task<T>> action)
    {
        var previous = _streamReadsIncludeArchived;
        _streamReadsIncludeArchived = true;
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _streamReadsIncludeArchived = previous;
        }
    }

    private async Task<IReadOnlyList<IEvent>> FetchStreamAsync(object streamId, long version,
        DateTimeOffset? timestamp, long fromVersion, CancellationToken token, bool includeArchived = false)
    {
        var options = _session.Options.Events;
        var connection = await _session.EventConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var sql = new StringBuilder("select ")
            .Append(FisherEventsRowReader.ComposeSelectColumns(options))
            .Append(" from ")
            .Append(Graph.EventsTableName)
            .Append(" where stream_id = @stream_id");

        if (!includeArchived && !_streamReadsIncludeArchived)
        {
            sql.Append(" and is_archived = 0");
        }

        if (ReadScope is { } scope)
        {
            // fisher#665: the scope's tenants, or every tenant, in place of the session's own.
            sql.Append(scope.SqlFilter(command));
        }
        else if (IsConjoined)
        {
            sql.Append(" and tenant_id = @tenant_id");
            command.Parameters.Add(new SqliteParameter("tenant_id", TenantId)
            {
                SqliteType = SqliteType.Text
            });
        }

        if (version > 0)
        {
            sql.Append(" and version <= @version");
        }

        if (fromVersion > 0)
        {
            sql.Append(" and version >= @from_version");
        }

        if (timestamp.HasValue)
        {
            // Comparing ISO-8601 UTC text lexicographically is the same ordering as comparing the
            // instants, which is the whole reason SqliteTimestamp fixes that representation.
            sql.Append(" and timestamp <= @timestamp");
        }

        sql.Append(" order by version");

        command.CommandText = sql.ToString();
        command.CommandTimeout = _session.Options.CommandTimeout;

        BindStreamId(command, streamId);

        if (version > 0)
        {
            command.Parameters.Add(new SqliteParameter("version", version) { SqliteType = SqliteType.Integer });
        }

        if (fromVersion > 0)
        {
            command.Parameters.Add(new SqliteParameter("from_version", fromVersion)
            {
                SqliteType = SqliteType.Integer
            });
        }

        if (timestamp.HasValue)
        {
            command.Parameters.Add(
                new SqliteParameter("timestamp", SqliteTimestamp.ToDatabaseValue(timestamp.Value))
                {
                    SqliteType = SqliteType.Text
                });
        }

        var ctx = new EventHydrationContext(Graph, _session.FisherSerializer, streamId, TenantId);
        var slots = MetadataSlots.For(options);
        var isGuid = IsGuidIdentity;
        var results = new List<IEvent>();

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var @event = isGuid
                ? await FisherEventsRowReader.ReadEventAsGuid(reader, ctx, slots, token).ConfigureAwait(false)
                : await FisherEventsRowReader.ReadEventAsString(reader, ctx, slots, token).ConfigureAwait(false);

            // fisher#795: an event whose type resolves to nothing throws UnknownEventTypeException rather than being
            // left out, as in Marten and Polecat, so an aggregate never folds without it
            results.Add(@event);
        }

        return results;
    }

    /// <summary>
    ///     The current version, timestamps, and aggregate type of a stream, or null when it does not
    ///     exist.
    /// </summary>
    public Task<StreamState?> FetchStreamStateAsync(Guid streamId, CancellationToken token = default)
    {
        AssertGuidIdentity();
        return FetchStreamStateAsync((object)streamId, token);
    }

    /// <inheritdoc cref="FetchStreamStateAsync(Guid,CancellationToken)" />
    public Task<StreamState?> FetchStreamStateAsync(string streamKey, CancellationToken token = default)
    {
        AssertStringIdentity();
        return FetchStreamStateAsync((object)streamKey, token);
    }

    private async Task<StreamState?> FetchStreamStateAsync(object streamId, CancellationToken token)
    {
        var sql = new StringBuilder("select ")
            .Append(FisherStreamsRowReader.SelectColumns)
            .Append(" from ")
            .Append(Graph.StreamsTableName)
            .Append(" where id = @stream_id");

        if (IsConjoined)
        {
            sql.Append(" and tenant_id = @tenant_id");
        }

        var connection = await _session.EventConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql.ToString();
        command.CommandTimeout = _session.Options.CommandTimeout;

        BindStreamId(command, streamId);

        if (IsConjoined)
        {
            command.Parameters.Add(new SqliteParameter("tenant_id", TenantId)
            {
                SqliteType = SqliteType.Text
            });
        }

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? FisherStreamsRowReader.Read(reader, Graph, IsGuidIdentity)
            : null;
    }

    /// <summary>
    ///     A single event by its id, or null when no such event exists.
    /// </summary>
    /// <remarks>
    ///     An archived event is returned, with <see cref="IEvent.IsArchived" /> set. Naming one event by
    ///     its id is asking for it, so this read has no implicit archive filter, as on Marten.
    ///     <para>
    ///         Under conjoined tenancy it reads only the session's tenant, as the other event reads do
    ///         (fisher#818, marten#6464): another tenant's event loads as null. A session opened by
    ///         <c>QueryAcrossAllDatabasesAsync</c> reads the tenants of its scope instead.
    ///     </para>
    /// </remarks>
    public async Task<IEvent?> LoadAsync(Guid id, CancellationToken token = default)
    {
        var options = _session.Options.Events;

        var connection = await _session.EventConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var sql = new StringBuilder("select ")
            .Append(FisherEventsRowReader.ComposeSelectColumns(options))
            .Append(" from ")
            .Append(Graph.EventsTableName)
            .Append(" where id = @id");

        if (ReadScope is { } scope)
        {
            // fisher#665: the scope's tenants, or every tenant, in place of the session's own.
            sql.Append(scope.SqlFilter(command));
        }
        else if (IsConjoined)
        {
            sql.Append(" and tenant_id = @tenant_id");
            command.Parameters.Add(new SqliteParameter("tenant_id", TenantId) { SqliteType = SqliteType.Text });
        }

        command.CommandText = sql.ToString();
        command.CommandTimeout = _session.Options.CommandTimeout;
        command.Parameters.Add(new SqliteParameter("id", id.ToString()) { SqliteType = SqliteType.Text });

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            return null;
        }

        // Unlike FetchStream the stream identity is not known in advance here, so it comes off the
        // row itself.
        var rawStreamId = reader.GetString(2);
        var isGuid = IsGuidIdentity;
        object streamId = isGuid ? Guid.Parse(rawStreamId) : rawStreamId;

        var ctx = new EventHydrationContext(Graph, _session.FisherSerializer, streamId, TenantId);
        var slots = MetadataSlots.For(options);

        return isGuid
            ? await FisherEventsRowReader.ReadEventAsGuid(reader, ctx, slots, token).ConfigureAwait(false)
            : await FisherEventsRowReader.ReadEventAsString(reader, ctx, slots, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     A single event by id, typed to its payload. Null when the event does not exist or carries a
    ///     different payload type.
    /// </summary>
    public async Task<IEvent<T>?> LoadAsync<T>(Guid id, CancellationToken token = default) where T : class
        => await LoadAsync(id, token).ConfigureAwait(false) as IEvent<T>;

    /// <remarks>
    ///     fisher#790 (StreamIdentityGuardCompliance): a null key binds as NULL, which matches no row. Left as a null
    ///     value, Microsoft.Data.Sqlite refuses to bind it ("Value must be set").
    /// </remarks>
    private void BindStreamId(SqliteCommand command, object? streamId)
        => command.Parameters.Add(
            new SqliteParameter("stream_id",
                streamId is null ? DBNull.Value : SqliteStorageDialect<Guid>.ToDatabaseValue(streamId))
            {
                SqliteType = SqliteType.Text
            });
}
