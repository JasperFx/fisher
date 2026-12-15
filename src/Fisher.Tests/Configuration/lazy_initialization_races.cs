using Fisher.Storage;
using Fisher.Tests.Documents;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#762: the lazily created members two first readers could each create, and a value type registered after
///     the store was built.
/// </summary>
/// <remarks>
///     Each race releases several threads from one <see cref="Barrier" /> at a fresh instance's first read, many
///     times, and fails if any round handed out more than one instance. With <c>??=</c> the rounds that lose are a
///     matter of timing, so these are probabilistic in the failing direction and deterministic in the passing one.
/// </remarks>
public class lazy_initialization_races
{
    private const int Rounds = 200;
    private const int Readers = 8;

    /// <summary>The rounds in which <paramref name="read" /> did not hand every reader the same instance.</summary>
    private static int RoundsWithMoreThanOne<TSubject>(Func<TSubject> create, Func<TSubject, object> read)
    {
        var lost = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var subject = create();
            var seen = new object[Readers];

            using (var barrier = new Barrier(Readers))
            {
                var threads = Enumerable.Range(0, Readers).Select(i => new Thread(() =>
                {
                    barrier.SignalAndWait();
                    seen[i] = read(subject);
                })).ToArray();

                foreach (var thread in threads) thread.Start();
                foreach (var thread in threads) thread.Join();
            }

            if (seen.Distinct(ReferenceEqualityComparer.Instance).Count() > 1)
            {
                lost++;
            }

            (subject as IDisposable)?.Dispose();
        }

        return lost;
    }

    private static FisherDatabase NewDatabase()
        => new(new StoreOptions { ConnectionString = "Data Source=" + Path.Combine(Path.GetTempPath(), "fisher-762-never-opened.db") });

    /// <summary>
    ///     The daemon's constructor reads <c>Tracker</c> while other readers may be reading it for the first time; two
    ///     trackers left one side watching a tracker the daemon never publishes to.
    /// </summary>
    [Fact]
    public void every_first_reader_gets_the_one_shard_state_tracker()
        => RoundsWithMoreThanOne(NewDatabase, x => x.Tracker).ShouldBe(0);

    /// <summary>Two sequence factories were two Hi-Lo instances per sequence, each reserving a block.</summary>
    [Fact]
    public void every_first_reader_gets_the_one_sequence_factory()
        => RoundsWithMoreThanOne(NewDatabase, x => x.SequenceSource).ShouldBe(0);

    [Fact]
    public void every_first_reader_gets_the_one_provider_registry()
        => RoundsWithMoreThanOne(NewDatabase, x => x.Providers).ShouldBe(0);

    [Fact]
    public void every_first_reader_gets_the_one_closed_shape_event_storage()
        => RoundsWithMoreThanOne(() => new StoreOptions(), x => x.EventGraph.ClosedShapeEventStorage).ShouldBe(0);

    [Fact]
    public void every_first_reader_gets_the_one_natural_key_projection()
        => RoundsWithMoreThanOne(() => new StoreOptions(), x => x.Projections.NaturalKeyProjection).ShouldBe(0);

    [Fact]
    public void every_first_reader_gets_the_one_set_of_inline_projections()
        => RoundsWithMoreThanOne(() =>
        {
            // One inline projection at least: with none, every call's empty array is the one shared empty array.
            var options = new StoreOptions();
            options.Projections.Snapshot<Mooring>(JasperFx.Events.Projections.SnapshotLifecycle.Inline);
            return options;
        }, x => x.Projections.BuildInlineProjections()).ShouldBe(0);

    /// <summary>
    ///     The serializer's converter factory and LINQ hold the registered value types by reference, so a registration
    ///     after the store is built would mutate a <c>Dictionary</c> under concurrent reads. Refused instead.
    /// </summary>
    [Fact]
    public void registering_a_value_type_after_the_store_is_built_is_refused()
    {
        var options = new StoreOptions
        {
            ConnectionString = "Data Source=" + Path.Combine(Path.GetTempPath(), "fisher-762-" + Guid.NewGuid().ToString("N") + ".db")
        };
        options.RegisterValueType<RodId>();

        using var store = new DocumentStore(options);

        Should.Throw<InvalidOperationException>(() => options.RegisterValueType<HookId>())
            .Message.ShouldContain("already been built");
        Should.Throw<InvalidOperationException>(() => options.RegisterValueType(typeof(SwivelId)))
            .Message.ShouldContain("already been built");

        options.RegisteredValueTypes.Keys.ShouldBe(new[] { typeof(RodId) });
    }
}
