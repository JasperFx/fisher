using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Fisher.Tests.Configuration;

/// <summary>
///     <c>AddFisher(...)</c> — fisher#20.
/// </summary>
/// <remarks>
///     The gap this closed was not a missing feature but a missing on-ramp: every Fisher application
///     built a <c>DocumentStore</c> by hand, called
///     <c>ApplyAllConfiguredChangesToDatabaseAsync</c> itself and hosted the daemon itself. So the
///     assertions are about lifetimes, about the opt-ins actually taking effect at host start, and
///     about the one mode Fisher refuses.
/// </remarks>
public class service_registration : IAsyncLifetime
{
    private readonly TemporaryDatabase _database = TemporaryDatabase.Create("registration");

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    private ServiceProvider ProviderFor(Action<FisherConfigurationExpression>? configure = null,
        Action<StoreOptions>? options = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var expression = services.AddFisher(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
            options?.Invoke(o);
        });

        configure?.Invoke(expression);

        return services.BuildServiceProvider();
    }

    // ---- lifetimes ----

    [Fact]
    public void the_store_is_a_singleton()
    {
        using var provider = ProviderFor();

        var first = provider.GetRequiredService<DocumentStore>();
        var second = provider.GetRequiredService<DocumentStore>();

        first.ShouldBeSameAs(second);
    }

    [Fact]
    public void sessions_are_scoped()
    {
        using var provider = ProviderFor();

        using var scope = provider.CreateScope();
        var first = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var second = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        first.ShouldBeSameAs(second);

        using var other = provider.CreateScope();
        other.ServiceProvider.GetRequiredService<IDocumentSession>().ShouldNotBeSameAs(first);
    }

    [Fact]
    public void a_query_session_resolves_too()
    {
        using var provider = ProviderFor();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IQuerySession>().ShouldNotBeNull();
    }

    /// <summary>
    ///     The bridge CritterWatch and Wolverine discover a store through. <c>DocumentStore</c>
    ///     implements <see cref="IEventStore" /> explicitly, so without the registration the store is
    ///     invisible to <c>GetServices&lt;IEventStore&gt;()</c> despite implementing it.
    /// </summary>
    [Fact]
    public void the_store_is_discoverable_as_an_event_store()
    {
        using var provider = ProviderFor();

        provider.GetServices<IEventStore>().ShouldHaveSingleItem()
            .ShouldBeSameAs(provider.GetRequiredService<DocumentStore>());
    }

    /// <summary>
    ///     The document half of the same bridge (fisher#303). <c>DocumentStore</c> implements both of
    ///     these explicitly too, so neither reached the container and a store-agnostic consumer read
    ///     the document half of a Fisher host as <b>absent</b> rather than unavailable — which is what
    ///     the graceful-no-op pattern those interfaces document turns into: a console that renders "no
    ///     documents" for a store that has them.
    /// </summary>
    /// <remarks>
    ///     <c>document_diagnostics</c> exercises the implementation by casting the store directly,
    ///     which is exactly why this went unnoticed: every assertion about the behaviour passed while
    ///     the only route a consumer actually takes returned nothing.
    /// </remarks>
    [Fact]
    public void the_store_is_discoverable_as_document_diagnostics()
    {
        using var provider = ProviderFor();

        provider.GetServices<JasperFx.Documents.IDocumentStoreDiagnostics>().ShouldHaveSingleItem()
            .ShouldBeSameAs(provider.GetRequiredService<DocumentStore>());
    }

    /// <summary>
    ///     fisher#364 — the write sibling is registered beside the reader. A writer implemented but never
    ///     registered is fisher#303 one interface over: a console resolving it gets nothing and offers no
    ///     editing, with nothing to say why.
    /// </summary>
    [Fact]
    public void the_store_is_discoverable_as_a_document_diagnostics_writer()
    {
        using var provider = ProviderFor();

        var writer = provider.GetServices<JasperFx.Documents.IDocumentStoreDiagnosticsWriter>().ShouldHaveSingleItem();
        writer.ShouldBeSameAs(provider.GetRequiredService<DocumentStore>());
        writer.Subject.ShouldBe(provider.GetRequiredService<JasperFx.Documents.IDocumentStoreDiagnostics>().Subject);
    }

    [Fact]
    public void the_store_is_discoverable_as_a_document_usage_source()
    {
        using var provider = ProviderFor();

        provider.GetServices<IDocumentStoreUsageSource>().ShouldHaveSingleItem()
            .ShouldBeSameAs(provider.GetRequiredService<DocumentStore>());
    }

    [Fact]
    public void the_connection_string_overload_configures_the_store()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFisher(_database.ConnectionString);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<DocumentStore>().Options.ConnectionString
            .ShouldBe(_database.ConnectionString);
    }

    /// <summary>
    ///     The seam exists so session policy is decided once. <c>TryAddSingleton</c> is what lets a
    ///     registration land on either side of <c>AddFisher</c> and still win.
    /// </summary>
    [Fact]
    public void a_custom_session_factory_replaces_the_default()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISessionFactory, CountingSessionFactory>();
        services.AddFisher(o =>
        {
            o.ConnectionString = _database.ConnectionString;
            o.AutoCreateSchemaObjects = AutoCreate.All;
        });

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ISessionFactory>().ShouldBeOfType<CountingSessionFactory>();
    }

    // ---- the daemon mode Fisher refuses ----

    /// <summary>
    ///     Refused rather than silently downgraded to Solo. Accepting it would give an application the
    ///     opposite of the guarantee it asked for — every node projecting at once — and the reason is a
    ///     real property of the store rather than an unimplemented feature.
    /// </summary>
    [Fact]
    public void hot_cold_is_refused_and_says_why()
    {
        var services = new ServiceCollection();

        var ex = Should.Throw<NotSupportedException>(() =>
            services.AddFisher(_database.ConnectionString).AddAsyncDaemon(DaemonMode.HotCold));

        ex.Message.ShouldContain("Solo");
        ex.Message.ShouldContain("file");
    }

    /// <summary>
    ///     marten#6319 parity: Marten's <c>MartenDaemonModeIsSolo()</c> looked for an existing coordinator by its
    ///     implementation <em>type</em>, so one registered through a factory (Wolverine's managed distribution does) was
    ///     shadowed by a second registration. Fisher has no such helper, and <c>AddAsyncDaemon</c> tests the service
    ///     type alone, so a factory-registered coordinator stays the only one and no daemon is hosted beside it.
    /// </summary>
    [Fact]
    public void the_daemon_leaves_a_factory_registered_coordinator_alone()
    {
        var services = new ServiceCollection();
        Func<IServiceProvider, IProjectionCoordinator> factory = _ => throw new InvalidOperationException("not resolved");
        services.AddSingleton(factory);

        var fisher = services.AddFisher(_database.ConnectionString);
        var hostedBefore = services.Count(x => x.ServiceType == typeof(IHostedService));

        fisher.AddAsyncDaemon();

        services.Where(x => x.ServiceType == typeof(IProjectionCoordinator)).ShouldHaveSingleItem()
            .ImplementationFactory.ShouldBeSameAs(factory);
        services.Count(x => x.ServiceType == typeof(IHostedService)).ShouldBe(hostedBefore);
    }

    [Fact]
    public void a_disabled_daemon_registers_no_hosted_service()
    {
        using var provider = ProviderFor(x => x.AddAsyncDaemon(DaemonMode.Disabled));

        provider.GetServices<IHostedService>().ShouldBeEmpty();
    }

    [Fact]
    public void an_externally_managed_daemon_registers_no_hosted_service()
    {
        using var provider = ProviderFor(x => x.AddAsyncDaemon(DaemonMode.ExternallyManaged));

        provider.GetServices<IHostedService>().ShouldBeEmpty();
    }

    // ---- what the hosted services actually do ----

    [Fact]
    public async Task applying_changes_on_startup_creates_the_schema()
    {
        using var provider = ProviderFor(x => x.ApplyAllDatabaseChangesOnStartup());

        var hosted = provider.GetServices<IHostedService>().ShouldHaveSingleItem();
        await hosted.StartAsync(TestContext.Current.CancellationToken);

        // The event tables exist without anything having been written.
        await using var session = provider.GetRequiredService<DocumentStore>().LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(Guid.NewGuid(),
            TestContext.Current.CancellationToken);

        state.ShouldBeNull();
    }

    /// <summary>
    ///     <see cref="AutoCreate.None" /> wins over the opt-in: the hosted service starts and does
    ///     nothing, rather than the registration being the thing that quietly overrides schema policy.
    /// </summary>
    [Fact]
    public async Task auto_create_none_is_honoured_on_startup()
    {
        using var provider = ProviderFor(
            x => x.ApplyAllDatabaseChangesOnStartup(),
            o => o.AutoCreateSchemaObjects = AutoCreate.None);

        var hosted = provider.GetServices<IHostedService>().ShouldHaveSingleItem();
        await hosted.StartAsync(TestContext.Current.CancellationToken);

        // Nothing was created, so reading fails rather than returning an empty answer — and since
        // fisher#333 it fails naming the call to make, rather than as SQLite's "no such table".
        await using var session = provider.GetRequiredService<DocumentStore>().LightweightSession();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await session.Events.FetchStreamStateAsync(Guid.NewGuid(),
                TestContext.Current.CancellationToken));

        ex.Message.ShouldContain("AutoCreate.None");
    }

    /// <summary>
    ///     The end-to-end shape an application actually uses: register, start the host's services, write
    ///     through a scoped session, and let the hosted daemon project it.
    /// </summary>
    [Fact]
    public async Task a_registered_store_projects_through_the_hosted_daemon()
    {
        using var provider = ProviderFor(
            x => x.ApplyAllDatabaseChangesOnStartup().AddAsyncDaemon(),
            o => o.Projections.Snapshot<RegisteredQuest>(SnapshotLifecycle.Async));

        var hosted = provider.GetServices<IHostedService>().ToArray();
        hosted.Length.ShouldBe(2);

        foreach (var service in hosted)
        {
            await service.StartAsync(TestContext.Current.CancellationToken);
        }

        var streamId = Guid.NewGuid();

        using (var scope = provider.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Events.StartStream<RegisteredQuest>(streamId, new QuestBegun("Find the ring"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var store = provider.GetRequiredService<DocumentStore>();
        await store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);

        await using var query = store.LightweightSession();
        var quest = await query.LoadAsync<RegisteredQuest>(streamId, TestContext.Current.CancellationToken);

        quest.ShouldNotBeNull();
        quest.Name.ShouldBe("Find the ring");

        foreach (var service in hosted)
        {
            await service.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private sealed class CountingSessionFactory : ISessionFactory
    {
        private readonly DocumentStore _store;

        public CountingSessionFactory(DocumentStore store) => _store = store;

        public IDocumentSession OpenSession() => _store.LightweightSession();

        public IQuerySession QuerySession() => _store.LightweightSession();
    }
}

public record QuestBegun(string Name);

public class RegisteredQuest
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;

    public static RegisteredQuest Create(QuestBegun e) => new() { Name = e.Name };
}
