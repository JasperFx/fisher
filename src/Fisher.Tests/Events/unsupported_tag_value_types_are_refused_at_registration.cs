using System.Collections.Concurrent;
using JasperFx.Events;
using Microsoft.Extensions.Logging;

namespace Fisher.Tests.Events;

public record struct RefusedTagDay(DateOnly Value);

public record struct RefusedTagMoment(DateTime Value);

public record struct RefusedTagWeek(string Value);

public record struct RefusedTagTicket(Guid Value);

public record RefusedTagMomentBooked(RefusedTagMoment Moment);

public record RefusedTagTicketOpened(RefusedTagTicket Ticket);

public class RefusedTagMomentTally
{
    public RefusedTagMoment Id { get; set; }
    public int Count { get; set; }
    public void Apply(RefusedTagMomentBooked _) => Count++;
}

public partial class RefusedTagMomentTallyProjection
    : Fisher.Projections.MultiStreamProjection<RefusedTagMomentTally, RefusedTagMoment>
{
    public RefusedTagMomentTallyProjection()
    {
        Identity<RefusedTagMomentBooked>(x => x.Moment);
    }
}

public class RefusedTagTicketTally
{
    public RefusedTagTicket Id { get; set; }
    public int Count { get; set; }
    public void Apply(RefusedTagTicketOpened _) => Count++;
}

public partial class RefusedTagTicketTallyProjection
    : Fisher.Projections.MultiStreamProjection<RefusedTagTicketTally, RefusedTagTicket>
{
    public RefusedTagTicketTallyProjection()
    {
        Identity<RefusedTagTicketOpened>(x => x.Ticket);
    }
}

/// <summary>
///     fisher#776 (marten#6331/#6333, polecat#1237). A tag type wrapping a value no tag table can hold registered without
///     complaint, and the store only refused it when it built the tag table. Since fisher#779 a DateOnly is one of the
///     supported values (yyyy-MM-dd TEXT), so a DateTime is the unsupported one here.
/// </summary>
public class unsupported_tag_value_types_are_refused_at_registration : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("unsupported_tag_types");

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public void register_tag_type_refuses_a_date_time_tag()
    {
        var events = new StoreOptions().Events;

        var ex = Should.Throw<InvalidOperationException>(() => events.RegisterTagType<RefusedTagMoment>());

        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
        ex.Message.ShouldContain(nameof(RefusedTagMoment));
        ex.Message.ShouldContain("Supported types: String, Guid, Int32, Int64, Int16, DateOnly");
    }

    [Fact]
    public void register_tag_type_with_a_table_suffix_refuses_a_date_time_tag()
    {
        var events = new StoreOptions().Events;

        Should.Throw<InvalidOperationException>(() => events.RegisterTagType<RefusedTagMoment>("moment"))
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact]
    public void register_tag_type_accepts_a_date_only_tag()
    {
        // fisher#779
        new StoreOptions().Events.RegisterTagType<RefusedTagDay>().SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact]
    public void a_refused_registration_leaves_nothing_registered()
    {
        var options = new StoreOptions();

        Should.Throw<InvalidOperationException>(() => options.Events.RegisterTagType<RefusedTagMoment>());

        options.EventGraph.FindTagType(typeof(RefusedTagMoment)).ShouldBeNull();
    }

    [Fact]
    public void the_explicit_unwrapper_overload_refuses_an_unsupported_inner_type()
    {
        var options = new StoreOptions();

        var ex = Should.Throw<InvalidOperationException>(() =>
            options.Events.RegisterTagType<RefusedTagMoment, DateTime>(x => x.Value, "moment"));

        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
        options.EventGraph.FindTagType(typeof(RefusedTagMoment)).ShouldBeNull();
    }

    [Fact]
    public void supported_inner_types_still_register()
    {
        var events = new StoreOptions().Events;

        events.RegisterTagType<RefusedTagWeek>().SimpleType.ShouldBe(typeof(string));
        events.RegisterTagType<RefusedTagTicket>().SimpleType.ShouldBe(typeof(Guid));
        events.RegisterTagType<RefusedTagDay, DateOnly>(x => x.Value, "day").SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact]
    public void a_registration_made_around_the_store_options_is_refused_when_the_store_is_built()
    {
        // EventRegistry's own member, which Fisher's checked one hides: the store refuses it when it is built, not
        // later when the tag table is
        var ex = Should.Throw<InvalidOperationException>(() => DocumentStore.For(opts =>
        {
            opts.ConnectionString = _database.ConnectionString;
            ((EventRegistry)opts.EventGraph).RegisterTagType<RefusedTagMoment>();
        }));

        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact]
    public void discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why()
    {
        // An application must not fail to start over a tag it never asked for
        var logger = new RecordingLogger();
        var graph = new StoreOptions().EventGraph;
        var projection = new RefusedTagMomentTallyProjection();

        graph.ProjectionsForTagDiscovery([projection], logger).ShouldBeEmpty();

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact]
    public void discovery_keeps_an_identity_it_can_store()
    {
        var logger = new RecordingLogger();
        var graph = new StoreOptions().EventGraph;
        var projection = new RefusedTagTicketTallyProjection();

        graph.ProjectionsForTagDiscovery([projection], logger).ShouldHaveSingleItem().ShouldBeSameAs(projection);

        logger.Warnings.ShouldBeEmpty();
    }

    private class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public string[] Warnings => _warnings.ToArray();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                _warnings.Enqueue(formatter(state, exception));
            }
        }

        private class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
