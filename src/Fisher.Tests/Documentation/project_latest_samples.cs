using JasperFx.Events;

namespace Fisher.Tests.Documentation;

/*
 * The compiled source behind docs/events/projections/project-latest.md's ProjectLatestForCommit section
 * (fisher#685). The behaviour is pinned by FetchLatestCompliance's ProjectLatestForCommit facts (jasperfx#1524), which
 * replaced Events/project_latest_for_commit.cs in fisher#814.
 */

public static class project_latest_samples
{
    public static async Task<CommitTrace?> project_latest_for_commit(IDocumentSession session, Guid traceId,
        CancellationToken token)
    {
        #region sample_project_latest_for_commit
        var stream = await session.Events.FetchForWriting<CommitTrace>(traceId, token);
        stream.AppendOne(new TraceScanned("dock"));

        // The pending event gets its version, timestamp and metadata now, and the commit keeps them
        var trace = await session.Events.ProjectLatestForCommit<CommitTrace>(traceId, token);

        // Store the response beside the work, in the same transaction
        session.Store(new TraceReceipt { Id = traceId, Version = trace!.LastVersion, At = trace.LastTimestamp });

        await session.SaveChangesAsync(token);
        #endregion

        return trace;
    }
}

public class TraceReceipt
{
    public Guid Id { get; set; }
    public long Version { get; set; }
    public DateTimeOffset At { get; set; }
}

public record TraceOpened(string Name);

public record TraceScanned(string Place);

/// <summary>Records each event's envelope, so the sample can show what the call returns.</summary>
public class CommitTrace
{
    public Guid Id { get; set; }
    public List<string> Scans { get; set; } = [];
    public long LastVersion { get; set; }
    public DateTimeOffset LastTimestamp { get; set; }
    public string? LastCorrelationId { get; set; }
    public string? LastUserName { get; set; }

    public static CommitTrace Create(IEvent<TraceOpened> e) => new CommitTrace().Record(e);

    public void Apply(IEvent<TraceScanned> e)
    {
        Scans.Add($"{e.Data.Place}@{e.Version}");
        Record(e);
    }

    private CommitTrace Record(IEvent e)
    {
        LastVersion = e.Version;
        LastTimestamp = e.Timestamp;
        LastCorrelationId = e.CorrelationId;
        LastUserName = e.UserName;
        return this;
    }
}
