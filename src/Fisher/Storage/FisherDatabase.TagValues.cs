using System.Globalization;
using System.Text;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;

namespace Fisher.Storage;

/// <summary>
///     <see cref="JasperFx.Events.IEventDatabase.FetchTagValuesAsync" /> (fisher#709, jasperfx#1317): one tag type's
///     values in this file, a page at a time, each with how many live events carry it and the first and last of their
///     sequences.
/// </summary>
/// <remarks>
///     <para>
///         <b>One keyset range scan over the tag table's primary key.</b> <c>fi_event_tag_*</c> is keyed
///         <c>(value, seq_id)</c>, so <c>group by value order by value</c> walks it in order from
///         <see cref="TagValueQuery.After" /> and stops after the page. Each tag row is joined to its event, by
///         <c>seq_id</c>, for the archived flag and the tenant, which the tag table does not carry.
///     </para>
///     <para>
///         <b>The order is SQLite's order of the stored value</b>: a number tag is stored as INTEGER and orders
///         numerically, a string or Guid tag as TEXT and orders by its bytes (a Guid as lowercase text). One more row
///         than the page is read, so <see cref="TagValuePage.NextAfter" /> is null exactly when nothing follows.
///     </para>
///     <para>
///         <b>The tenant is a predicate only under conjoined tenancy</b>, as in <c>CountEventsInRangesAsync</c>. Under a
///         database per tenant this file already is the tenant. Archived events never count, so a value carried only by
///         archived events is not listed. A file with no event tables lists nothing (fisher#332).
///     </para>
///     <para>
///         <see cref="TagValueQuery.Prefix" /> is a <c>like</c>, which SQLite compares case-insensitively for ASCII: a
///         Guid or a number in any casing matches, and a non-ASCII string tag matches by its exact casing, the same
///         limit <c>EventQuery.TagValues</c> has.
///     </para>
/// </remarks>
public partial class FisherDatabase
{
    /// <inheritdoc />
    public async Task<TagValuePage> FetchTagValuesAsync(TagValueQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.AssertIsWellFormed();

        var registration = _events.TagTypes.RequireByTagName(query.TagName, nameof(TagValueQuery.TagName));

        var sql = new StringBuilder("select t.value, count(*), min(t.seq_id), max(t.seq_id) from ")
            .Append(_events.TagTableName(registration))
            .Append(" t join ")
            .Append(_events.EventsTableName)
            .Append(" e on e.seq_id = t.seq_id where e.is_archived = 0");

        var tenantId = _events.TenancyStyle == TenancyStyle.Conjoined ? query.TenantId : null;
        if (tenantId is not null) sql.Append(" and e.tenant_id = @tenant_id");

        var after = query.After is null ? null : KeysetValue(registration, query.After);
        if (after is not null) sql.Append(" and t.value > @after");

        var prefix = string.IsNullOrEmpty(query.Prefix) ? null : query.Prefix;
        if (prefix is not null) sql.Append(@" and t.value like @prefix escape '\'");

        sql.Append(" group by t.value order by t.value limit @take");

        return await ReadWhenStorageExistsAsync(async ct =>
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql.ToString();
            command.CommandTimeout = _options.CommandTimeout;

            if (tenantId is not null) command.Parameters.AddWithValue("@tenant_id", tenantId);
            if (after is not null) command.Parameters.AddWithValue("@after", after);
            if (prefix is not null) command.Parameters.AddWithValue("@prefix", EscapeLike(prefix) + "%");
            command.Parameters.AddWithValue("@take", (long)query.PageSize + 1);

            var values = new List<TagValueSummary>(Math.Min(query.PageSize, 1000) + 1);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var stored = reader.GetValue(0);
                // The stored text or INTEGER, as TagValueCodec.Format writes it: a DateOnly tag is already
                // its yyyy-MM-dd text, and a number is written invariant.
                var value = stored is string text
                    ? text
                    : TagValueCodec.Format(stored);

                values.Add(new TagValueSummary(value, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
            }

            if (values.Count <= query.PageSize) return new TagValuePage(values, null);

            values.RemoveAt(values.Count - 1);
            return new TagValuePage(values, values[^1].Value);
        }, TagValuePage.Empty, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     A keyset position in the form the tag table stores it: an INTEGER for a number tag, lowercase text for a
    ///     Guid, the string itself otherwise — the inverse of <c>EventTagWriter.ToDatabaseValue</c>.
    /// </summary>
    private static object KeysetValue(ITagTypeRegistration registration, string after)
    {
        var simple = registration.SimpleType;

        if (simple == typeof(Guid))
        {
            return Guid.TryParse(after, out var guid)
                ? guid.ToString()
                : throw new ArgumentException(
                    $"'{after}' is not a {registration.TagType.Name} value: the tag holds a Guid.",
                    $"{nameof(TagValueQuery)}.{nameof(TagValueQuery.After)}");
        }

        if (simple == typeof(int) || simple == typeof(long) || simple == typeof(short))
        {
            return long.TryParse(after, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                ? number
                : throw new ArgumentException(
                    $"'{after}' is not a {registration.TagType.Name} value: the tag holds a number.",
                    $"{nameof(TagValueQuery)}.{nameof(TagValueQuery.After)}");
        }

        // Fisher 2.2: a DateOnly tag pages on its yyyy-MM-dd text, which sorts in date order.
        if (simple == typeof(DateOnly))
        {
            return TagValueCodec.TryParse(after, typeof(DateOnly), out var day)
                ? TagValueCodec.Format(day)
                : throw new ArgumentException(
                    $"'{after}' is not a {registration.TagType.Name} value: the tag holds a DateOnly ({TagValueCodec.DateOnlyFormat}).",
                    $"{nameof(TagValueQuery)}.{nameof(TagValueQuery.After)}");
        }

        return after;
    }

    private static string EscapeLike(string text)
        => text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
