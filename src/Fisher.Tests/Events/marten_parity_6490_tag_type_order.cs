using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Fisher.Tests.Events;

public record OrderedCourseTag(Guid Value);

public record OrderedStudentTag(Guid Value);

public record OrderedEnrollment(string Name);

/// <summary>
///     Parity check for marten#6490: Marten's <c>mt_quick_append_events</c> takes one tag array per tag type, by
///     position in the store's tag type order, and that order can differ between two applications sharing an event
///     store. Here two stores register the same tag types in opposite orders against one database, and the one that
///     did not create it appends an event carrying both tags. Each value has to land in its own tag type's table.
/// </summary>
public class marten_parity_6490_tag_type_order : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("marten-6490");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    private DocumentStore BuildStore(AutoCreate autoCreate, bool courseFirst) => DocumentStore.For(options =>
    {
        options.ConnectionString = _database.ConnectionString;
        options.AutoCreateSchemaObjects = autoCreate;
        options.Events.AddEventType<OrderedEnrollment>();
        if (courseFirst)
        {
            options.Events.RegisterTagType<OrderedCourseTag>("ordered_course");
            options.Events.RegisterTagType<OrderedStudentTag>("ordered_student");
        }
        else
        {
            options.Events.RegisterTagType<OrderedStudentTag>("ordered_student");
            options.Events.RegisterTagType<OrderedCourseTag>("ordered_course");
        }
    });

    private async Task<string[]> ValuesInAsync(DocumentStore store, string table)
    {
        await using var connection = await store.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select cast(value as text) from {table}";

        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token)) values.Add(reader.GetString(0));
        return values.ToArray();
    }

    [Fact]
    public async Task a_store_with_the_other_tag_type_order_writes_each_tag_into_its_own_table()
    {
        // The store that creates the schema: course, then student
        await using var creator = BuildStore(AutoCreate.All, courseFirst: true);
        await creator.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        // Another application on the same database: student, then course, and no schema changes of its own
        await using var other = BuildStore(AutoCreate.None, courseFirst: false);

        var course = new OrderedCourseTag(Guid.NewGuid());
        var student = new OrderedStudentTag(Guid.NewGuid());

        await using (var session = other.LightweightSession())
        {
            var e = session.Events.BuildEvent(new OrderedEnrollment("Ann"));
            e.WithTag(course, student);
            session.Events.StartStream(Guid.NewGuid(), e);
            await session.SaveChangesAsync(Token);
        }

        var courses = await ValuesInAsync(creator, "fi_event_tag_ordered_course");
        var students = await ValuesInAsync(creator, "fi_event_tag_ordered_student");
        courses.Length.ShouldBe(1);
        students.Length.ShouldBe(1);
        courses[0].ShouldContain(course.Value.ToString(), Case.Insensitive);
        students[0].ShouldContain(student.Value.ToString(), Case.Insensitive);

        await using var query = creator.QuerySession();
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(course), Token)).Count.ShouldBe(1);
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(student), Token)).Count.ShouldBe(1);
    }
}
