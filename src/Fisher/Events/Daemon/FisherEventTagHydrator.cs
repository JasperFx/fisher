using System.Globalization;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Microsoft.Data.Sqlite;

namespace Fisher.Events.Daemon;

/// <summary>
///     Reads the stored DCB tags of a page of events back onto them (fisher#652, marten#6003), for a projection that
///     groups by tag (<c>IdentityFromTag&lt;TTag&gt;()</c>, which sets <c>EventFilterable.IncludeEventTags</c>).
/// </summary>
/// <remarks>
///     <para>
///         The daemon's loader skips tags for every other projection, because nothing reads them and each tag type is
///         one more query per page. When asked, it is one query per registered tag type over the page's sequence range,
///         served by each tag table's <c>seq_id</c> index.
///     </para>
///     <para>
///         The tag table holds the tag's simple value (a Guid as lowercase text, numbers as INTEGER). It is wrapped
///         back into the registered tag type, which is what the slicer compares.
///     </para>
/// </remarks>
internal static class FisherEventTagHydrator
{
    internal static Task HydrateAsync(EventGraph events, SqliteConnection connection,
        IReadOnlyList<IEvent> page, int commandTimeout, CancellationToken token)
        => HydrateAsync(events, connection, null, page, commandTimeout, bySequenceList: false, token);

    /// <summary>
    ///     The read side's form (fisher#707, jasperfx#1318): an event query or a tag query that asked for tags.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Keyed on the page's own sequences (<c>seq_id in (select value from json_each(@seqs))</c>) rather than on
    ///         its range, because a tag query's results span the whole store and a range would read every tag row
    ///         between its first and last event. One statement per registered tag type, one bound parameter each.
    ///     </para>
    ///     <para>
    ///         Tenant-correct with no tenant term: a tag row is keyed by the event's <c>seq_id</c>, which is unique in
    ///         the file across every tenant, and the page is already the tenant's.
    ///     </para>
    /// </remarks>
    internal static Task HydrateReadAsync(EventGraph events, SqliteConnection connection,
        SqliteTransaction? transaction, IReadOnlyList<IEvent> page, int commandTimeout, CancellationToken token)
        => HydrateAsync(events, connection, transaction, page, commandTimeout, bySequenceList: true, token);

    private static async Task HydrateAsync(EventGraph events, SqliteConnection connection,
        SqliteTransaction? transaction, IReadOnlyList<IEvent> page, int commandTimeout, bool bySequenceList,
        CancellationToken token)
    {
        if (page.Count == 0) return;

        if (events.TagTypes.Count == 0)
        {
            // Asked for and none can exist: "read, and there are none" (jasperfx#1318).
            if (bySequenceList)
            {
                foreach (var @event in page) @event.ReplaceTags([]);
            }

            return;
        }

        // The read path replaces each event's tags with exactly what is stored, so an event carrying none ends up with
        // an empty list rather than null (jasperfx#1318). The daemon's path adds to what an event may already carry.
        var read = bySequenceList ? new Dictionary<long, List<EventTag>>(page.Count) : null;

        var bySequence = new Dictionary<long, IEvent>(page.Count);
        var min = long.MaxValue;
        var max = long.MinValue;
        foreach (var @event in page)
        {
            bySequence[@event.Sequence] = @event;
            min = Math.Min(min, @event.Sequence);
            max = Math.Max(max, @event.Sequence);
        }

        foreach (var registration in events.TagTypes)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeout;
            if (bySequenceList)
            {
                command.CommandText =
                    $"select seq_id, value from {events.TagTableName(registration)} where seq_id in (select value from json_each(@seqs))";
                command.Parameters.AddWithValue("@seqs", "[" + string.Join(",", bySequence.Keys) + "]");
            }
            else
            {
                command.CommandText =
                    $"select seq_id, value from {events.TagTableName(registration)} where seq_id >= @min and seq_id <= @max";
                command.Parameters.AddWithValue("@min", min);
                command.Parameters.AddWithValue("@max", max);
            }

            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (!bySequence.TryGetValue(reader.GetInt64(0), out var @event)) continue;

                var value = TagInstance(registration, reader.GetValue(1));

                if (read is not null)
                {
                    if (!read.TryGetValue(@event.Sequence, out var tags)) read[@event.Sequence] = tags = [];
                    tags.Add(new EventTag(registration.TagType, value));
                    continue;
                }

                if (@event.Tags is { } existing && existing.Any(x => x.TagType == registration.TagType &&
                                                                      Equals(x.Value, value)))
                {
                    continue;
                }

                @event.AddTag(new EventTag(registration.TagType, value));
            }
        }

        if (read is null) return;

        foreach (var @event in page)
        {
            @event.ReplaceTags(read.TryGetValue(@event.Sequence, out var tags) ? tags : []);
        }
    }

    /// <summary>A stored tag value back as an instance of the registered tag type.</summary>
    internal static object TagInstance(ITagTypeRegistration registration, object stored)
    {
        var simpleType = registration.SimpleType;

        object simple = simpleType == typeof(Guid) ? Guid.Parse((string)stored)
            : simpleType == typeof(string) ? Convert.ToString(stored, CultureInfo.InvariantCulture)!
            // Fisher 2.2: the yyyy-MM-dd TEXT, read back through the shared codec.
            : simpleType == typeof(DateOnly) ? TagValueCodec.Parse((string)stored, typeof(DateOnly))
            : Convert.ChangeType(stored, simpleType, CultureInfo.InvariantCulture);

        if (registration.TagType == simpleType) return simple;

        // The codec's wrapper rule, which is what admits a BookingDay(DateOnly) tag (jasperfx#1453).
        return TagValueCodec.TryResolveWrapper(registration.TagType, out var info)
            ? StrongTypedIdResolver.Wrap(info, simple)
            : throw new InvalidOperationException(
                $"Tag type {registration.TagType.FullNameInCode()} wraps {simpleType.Name}, but Fisher can't build one from a stored value.");
    }
}
