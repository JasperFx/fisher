using Fisher.Events;
using Fisher.Events.Storage;
using JasperFx.Events.Tags;
using Microsoft.Data.Sqlite;

namespace Fisher.Internal;

/// <summary>
///     What a DCB boundary read, kept until its session saves.
/// </summary>
/// <param name="Events">
///     The operations that read it, which under <c>ForTenant</c> is the tenant scope's and so decides the tenant
///     the check reads.
/// </param>
/// <param name="Query">The boundary's query.</param>
/// <param name="LastSeenSequence">The highest sequence it read.</param>
/// <param name="TagVersions">The <c>fi_dcb_tag_version</c> rows it captured before reading (fisher#635).</param>
/// <param name="RowsRead">How many events it read.</param>
internal sealed record TrackedBoundary(
    EventOperations Events,
    EventTagQuery Query,
    long LastSeenSequence,
    IReadOnlyList<DcbTagVersionCapture> TagVersions,
    int RowsRead)
{
    /// <summary>
    ///     What changed since the boundary read, checked inside the save's write transaction, or null when nothing did.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Three checks. An event matching the query appended past <see cref="LastSeenSequence" />, exactly as
    ///         before fisher#635, honouring the query's event types. A captured tag version that moved, which is how
    ///         a tombstone, archive, un-archive, <c>AssignTagWhere</c> or compaction shows up. And, only when the
    ///         boundary read events but captured a tag with no version row, the count of matching events at or
    ///         below <see cref="LastSeenSequence" />, because a tombstone deletes the row of a tag no event carries
    ///         any more and a missing row then reads as the 0 that was captured.
    ///     </para>
    /// </remarks>
    public async Task<BoundaryConflict?> FindConflictAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        var first = await Events.FirstMatchingEventBeyondAsync(Query, LastSeenSequence, connection, transaction,
            token).ConfigureAwait(false);

        if (first is { } row)
        {
            // Only the failure path reads which of the OR'd conditions moved (fisher#706).
            var tags = await Events.ConditionsMatchedBeyondAsync(Query, LastSeenSequence, connection, transaction,
                token).ConfigureAwait(false);

            return new BoundaryConflict(row.Sequence, row.EventType, tags);
        }

        if (await Events.TagVersionsMovedAsync(Query, TagVersions, connection, transaction, token)
                .ConfigureAwait(false))
        {
            return BoundaryConflict.NoNewEvent;
        }

        if (RowsRead > 0 && TagVersions.Any(x => x.Version == 0))
        {
            var count = await Events.CountMatchingEventsUpToAsync(Query, LastSeenSequence, connection,
                transaction, token).ConfigureAwait(false);

            if (count != RowsRead) return BoundaryConflict.NoNewEvent;
        }

        return null;
    }
}

/// <summary>
///     Why a boundary failed (fisher#706, jasperfx#1316): the first event appended past what it read and the query's
///     tag values the events past it carry. A boundary broken by a tombstone, archive, un-archive, tag assignment or
///     compaction moved without a new matching event, so it has neither.
/// </summary>
internal sealed record BoundaryConflict(
    long? Sequence,
    string? EventType,
    IReadOnlyList<JasperFx.Events.EventTag> Tags)
{
    public static readonly BoundaryConflict NoNewEvent = new(null, null, []);
}
