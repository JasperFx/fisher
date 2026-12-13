using System.Reflection;
using System.Reflection.PortableExecutable;
using Fisher;
using Fisher.AspNetCore;
using Fisher.EntityFrameworkCore;
using Fisher.Linq;
using JasperFx;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;

// fisher#727 — see ReadyToRunConsumer.csproj. Exits non-zero on any failure, so CI fails with it.

var expectReadyToRun = args.Contains("expect-ready-to-run");
var failures = new List<string>();

var path = Path.Combine(Path.GetTempPath(), $"fisher_r2r_smoke_{Guid.NewGuid():n}.db");

try
{
    var services = new ServiceCollection();
    services.AddFisher(options =>
    {
        options.Connection($"Data Source={path}");
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.Projections.Snapshot<Tally>(SnapshotLifecycle.Inline);
    });

    await using (var provider = services.BuildServiceProvider())
    {
        var store = provider.GetRequiredService<IDocumentStore>();

        // Documents: a write, a load, LINQ
        var docId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Store(new Widget { Id = docId, Name = "ready-to-run", Size = 3 });
            session.Store(new Widget { Id = Guid.NewGuid(), Name = "other", Size = 7 });
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            var loaded = await query.LoadAsync<Widget>(docId);
            if (loaded?.Name != "ready-to-run") failures.Add($"LoadAsync returned '{loaded?.Name}'");

            var big = await query.Query<Widget>().Where(x => x.Size > 5).ToListAsync();
            if (big.Count != 1 || big[0].Name != "other")
            {
                failures.Add($"LINQ returned [{string.Join(", ", big.Select(x => x.Name))}]");
            }
        }

        // Events: an append with an inline snapshot, a fetch and a live aggregation
        var streamId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Tally>(streamId, new Counted(2), new Counted(5));
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            var events = await query.Events.FetchStreamAsync(streamId);
            if (events.Count != 2) failures.Add($"FetchStreamAsync returned {events.Count} events");

            var inline = await query.LoadAsync<Tally>(streamId);
            if (inline?.Total != 7) failures.Add($"the inline snapshot wrote {inline?.Total}");

            var live = await query.Events.AggregateStreamAsync<Tally>(streamId);
            if (live?.Total != 7) failures.Add($"AggregateStreamAsync returned {live?.Total}");
        }
    }
}
catch (Exception e)
{
    failures.Add(e.ToString());
}
finally
{
    foreach (var file in new[] { path, path + "-wal", path + "-shm" })
    {
        try { File.Delete(file); } catch (IOException) { }
    }
}

if (expectReadyToRun)
{
    foreach (var assembly in new[]
             {
                 typeof(IDocumentStore).Assembly, typeof(StreamEvents).Assembly,
                 typeof(EfCoreProjectionExtensions).Assembly
             })
    {
        var name = assembly.GetName().Name;
        using var pe = new PEReader(File.OpenRead(assembly.Location));
        var readyToRun = pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size > 0;
        if (!readyToRun) failures.Add($"{name} is not a ReadyToRun image");

        // MethodImplAttributes.Async (0x2000) marks a runtime-async method
        var runtimeAsync = assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                                          BindingFlags.Public | BindingFlags.NonPublic))
            .Count(m => ((int)m.MethodImplementationFlags & 0x2000) != 0);

        Console.WriteLine($"{name}: ReadyToRun={readyToRun}, runtime-async methods={runtimeAsync}");

#if FISHER_RUNTIME_ASYNC
        if (runtimeAsync == 0) failures.Add($"{name} has no runtime-async methods");
#endif
    }
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("ReadyToRun smoke FAILED:");
    foreach (var failure in failures) Console.Error.WriteLine("  " + failure);
    return 1;
}

Console.WriteLine("ReadyToRun smoke passed");
return 0;

public class Widget
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Size { get; set; }
}

public record Counted(int Amount);

public class Tally
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public static Tally Create(Counted counted) => new() { Total = counted.Amount };

    public void Apply(Counted counted) => Total += counted.Amount;
}
