using JasperFx;
using JasperFx.Events.Projections;

namespace Fisher.Tests.Projections;

/// <summary>
///     fisher#109 (jasperfx#684, as polecat#1147): a composite with <c>KeepUnchangedMembers</c> on, deployed again
///     with its own version bumped and one member's version bumped, replays only the member that changed. The other
///     keeps its documents and its progress.
/// </summary>
/// <remarks>
///     <para>
///         <c>CompositeKeepUnchangedMembersCompliance</c> simulates a bump by deleting the composite's progression
///         row. These facts make a real one, across two stores over one file, which is the only way to see that the
///         members keep versions of their own: a composite member takes the composite's version (fisher#638), so
///         without that exception a bump renamed every member's progression row and document table, and nothing
///         could ever be kept.
///     </para>
///     <para>
///         The kept member's document is overwritten with a marker no replay produces, so a member that was torn
///         down and replayed reads 3, and one replayed over its rows reads 1002.
///     </para>
/// </remarks>
public class composite_keep_unchanged_members : IAsyncLifetime
{
    private const string CompositeName = "KeptMembersComposite";
    private const int Marked = 999;

    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("composite-keep-unchanged");
    private readonly Guid _streamId = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    private DocumentStore BuildStore(uint compositeVersion, uint changingVersion, bool keepUnchangedMembers = true)
        => BuildStore(options =>
        {
            #region sample_fisher_composite_keep_unchanged_members
            options.Projections.CompositeProjectionFor(CompositeName, composite =>
            {
                // Bump the composite's version and the version of each member you changed...
                composite.Version = compositeVersion;
                composite.Add(new KeptStableTallyProjection());
                composite.Add(new KeptChangingTallyProjection { Version = changingVersion });

                // ...and the members whose version didn't change keep their documents and their progress
                composite.KeepUnchangedMembers = keepUnchangedMembers;
            });
            #endregion
        });

    private DocumentStore BuildStore(Action<StoreOptions> configure)
        => DocumentStore.For(options =>
        {
            options.ConnectionString = _database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            configure(options);
        });

    private static async Task CatchUpAsync(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        try
        {
            await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
        }
        finally
        {
            await daemon.StopAllAsync();
        }
    }

    private static async Task RebuildAsync(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync(CompositeName, Token);
    }

    // Version 1 of everything: three events projected, then the stable member's document marked
    private async Task DeployVersionOneAsync(DocumentStore? store = null)
    {
        var owned = store == null;
        store ??= BuildStore(compositeVersion: 1, changingVersion: 1);

        try
        {
            await store.ApplyAllConfiguredChangesToDatabaseAsync(Token);

            await using (var session = store.LightweightSession())
            {
                session.Events.StartStream(_streamId, new KeptIncrement(), new KeptIncrement(), new KeptIncrement());
                await session.SaveChangesAsync(Token);
            }

            await CatchUpAsync(store);

            await using (var session = store.LightweightSession())
            {
                (await session.LoadAsync<KeptStableTally>(_streamId, Token))!.Count.ShouldBe(3);
                session.Store(new KeptStableTally { Id = _streamId, Count = Marked });
                await session.SaveChangesAsync(Token);
            }
        }
        finally
        {
            if (owned) await store.DisposeAsync();
        }
    }

    private async Task<long?> ProgressOfAsync(DocumentStore store, string shardName)
    {
        var progress = await store.Database.AllProjectionProgress(Token);
        return progress.SingleOrDefault(x => x.ShardName == shardName)?.Sequence;
    }

    [Fact]
    public async Task a_bump_replays_only_the_members_that_changed()
    {
        await DeployVersionOneAsync();

        await using var green = BuildStore(compositeVersion: 2, changingVersion: 2);

        // Each member kept the version it was given, so only the changed one gets a new table
        green.Options.Schema.MappingFor(typeof(KeptStableTally)).Alias.ShouldBe("keptstabletally");
        green.Options.Schema.MappingFor(typeof(KeptChangingTally)).Alias.ShouldBe("keptchangingtally_2");

        await CatchUpAsync(green);

        await using (var query = green.QuerySession())
        {
            // Neither torn down nor replayed over
            (await query.LoadAsync<KeptStableTally>(_streamId, Token))!.Count.ShouldBe(Marked);

            // The changed member replayed the stream into its new table
            (await query.LoadAsync<KeptChangingTally>(_streamId, Token))!.Count.ShouldBe(3);
        }

        // From here on the kept member is an ordinary member again
        await using (var session = green.LightweightSession())
        {
            session.Events.Append(_streamId, new KeptIncrement());
            await session.SaveChangesAsync(Token);
        }

        await CatchUpAsync(green);

        await using (var query = green.QuerySession())
        {
            (await query.LoadAsync<KeptStableTally>(_streamId, Token))!.Count.ShouldBe(Marked + 1);
            (await query.LoadAsync<KeptChangingTally>(_streamId, Token))!.Count.ShouldBe(4);
        }
    }

    [Fact]
    public async Task a_rebuild_right_after_a_bump_leaves_the_unchanged_members_table_and_progress_standing()
    {
        await DeployVersionOneAsync();

        await using var green = BuildStore(compositeVersion: 2, changingVersion: 2);
        await green.ApplyAllConfiguredChangesToDatabaseAsync(Token);

        (await ProgressOfAsync(green, "KeptStableTally:All")).ShouldBe(3L);

        await RebuildAsync(green);

        await using var query = green.QuerySession();
        (await query.LoadAsync<KeptStableTally>(_streamId, Token))!.Count.ShouldBe(Marked);
        (await query.LoadAsync<KeptChangingTally>(_streamId, Token))!.Count.ShouldBe(3);

        // The kept member's row survived the teardown, and the changed member has one for its new version
        (await ProgressOfAsync(green, "KeptStableTally:All")).ShouldBe(3L);
        (await ProgressOfAsync(green, "KeptChangingTally:V2:All")).ShouldBe(3L);
    }

    [Fact]
    public async Task a_rebuild_with_no_bump_still_rebuilds_every_member()
    {
        await using var blue = BuildStore(compositeVersion: 1, changingVersion: 1);
        await DeployVersionOneAsync(blue);

        // Every member is in lockstep with the composite, so this rebuild is a repair, and nothing is kept
        await RebuildAsync(blue);

        await using var query = blue.QuerySession();
        (await query.LoadAsync<KeptStableTally>(_streamId, Token))!.Count.ShouldBe(3);
        (await query.LoadAsync<KeptChangingTally>(_streamId, Token))!.Count.ShouldBe(3);
    }

    [Fact]
    public void without_the_setting_every_member_takes_the_composites_version()
    {
        // fisher#638 is unchanged when the setting is off
        using var store = BuildStore(compositeVersion: 2, changingVersion: 3, keepUnchangedMembers: false);

        store.Options.Schema.MappingFor(typeof(KeptStableTally)).Alias.ShouldBe("keptstabletally_2");
        store.Options.Schema.MappingFor(typeof(KeptChangingTally)).Alias.ShouldBe("keptchangingtally_2");
    }

    [Fact]
    public void a_composite_of_more_than_one_stage_gives_its_members_its_own_version()
    {
        // A later stage reads what the stages before it produce as they replay, so a multi-stage composite replays
        // every member whatever the setting, and its members take its version as before
        using var store = BuildStore(options => options.Projections.CompositeProjectionFor(CompositeName, composite =>
        {
            composite.Version = 2;
            composite.Add(new KeptStableTallyProjection());
            composite.Add(new KeptChangingTallyProjection(), stageNumber: 2);
            composite.KeepUnchangedMembers = true;
        }));

        store.Options.Schema.MappingFor(typeof(KeptStableTally)).Alias.ShouldBe("keptstabletally_2");
    }

    [Fact]
    public async Task a_multi_stage_composite_tears_down_every_member_even_with_the_setting_on()
    {
        // The refusal path: a member that may read another member's output must never keep a stale table. JasperFx
        // can't see enrichment edges, so the gate is structural -- more than one stage keeps nothing -- and Fisher's
        // teardown has to honour it even when a member's own row is ahead of the composite's.
        await using var store = BuildStore(options => options.Projections.CompositeProjectionFor(CompositeName,
            composite =>
            {
                composite.Add(new KeptStableTallyProjection());
                composite.Add(new KeptChangingTallyProjection(), stageNumber: 2);
                composite.KeepUnchangedMembers = true;
            }));

        await DeployVersionOneAsync(store);

        // What a bump of the composite looks like to the daemon: no row for the composite, the members' rows intact
        await store.Database.DeleteProjectionProgressByShardNameAsync($"{CompositeName}:All", Token);
        (await ProgressOfAsync(store, "KeptStableTally:All")).ShouldBe(3L);

        await RebuildAsync(store);

        await using var query = store.QuerySession();
        (await query.LoadAsync<KeptStableTally>(_streamId, Token))!.Count.ShouldBe(3);
    }
}

public record KeptIncrement;

public class KeptStableTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class KeptStableTallyProjection : Fisher.Projections.SingleStreamProjection<KeptStableTally, Guid>
{
    public KeptStableTallyProjection() => Name = "KeptStableTally";

    public KeptStableTally Create(KeptIncrement _) => new() { Count = 1 };

    public void Apply(KeptIncrement _, KeptStableTally tally) => tally.Count++;
}

public class KeptChangingTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class KeptChangingTallyProjection : Fisher.Projections.SingleStreamProjection<KeptChangingTally, Guid>
{
    public KeptChangingTallyProjection() => Name = "KeptChangingTally";

    public KeptChangingTally Create(KeptIncrement _) => new() { Count = 1 };

    public void Apply(KeptIncrement _, KeptChangingTally tally) => tally.Count++;
}
