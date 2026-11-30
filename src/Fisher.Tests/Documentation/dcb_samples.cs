using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Documentation;

/*
 * The compiled source behind docs/events/dcb.md.
 *
 * See "Documentation samples" in CLAUDE.md: every sample a reader would copy lives in a
 * #region here and is pulled into the markdown by mdsnippets, so a sample that stops compiling
 * fails the build rather than going stale in a page nobody rebuilds.
 */

public record SeatReserved(string Seat);

public record SeatReleased(string Seat);

#region sample_dcb_boundary_aggregate
[BoundaryAggregate]
public partial class ShowSeating
{
    public HashSet<string> Reserved { get; } = [];

    public void Apply(SeatReserved e) => Reserved.Add(e.Seat);

    public void Apply(SeatReleased e) => Reserved.Remove(e.Seat);
}
#endregion

public static class dcb_reading_samples
{
    public static async Task ReadTagsBack(IQuerySession session, EventTagQuery query)
    {
        #region sample_dcb_read_tags_back
        var events = await session.Events.QueryByTagsAsync(query, includeTags: true);
        var page = await session.Events.QueryEventsAsync(new EventQuery { IncludeTags = true });
        #endregion
    }

    public static async Task ListTagValues(DocumentStore store)
    {
        #region sample_dcb_list_tag_values
        var database = (IEventDatabase)store.Database;
        var page = await database.FetchTagValuesAsync(new TagValueQuery("course") { PageSize = 50 });
        var next = await database.FetchTagValuesAsync(new TagValueQuery("course") { After = page.NextAfter });
        #endregion
    }
}
