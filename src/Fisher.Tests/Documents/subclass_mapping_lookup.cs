using Fisher.Storage;

namespace Fisher.Tests.Documents;

/// <summary>
///     fisher#760: <c>MappingFor</c> finds a sub-class's hierarchy mapping by a keyed lookup, rather than by
///     scanning every mapping's sub-classes on every call.
/// </summary>
/// <remarks>
///     <c>BaseMappingFor</c> ran at the start of every <c>MappingFor</c>, which sits on the session's hot paths. It
///     read <c>_mappings.Values</c>, which on a <c>ConcurrentDictionary</c> takes every bucket lock and copies the
///     lot, and then enumerated each mapping's <c>SubClasses</c> list, which <c>AddSubClass</c> writes.
/// </remarks>
public class subclass_mapping_lookup
{
    public class Tackle
    {
        public Guid Id { get; set; }
    }

    public class Rod : Tackle;

    public class Reel : Tackle;

    public class Lure<T> : Tackle;

    public class Bait
    {
        public Guid Id { get; set; }
    }

    [Fact]
    public void a_registered_subclass_resolves_to_its_hierarchy_mapping()
    {
        var options = new StoreOptions();
        options.Schema.For<Tackle>().AddSubClass<Rod>().AddSubClass(typeof(Reel), "spinning_reel");

        var tackle = options.Schema.MappingFor(typeof(Tackle));

        options.Schema.MappingFor(typeof(Rod)).ShouldBeSameAs(tackle);
        options.Schema.MappingFor(typeof(Reel)).ShouldBeSameAs(tackle);
        options.Schema.For<Rod>().Mapping.ShouldBeSameAs(tackle);

        // A sub-class never acquires a mapping, or a table, of its own.
        options.Schema.HasMappingFor(typeof(Rod)).ShouldBeFalse();
        options.Schema.HasMappingFor(typeof(Reel)).ShouldBeFalse();
        options.Schema.AllMappings().ShouldBe(new[] { tackle });

        // And a type that is no sub-class still gets one.
        options.Schema.MappingFor(typeof(Bait)).ShouldNotBeSameAs(tackle);
        options.Schema.BaseMappingFor(typeof(Bait)).ShouldBeNull();
        options.Schema.BaseMappingFor(typeof(Tackle)).ShouldBeNull();
    }

    /// <summary>A sub-class mapped as a document of its own before it was registered still joins its hierarchy.</summary>
    [Fact]
    public void a_subclass_mapped_before_it_was_registered_still_resolves_to_its_hierarchy()
    {
        var options = new StoreOptions();
        var early = options.Schema.MappingFor(typeof(Rod));

        options.Schema.For<Tackle>().AddSubClass<Rod>();

        var rod = options.Schema.MappingFor(typeof(Rod));
        rod.ShouldNotBeSameAs(early);
        rod.ShouldBeSameAs(options.Schema.MappingFor(typeof(Tackle)));
    }

    /// <summary>
    ///     The direct evidence that nothing is enumerated: once the types are mapped, resolving them allocates
    ///     nothing. The scan allocated a copy of <c>_mappings.Values</c> on every call, so this failed every time.
    /// </summary>
    [Fact]
    public void resolving_a_mapped_type_does_not_allocate()
    {
        var options = new StoreOptions();
        options.Schema.For<Tackle>().AddSubClass<Rod>();
        options.Schema.For<Bait>();

        // Warm up, so the first-call costs (JIT, the generic dictionary) are not counted.
        for (var i = 0; i < 100; i++)
        {
            options.Schema.MappingFor(typeof(Rod));
            options.Schema.MappingFor(typeof(Tackle));
            options.Schema.MappingFor(typeof(Bait));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 1_000; i++)
        {
            options.Schema.MappingFor(typeof(Rod));
            options.Schema.MappingFor(typeof(Tackle));
            options.Schema.MappingFor(typeof(Bait));
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBe(0L);
    }

    /// <summary>
    ///     Sub-classes registered while another thread resolves mappings. The scan read each mapping's
    ///     <c>SubClasses</c> list while <c>AddSubClass</c> appended to it, and LINQ walks a list's backing array
    ///     without the enumerator's version check, so a read that overlapped a resize met a slot not written yet and
    ///     threw <c>NullReferenceException</c>. The lookup never touches that list.
    /// </summary>
    [Fact]
    public void registering_subclasses_while_mappings_resolve()
    {
        const int rounds = 400;
        var leafTypes = LeafTypes().Take(200).ToArray();
        leafTypes.Length.ShouldBe(200);

        for (var round = 0; round < rounds; round++)
        {
            var options = new StoreOptions();
            var tackle = options.Schema.For<Tackle>();
            options.Schema.For<Bait>();

            using var barrier = new Barrier(2);
            var registering = true;
            Exception? failure = null;

            var registrar = new Thread(() =>
            {
                barrier.SignalAndWait();
                try
                {
                    for (var i = 0; i < leafTypes.Length; i++)
                    {
                        tackle.AddSubClass(leafTypes[i], "lure_" + i);
                    }
                }
                finally
                {
                    Volatile.Write(ref registering, false);
                }
            });

            var reader = new Thread(() =>
            {
                barrier.SignalAndWait();
                try
                {
                    while (Volatile.Read(ref registering))
                    {
                        options.Schema.MappingFor(typeof(Bait));
                    }
                }
                catch (Exception e)
                {
                    failure = e;
                }
            });

            registrar.Start();
            reader.Start();
            registrar.Join();
            reader.Join();

            failure.ShouldBeNull($"Round {round}: {failure}");

            foreach (var leaf in leafTypes)
            {
                options.Schema.MappingFor(leaf).ShouldBeSameAs(tackle.Mapping);
            }
        }
    }

    /// <summary>Distinct sub-classes of <see cref="Tackle" />, as many as a test wants.</summary>
    private static IEnumerable<Type> LeafTypes()
    {
        Type[] arguments =
        [
            typeof(int), typeof(long), typeof(short), typeof(byte), typeof(string), typeof(Guid), typeof(decimal),
            typeof(double), typeof(float), typeof(bool), typeof(char), typeof(DateTime), typeof(DateTimeOffset),
            typeof(TimeSpan), typeof(Uri), typeof(object)
        ];

        foreach (var first in arguments)
        {
            yield return typeof(Lure<>).MakeGenericType(first);

            foreach (var second in arguments)
            {
                yield return typeof(Lure<>).MakeGenericType(typeof(ValueTuple<,>).MakeGenericType(first, second));
            }
        }
    }
}
