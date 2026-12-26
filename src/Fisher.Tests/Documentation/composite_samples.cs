using JasperFx.Events;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Documentation;

/*
 * The compiled source behind docs/events/projections/composite.md.
 *
 * See "Documentation samples" in CLAUDE.md: every sample a reader would copy lives in a
 * #region here and is pulled into the markdown by mdsnippets, so a sample that stops compiling
 * fails the build rather than going stale in a page nobody rebuilds.
 */

public static class composite_samples
{
    public static DocumentStore a_bare_member_that_names_what_it_writes(string connectionString)
    {
        #region sample_composite_member_names_what_it_writes
        var store = DocumentStore.For(options =>
        {
            options.ConnectionString = connectionString;

            options.Projections.CompositeProjectionFor("reporting", composite =>
            {
                // CleaningScheduleProjection implements IPublishesTypes, so a rebuild of "reporting" deletes every
                // CleaningSchedule before it replays. No teardown rule is needed at registration.
                composite.Add(new CleaningScheduleProjection());
            });
        });
        #endregion

        return store;
    }

    public class CleaningSchedule
    {
        public Guid Id { get; set; }
        public int Visits { get; set; }
    }

    public record RoomCleaned;

    #region sample_bare_projection_implementing_ipublishestypes
    public class CleaningScheduleProjection : Fisher.Projections.IProjection, IPublishesTypes
    {
        // What this projection writes. A rebuild clears these documents first, wherever the projection is
        // registered: on its own, or as a member of a composite.
        public IEnumerable<Type> PublishedTypes() => [typeof(CleaningSchedule)];

        public async Task ApplyAsync(IDocumentSession operations, IReadOnlyList<IEvent> events,
            CancellationToken cancellation)
        {
            foreach (var stream in events.Where(x => x.Data is RoomCleaned).GroupBy(x => x.StreamId))
            {
                var schedule = await operations.LoadAsync<CleaningSchedule>(stream.Key, cancellation)
                               ?? new CleaningSchedule { Id = stream.Key };

                schedule.Visits += stream.Count();
                operations.Store(schedule);
            }
        }
    }
    #endregion
}
