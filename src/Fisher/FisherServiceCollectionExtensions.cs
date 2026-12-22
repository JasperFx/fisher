using System.Diagnostics.CodeAnalysis;
using Fisher.Internal;
using Fisher.Projections;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fisher;

/// <summary>
///     <c>AddFisher(...)</c> — registering a Fisher store and its sessions with an
///     <see cref="IServiceCollection" /> (fisher#20).
/// </summary>
/// <remarks>
///     <para>
///         Mirrors <c>AddMarten</c> and <c>AddPolecat</c>: the store is a singleton, sessions are
///         scoped so a session's lifetime matches a request, and the configuration expression returned
///         carries the opt-ins — schema application on startup, and the async daemon.
///     </para>
///     <para>
///         <c>AddFisherStore&lt;T&gt;</c> registers a second, independently configured store —
///         see it for why several stores are a <em>better</em> fit on SQLite than on either sibling.
///     </para>
/// </remarks>
public static class FisherServiceCollectionExtensions
{
    /// <summary>
    ///     Register a Fisher store against a SQLite connection string.
    /// </summary>
    public static FisherConfigurationExpression AddFisher(this IServiceCollection services,
        string connectionString)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);

        return services.AddFisher(options => options.ConnectionString = connectionString);
    }

    /// <summary>
    ///     Register a Fisher store, configuring its <see cref="StoreOptions" />.
    /// </summary>
    public static FisherConfigurationExpression AddFisher(this IServiceCollection services,
        Action<StoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddFisher(_ =>
        {
            var options = new StoreOptions();
            configure(options);
            return options;
        });
    }

    /// <summary>
    ///     Register a Fisher store whose options are built from the container — for a connection string
    ///     out of <c>IConfiguration</c>, or anything else that needs a resolved service.
    /// </summary>
    public static FisherConfigurationExpression AddFisher(this IServiceCollection services,
        Func<IServiceProvider, StoreOptions> optionSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionSource);

        services.AddSingleton(sp => Configured(sp, optionSource(sp), forStore: null));

        services.AddSingleton(sp => new DocumentStore(sp.GetRequiredService<StoreOptions>()));

        // Both the concrete type and the interface resolve to the one singleton. The interface is what
        // application code should depend on (fisher#45); the concrete registration stays so that code
        // written before it — and every test in this repo — keeps resolving.
        services.AddSingleton<IDocumentStore>(sp => sp.GetRequiredService<DocumentStore>());

        // The bridge monitoring tools discover a store through — CritterWatch and Wolverine both read
        // GetServices<IEventStore>(). Without it a registered Fisher store is invisible to them even
        // though DocumentStore implements the interface, because it does so explicitly.
        services.AddSingleton<JasperFx.Events.IEventStore>(
            sp => sp.GetRequiredService<DocumentStore>());

        // fisher#303 — the DOCUMENT half of that same bridge, and it was missing entirely. Both are
        // implemented explicitly like IEventStore, so neither reached the container: a store-agnostic
        // consumer resolving IDocumentStoreDiagnostics from a Fisher host got nothing.
        //
        // The failure is silent in the direction that hurts. Those interfaces document a graceful
        // no-op pattern — a consumer that cannot resolve one carries on without it — so "not
        // registered" renders as **the store has no documents**, not as "this store does not answer
        // that". Same shape as fisher#120, where an unfilled slot on EventStoreUsage read as an empty
        // store rather than an unanswered question, and it is why the CritterWatch document explorer
        // could not browse a Fisher-backed service at all.
        //
        // Nothing local caught it because document_diagnostics reaches the implementation by casting
        // the store directly — every assertion about the BEHAVIOUR passed while the only route a
        // consumer actually takes returned nothing.
        services.AddSingleton<JasperFx.Events.IDocumentStoreUsageSource>(
            sp => sp.GetRequiredService<DocumentStore>());
        services.AddSingleton<JasperFx.Documents.IDocumentStoreDiagnostics>(
            sp => sp.GetRequiredService<DocumentStore>());
        // fisher#364 / jasperfx#870 §6 — the write-side sibling, registered beside the reader because
        // a console resolves the two separately: a host may browse without editing, and a writer that
        // was implemented but never registered is fisher#303 over again.
        services.AddSingleton<JasperFx.Documents.IDocumentStoreDiagnosticsWriter>(
            sp => sp.GetRequiredService<DocumentStore>());

        // fisher#251 — the store-derived rung of the Event Model (jasperfx#825): one View slice per
        // registered projection, read straight out of this store's own registry. Bobcat declares
        // slices and Wolverine derives Command and Automation slices from its chains; nobody derived
        // from the STORE, so a View slice — event → projection → read model — reached a canvas only
        // when a human had written one down. The store knows it exactly.
        //
        // The resolver overload is the whole reason this is a store's job rather than the library's:
        // a store registers itself under its own interface, and AddFisher is the only place that
        // knows which. Fisher's DocumentStore implements IEventStore EXPLICITLY (fisher#45), so the
        // cast is what reaches it — IDocumentStore does not carry the member.
        //
        // ⚠️ THE MODEL NAME IS READ FROM StoreOptions.EventModelName, LAZILY, and both halves of
        // that matter (fisher#276). Discovery groups descriptors by model name before merging slices,
        // so a host that calls AddEventModel("Stoat", …) while this source says "EventModel"
        // assembles TWO models rather than one richer one (fisher#271). 1.8.0 answered that with an
        // optional parameter here, which broke binary compatibility and captured the name at
        // registration time; reading it inside TryCreateAsync instead means AddEventModel may run
        // either side of AddFisher.
        services.AddEventModelSource(new Events.EventModeling.FisherProjectionEventModelSource(
            sp => sp.GetRequiredService<DocumentStore>()));

        // fisher#172 — the two halves of the command-line seam, and they are genuinely two: the
        // "resources" commands and AddResourceSetupOnStartup() go through ISystemPart, while Weasel's
        // db-apply / db-assert / db-patch / db-dump resolve IDatabaseSource. Registering only one
        // leaves the other family reporting an application with no databases in it. Marten satisfies
        // both because its ITenancy IS an IDatabaseSource; Fisher's is adapted — see
        // FisherDatabaseSource for why widening the public interface was the wrong trade.
        //
        // Both take a factory rather than the resolved store, because the IConfigureFisher chain has
        // to run before the tenancy means anything and that happens on first store resolution.
        services.AddSingleton<JasperFx.CommandLine.Descriptions.ISystemPart>(sp
            => new FisherSystemPart(sp.GetRequiredService<IDocumentStore>));
        services.AddSingleton<Weasel.Core.Migrations.IDatabaseSource>(sp
            => new Storage.FisherDatabaseSource(sp.GetRequiredService<IDocumentStore>));

        // TryAdd so an application that registers its own factory — to scope sessions to a tenant read
        // off the request, say — keeps it whichever side of AddFisher the registration lands.
        services.TryAddSingleton<ISessionFactory>(
            sp => new DefaultSessionFactory(sp.GetRequiredService<IDocumentStore>()));

        services.AddScoped(sp => sp.GetRequiredService<ISessionFactory>().OpenSession());
        services.AddScoped(sp => sp.GetRequiredService<ISessionFactory>().QuerySession());

        return new FisherConfigurationExpression(services);
    }

    /// <summary>
    ///     Register a second, independently configured store, resolved through the marker interface
    ///     <typeparamref name="T" /> (fisher#46).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Several stores are a better fit here than on either sibling.</b> On PostgreSQL or SQL
    ///         Server a second store usually means a second schema in one database, and the isolation is
    ///         the server's. On SQLite a second store can simply be a second <em>file</em> — genuinely
    ///         isolated, separately backed up, separately deletable, <b>and with its own write lock</b>.
    ///         That last point is not a small one: one writer per file is SQLite's central constraint,
    ///         so splitting a workload across two files is the primary way to get two concurrent
    ///         writers, and this is the ergonomic front door to it.
    ///     </para>
    ///     <para>
    ///         Both shapes already worked at the storage layer — two logical stores in one file are
    ///         isolated by the table prefix <c>FisherTableNaming</c> folds the schema name into. What
    ///         was missing was the registration surface.
    ///     </para>
    ///     <para>
    ///         <b>A secondary store's sessions are reached through the store</b>
    ///         (<c>services.GetRequiredService&lt;IOtherStore&gt;().LightweightSession()</c>) rather
    ///         than injected. <c>IDocumentSession</c> cannot be registered scoped for two stores at
    ///         once, and Polecat answers this the same way. Inventing keyed registrations would give
    ///         Fisher a shape neither sibling has, for a case where a property access already reads
    ///         perfectly well.
    ///     </para>
    ///     <para>
    ///         <see cref="StoreOptions.StoreName" /> defaults to the marker's name, so the two stores
    ///         are distinguishable in a monitoring tool and in a trace without anything being said.
    ///     </para>
    /// </remarks>
    public static FisherStoreConfigurationExpression<T> AddFisherStore<T>(this IServiceCollection services,
        Action<StoreOptions> configure) where T : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddFisherStore<T>(_ =>
        {
            var options = new StoreOptions { StoreName = typeof(T).Name };
            configure(options);
            return options;
        });
    }

    /// <inheritdoc cref="AddFisherStore{T}(IServiceCollection,Action{StoreOptions})" />
    public static FisherStoreConfigurationExpression<T> AddFisherStore<T>(this IServiceCollection services,
        Func<IServiceProvider, StoreOptions> optionSource)
        where T : class, IDocumentStore
        => services.AddFisherStore<T>(optionSource, options => SecondaryStoreProxy.For<T>(new DocumentStore(options)));

    /// <summary>
    ///     Register a second store as a class the application declares, rather than as a proxy over a
    ///     marker interface — which is what a Native AOT image needs (fisher#430).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>public sealed class ArchiveStore(StoreOptions options) : DocumentStore(options), IArchiveStore;</c>
    ///         is the whole of the class: <see cref="DocumentStore" /> already implements every member the
    ///         marker inherits. The one-argument overload builds the marker as a <c>DispatchProxy</c>,
    ///         which emits a type at runtime and so cannot exist in a native image.
    ///     </para>
    ///     <para>
    ///         Everything else is the same registration, and it works the same under the JIT. A declared
    ///         class is also a better tooling citizen: it <em>is</em> the store, so the monitoring and
    ///         command-line registrations have nothing to unwrap.
    ///     </para>
    /// </remarks>
    /// <typeparam name="T">The marker interface the store is resolved through.</typeparam>
    /// <typeparam name="TImplementation">
    ///     A <see cref="DocumentStore" /> subclass implementing <typeparamref name="T" />, with a public
    ///     constructor taking <see cref="StoreOptions" />.
    /// </typeparam>
    public static FisherStoreConfigurationExpression<T> AddFisherStore<T,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        this IServiceCollection services, Action<StoreOptions> configure)
        where T : class, IDocumentStore
        where TImplementation : DocumentStore, T
    {
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddFisherStore<T, TImplementation>(_ =>
        {
            var options = new StoreOptions { StoreName = typeof(T).Name };
            configure(options);
            return options;
        });
    }

    /// <inheritdoc cref="AddFisherStore{T,TImplementation}(IServiceCollection,Action{StoreOptions})" />
    public static FisherStoreConfigurationExpression<T> AddFisherStore<T,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        this IServiceCollection services, Func<IServiceProvider, StoreOptions> optionSource)
        where T : class, IDocumentStore
        where TImplementation : DocumentStore, T
        => services.AddFisherStore<T>(optionSource, options =>
        {
            SecondaryStoreProxy.AssertIsMarkerInterface<T>();

            return (T)Activator.CreateInstance(typeof(TImplementation), options)!;
        });

    // fisher#718: marks a store whose tenancy is already exposed, so a second ExposeDynamicTenantSource() call never
    // puts two entries into GetServices<IDynamicTenantSource<string>>()
    private sealed class DynamicTenantSourceRegistration<TStore> where TStore : class, IDocumentStore;

    /// <summary>
    ///     fisher#718 (marten#6196, polecat#1144): register the store's tenant source as
    ///     <c>IDynamicTenantSource&lt;string&gt;</c>, resolved lazily from the built store.
    /// </summary>
    /// <remarks>
    ///     Every <c>AddFisher</c> / <c>AddFisherStore</c> form builds its <see cref="StoreOptions" /> when the store is
    ///     first resolved, so the tenancy isn't known at registration and this is an explicit opt-in. A factory that
    ///     returned null for a store that isn't dynamic would leave that null in <c>GetServices()</c>, which its
    ///     consumers don't filter, so a store that turns out not to be dynamic is an error instead.
    /// </remarks>
    internal static void RegisterDynamicTenantSource<TStore>(IServiceCollection services)
        where TStore : class, IDocumentStore
    {
        if (services.Any(x => !x.IsKeyedService && x.ServiceType == typeof(DynamicTenantSourceRegistration<TStore>)))
        {
            return;
        }

        services.AddSingleton(new DynamicTenantSourceRegistration<TStore>());

        services.AddSingleton<JasperFx.MultiTenancy.IDynamicTenantSource<string>>(sp =>
        {
            var tenancy = sp.GetRequiredService<TStore>().Tenancy;

            return (tenancy as Storage.DynamicTenancy)?.Source as JasperFx.MultiTenancy.IDynamicTenantSource<string>
                   ?? throw new InvalidOperationException(
                       $"The {typeof(TStore).Name} store was registered with ExposeDynamicTenantSource(), but its "
                       + $"tenancy ({tenancy.GetType().Name}) is not a dynamic tenant source. Only a tenant registry "
                       + "(StoreOptions.MultiTenantedDatabasesInRegistry()) can be exposed as "
                       + "IDynamicTenantSource<string>.");
        });
    }

    private static FisherStoreConfigurationExpression<T> AddFisherStore<T>(this IServiceCollection services,
        Func<IServiceProvider, StoreOptions> optionSource, Func<StoreOptions, T> build)
        where T : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionSource);

        services.TryAddSingleton<FisherStoreRegistry>();

        services.AddSingleton(sp =>
        {
            var options = Configured(sp, optionSource(sp), typeof(T));
            var store = build(options);

            sp.GetRequiredService<FisherStoreRegistry>().Register(typeof(T), options);

            return store;
        });

        // Discoverable by monitoring tools alongside the primary store, which is the whole reason a
        // secondary store carries its own StoreName.
        services.AddSingleton<JasperFx.Events.IEventStore>(sp
            => (JasperFx.Events.IEventStore)UnwrapForTooling(sp.GetRequiredService<T>()));

        // fisher#303 — the document half, for an ancillary store too. ⚠️ UNWRAPPED, for the reason the
        // IEventStore registration above is: a DispatchProxy implements the interfaces it was asked
        // for and no others, and both of these are implemented explicitly and are not on
        // IDocumentStore — so the marker proxy is neither of them. Handing it over throws
        // InvalidCastException at registration, which is the better of the two failures and still not
        // one to rely on.
        //
        // It matters more here than on either sibling: two Fisher stores are usually two *files*, so
        // a console that could not see the ancillary one would be missing a whole database rather
        // than a schema.
        services.AddSingleton<JasperFx.Events.IDocumentStoreUsageSource>(sp
            => (JasperFx.Events.IDocumentStoreUsageSource)UnwrapForTooling(sp.GetRequiredService<T>()));
        services.AddSingleton<JasperFx.Documents.IDocumentStoreDiagnostics>(sp
            => (JasperFx.Documents.IDocumentStoreDiagnostics)UnwrapForTooling(sp.GetRequiredService<T>()));
        services.AddSingleton<JasperFx.Documents.IDocumentStoreDiagnosticsWriter>(sp
            => (JasperFx.Documents.IDocumentStoreDiagnosticsWriter)UnwrapForTooling(sp.GetRequiredService<T>()));

        // fisher#251 — an ancillary store's projections are View slices too, and it needs its own
        // source because AddFisherStore<T> can be called without AddFisher at all.
        //
        // ⚠️ UNWRAPPED, unlike the two command-line registrations below. The marker proxy is a
        // DispatchProxy and implements only the interfaces it was asked for, so it is NOT an
        // IEventStore — the same reason the IEventStore registration above reaches through it. Handing
        // the proxy over would throw at discovery time rather than silently omitting the store, which
        // is the better of the two failures but still not one to rely on.
        //
        // A Subject of its own, so a consumer can say WHICH store these slices came from. Same
        // distinction FisherSystemPart<T> draws with its own subject uri, and it matters more here
        // than on either sibling because two Fisher stores are usually two files.
        //
        // ⚠️ The MODEL NAME comes from this store's own StoreOptions.EventModelName (fisher#276). An
        // ancillary store's read models do belong on the same canvas as the primary's — which is why
        // the two sources share a NAME and differ by Subject — but that says nothing about WHICH
        // canvas, and the answer is whichever one the application named. Each store is configured
        // separately, and nothing here can check the two agree: AddFisherStore<T> can be called
        // without AddFisher at all, so there is no primary registration to read a name off.
        //
        // The source resolves through IDocumentStore rather than being handed an unwrapped store,
        // because it needs Options (which the marker proxy implements) as well as IEventStore (which
        // it does not) -- it unwraps for the latter itself.
        services.AddEventModelSource(new Events.EventModeling.FisherProjectionEventModelSource(
            sp => sp.GetRequiredService<T>(),
            new Uri($"event-model://projections/{typeof(T).Name.ToLowerInvariant()}")));

        // fisher#172 — an ancillary store contributes its own database(s) to both command-line seams,
        // under a subject uri of its own. That distinction matters more here than on either sibling:
        // two Fisher stores are usually two *files*, so collapsing them would hide one entirely from
        // `resources list` and migrate only one under `db-apply`.
        //
        // Neither registration unwraps the marker proxy, and that is correct rather than an oversight:
        // both reach the store through IDocumentStore members (Tenancy, Options), which a marker
        // interface inherits and the proxy therefore implements — unlike the tooling interfaces above,
        // which are implemented explicitly and are not on IDocumentStore at all.
        services.AddSingleton<JasperFx.CommandLine.Descriptions.ISystemPart>(sp
            => new FisherSystemPart<T>(sp.GetRequiredService<T>));
        services.AddSingleton<Weasel.Core.Migrations.IDatabaseSource>(sp
            => new Storage.FisherDatabaseSource(() => sp.GetRequiredService<T>()));

        return new FisherStoreConfigurationExpression<T>(services);
    }

    /// <summary>
    ///     Contribute configuration to the primary store's options from a lambda (fisher#70).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The lambda convenience over <see cref="IConfigureFisher" />, and the same surface both
    ///         siblings ship (<c>ConfigureMarten</c>, <c>ConfigurePolecat</c>) — so integration code that
    ///         layers its own <see cref="StoreOptions" /> contributions onto a store somebody else
    ///         registered reads alike across the three stores. That unification is what
    ///         JasperFx/wolverine#3907 asked for.
    ///     </para>
    ///     <para>
    ///         Runs after the <c>AddFisher(...)</c> lambda, in registration order, and may be called
    ///         either side of it — the contributions are resolved when the store is built, not when this
    ///         is called.
    ///     </para>
    /// </remarks>
    public static IServiceCollection ConfigureFisher(this IServiceCollection services,
        Action<StoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        return services.ConfigureFisher((_, options) => configure(options));
    }

    /// <inheritdoc cref="ConfigureFisher(IServiceCollection,Action{StoreOptions})" />
    public static IServiceCollection ConfigureFisher(this IServiceCollection services,
        Action<IServiceProvider, StoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddSingleton<IConfigureFisher>(new LambdaConfigureFisher(configure));
        return services;
    }

    /// <summary>
    ///     Contribute configuration to one secondary store's options from a lambda (fisher#70).
    /// </summary>
    /// <remarks>
    ///     The targeted form, reaching the store registered as <typeparamref name="T" /> and no other.
    ///     An untargeted <see cref="ConfigureFisher(IServiceCollection,Action{StoreOptions})" /> is about
    ///     the primary store, which is the one an application that never registers a second has.
    /// </remarks>
    public static IServiceCollection ConfigureFisher<T>(this IServiceCollection services,
        Action<StoreOptions> configure) where T : IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        return services.ConfigureFisher<T>((_, options) => configure(options));
    }

    /// <inheritdoc cref="ConfigureFisher{T}(IServiceCollection,Action{StoreOptions})" />
    public static IServiceCollection ConfigureFisher<T>(this IServiceCollection services,
        Action<IServiceProvider, StoreOptions> configure) where T : IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        // Registered against both service types, which is what makes either resolution style find it —
        // see Configured for why there are two.
        var lambda = new LambdaConfigureFisher<T>(configure);

        services.AddSingleton<IConfigureFisher>(lambda);
        services.AddSingleton<IConfigureFisher<T>>(lambda);

        return services;
    }

    /// <summary>
    ///     Register a projection that is built by the application's IoC container, so it can take
    ///     injected services (fisher#194).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>What <paramref name="lifetime" /> buys, and what it costs.</b>
    ///         <see cref="ServiceLifetime.Singleton" /> resolves the projection once and registers it
    ///         directly — the cheapest option, and correct for a projection whose dependencies are all
    ///         singletons themselves. <see cref="ServiceLifetime.Scoped" /> and
    ///         <see cref="ServiceLifetime.Transient" /> both wrap it, and the wrapper opens a fresh IoC
    ///         scope per unit of work — per <c>SaveChangesAsync</c> for an Inline projection, per daemon
    ///         page for an Async one — resolves the projection inside that scope and lets go of it
    ///         before the scope closes.
    ///     </para>
    ///     <para>
    ///         <b>That per-batch scope is the whole reason this is not just <c>AddSingleton</c>.</b> An
    ///         async projection outlives every request scope in the process; it runs from a hosted
    ///         service where there is no request at all. A projection resolved once from a scope and
    ///         held would be reaching into a disposed provider by its second batch, and one that opened
    ///         a scope and kept it would leak that scope for the life of the store. The wrapper does
    ///         neither, which is also why Transient and Scoped behave identically here.
    ///     </para>
    ///     <para>
    ///         The wrappers themselves are JasperFx's — <c>JasperFx.Events.Projections.ContainerScoped</c>,
    ///         shared with Marten — so what Fisher supplies is this registration surface and the
    ///         <see cref="IFisherRegistrable" /> dispatch that picks the right wrapper for the kind of
    ///         projection being registered.
    ///     </para>
    /// </remarks>
    /// <param name="lifecycle">Fisher's projection lifecycle — Inline, Async or Live.</param>
    /// <param name="lifetime">The IoC lifetime of the projection instance.</param>
    /// <param name="configure">Optional configuration of the projection's name, version and filtering.</param>
    /// <typeparam name="TProjection">
    ///     The projection class. Deriving from <see cref="SingleStreamProjection{TDoc,TId}" />,
    ///     <see cref="MultiStreamProjection{TDoc,TId}" /> or <see cref="EventProjection" />, or
    ///     implementing <see cref="IProjection" />, is what satisfies the constraint.
    /// </typeparam>
    public static IServiceCollection AddProjectionWithServices<TProjection>(
        this IServiceCollection services,
        ProjectionLifecycle lifecycle,
        ServiceLifetime lifetime = ServiceLifetime.Scoped,
        Action<ProjectionBase>? configure = null)
        where TProjection : class, IFisherRegistrable
    {
        ArgumentNullException.ThrowIfNull(services);

        TProjection.Register<TProjection>(services, lifecycle, lifetime, configure);
        return services;
    }

    /// <summary>
    ///     The same, against the secondary store registered as <typeparamref name="TStore" />.
    /// </summary>
    /// <inheritdoc cref="AddProjectionWithServices{TProjection}" />
    public static IServiceCollection AddProjectionWithServices<TProjection, TStore>(
        this IServiceCollection services,
        ProjectionLifecycle lifecycle,
        ServiceLifetime lifetime = ServiceLifetime.Scoped,
        Action<ProjectionBase>? configure = null)
        where TProjection : class, IFisherRegistrable
        where TStore : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(services);

        TProjection.Register<TProjection, TStore>(services, lifecycle, lifetime, configure);
        return services;
    }

    /// <summary>
    ///     Register a subscription that is built by the application's IoC container (fisher#194).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A subscription is always asynchronous, so there is no lifecycle argument — only the IoC
    ///         lifetime, which behaves exactly as it does for a projection: Singleton registers the
    ///         resolved instance, while Scoped and Transient both go through a wrapper that opens a
    ///         fresh scope per page of events and disposes it before the daemon commits the page's
    ///         progress.
    ///     </para>
    ///     <para>
    ///         This one needs a Fisher wrapper where the projection half needed none — see
    ///         <c>ScopedSubscriptionWrapper</c> for why the shared library's equivalent is unreachable.
    ///     </para>
    /// </remarks>
    public static IServiceCollection AddSubscriptionWithServices<TSubscription>(
        this IServiceCollection services,
        ServiceLifetime lifetime = ServiceLifetime.Scoped,
        Action<ISubscriptionOptions>? configure = null)
        where TSubscription : class, Subscriptions.ISubscription
    {
        ArgumentNullException.ThrowIfNull(services);

        RegisterSubscription<TSubscription>(services, lifetime,
            (s, callback) => s.ConfigureFisher(callback), configure);

        return services;
    }

    /// <summary>
    ///     The same, against the secondary store registered as <typeparamref name="TStore" />.
    /// </summary>
    /// <inheritdoc cref="AddSubscriptionWithServices{TSubscription}" />
    public static IServiceCollection AddSubscriptionWithServices<TSubscription, TStore>(
        this IServiceCollection services,
        ServiceLifetime lifetime = ServiceLifetime.Scoped,
        Action<ISubscriptionOptions>? configure = null)
        where TSubscription : class, Subscriptions.ISubscription
        where TStore : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(services);

        RegisterSubscription<TSubscription>(services, lifetime,
            (s, callback) => s.ConfigureFisher<TStore>(callback), configure);

        return services;
    }

    private static void RegisterSubscription<TSubscription>(IServiceCollection services, ServiceLifetime lifetime,
        Action<IServiceCollection, Action<IServiceProvider, StoreOptions>> configureStore,
        Action<ISubscriptionOptions>? configure)
        where TSubscription : class, Subscriptions.ISubscription
    {
        switch (lifetime)
        {
            case ServiceLifetime.Singleton:
                services.AddSingleton<TSubscription>();
                configureStore(services, (s, options) =>
                    options.Projections.Subscribe(s.GetRequiredService<TSubscription>(), configure));
                break;

            case ServiceLifetime.Scoped:
            case ServiceLifetime.Transient:
                services.AddScoped<TSubscription>();
                configureStore(services, (s, options) =>
                {
                    var wrapper = new Subscriptions.ScopedSubscriptionWrapper<TSubscription>(s);
                    configure?.Invoke(wrapper);

                    options.Projections.Subscribe(wrapper);
                });
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime,
                    "Only Singleton, Scoped and Transient are meaningful for a subscription.");
        }
    }

    /// <summary>
    ///     Apply every matching <see cref="IConfigureFisher" /> to a store's options.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         After the registration lambda, so the lambda states the store's shape and these adjust it —
    ///         and filtered by store, because a contribution registered by one library reaching every store
    ///         in the application, including ones it has never heard of, is not configuration but a
    ///         surprise.
    ///     </para>
    ///     <para>
    ///         <b>Both registration styles are swept, and the second was silently ignored</b> (fisher#70).
    ///         Fisher resolves <see cref="IConfigureFisher" /> and filters by the contribution's own
    ///         interfaces; Polecat and Marten resolve the closed <c>IConfigure*&lt;T&gt;</c> directly, so
    ///         code ported from either registers against <see cref="IConfigureFisher{T}" /> — which
    ///         <c>GetServices&lt;IConfigureFisher&gt;()</c> does not return, because the container matches
    ///         on the service type a registration named rather than on what it implements. That is a
    ///         contribution that compiles, registers, and never runs. Both are swept and deduplicated by
    ///         reference, so registering against both service types (as
    ///         <see cref="ConfigureFisher{T}(IServiceCollection,Action{StoreOptions})" /> does) still
    ///         configures once.
    ///     </para>
    /// </remarks>
    private static StoreOptions Configured(IServiceProvider services, StoreOptions options, Type? forStore)
    {
        // fisher#279 -- an ancillary store is named after its marker type whichever overload registered
        // it. AddFisherStore<T>(Action<StoreOptions>) seeds StoreName into the options it hands the
        // caller's lambda, but the Func<IServiceProvider, StoreOptions> overload takes the options back
        // fully formed and seeded nothing -- so every store registered that way stayed on the default and
        // was indistinguishable from the primary in traces, in every OpenTelemetry measurement, and (since
        // this issue) in IEventStore.Identity and Subject. Fisher tags more telemetry with StoreName than
        // either sibling, so the gap showed up in more places here.
        //
        // Before the IConfigureFisher chain, so a contribution can still override it -- the same ordering
        // the Action overload's seed already has, and the same reasoning polecat#207 records for setting
        // it ahead of IConfigurePolecat<T>.
        //
        // The default is the sentinel, so a caller who genuinely wants an ancillary store named "Main"
        // cannot have one. That is the price of having a default at all, and the case it buys -- a store
        // nobody named being distinguishable from the primary -- is overwhelmingly the common one.
        if (forStore is not null && options.StoreName == StoreOptions.DefaultStoreName)
        {
            options.StoreName = forStore.Name;
        }

        var applied = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (var configure in services.GetServices<IConfigureFisher>().Concat(TargetedAt(services, forStore)))
        {
            if (AppliesTo(configure, forStore) && applied.Add(configure))
            {
                configure.Configure(services, options);
            }
        }

        // fisher#141. After the contribution chain, not before: the host switch is the outer statement,
        // and applying it first would let a per-store instrumentation default clobber it. It only ever
        // adds, so a store that asked for extended tracking itself is unaffected either way.
        var jasperFx = services.GetService<JasperFx.JasperFxOptions>();
        options.ReadJasperFxOptions(jasperFx);
        WarnAboutApplicationAssemblyReuse(services, options, jasperFx);

        AttachDefaultLogger(services, options);

        // fisher#658: a daemon built with no logger (Wolverine-managed distribution builds every one that
        // way) logs through the host instead of into NullLogger.
        options.LogFactory ??= services.GetService<ILoggerFactory>();

        return options;
    }

    /// <summary>
    ///     Give the store a <see cref="DefaultFisherLogger" /> over the container's logging, unless
    ///     something already attached one (fisher#207).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Mirrors what <c>AddMarten</c> does, and for the same reason: without it
    ///         <c>session.Logger</c> in a hosted application would be a property whose default does
    ///         nothing, so the parity would be a compiling API rather than a working one. The check is
    ///         reference identity against the flyweight, so a store that named its own logger — through
    ///         the configuration lambda or through an <see cref="IConfigureFisher" />, both of which
    ///         have already run by here — keeps it.
    ///     </para>
    ///     <para>
    ///         <b>Attaching one does not turn logging on.</b>
    ///         <see cref="DefaultFisherLogger.Enabled" /> is <c>ILogger.IsEnabled(LogLevel.Debug)</c>,
    ///         so an application at its default levels still records nothing and still builds no
    ///         change set — what it costs over the unattached path is one <c>IsEnabled</c> call per
    ///         command, which is what Marten pays unconditionally. The genuinely free path stays
    ///         available and is what a hand-built <c>DocumentStore</c> takes.
    ///     </para>
    ///     <para>
    ///         In <see cref="Configured" /> rather than at the two <c>new DocumentStore(...)</c> sites,
    ///         for the reason fisher#141 put the JasperFx read here: it is the one funnel both the
    ///         primary and the ancillary registration paths already pass through, so an added third
    ///         path gets this without a third place to remember.
    ///     </para>
    /// </remarks>
    private static void AttachDefaultLogger(IServiceProvider services, StoreOptions options)
    {
        if (!ReferenceEquals(options.Logger(), NulloFisherLogger.Flyweight)) return;

        var logger = services.GetService<ILogger<IDocumentStore>>();

        if (logger is null) return;

        options.Logger(new DefaultFisherLogger(logger, options.LogSqlParameterValues));
    }

    /// <summary>
    ///     Surface JasperFx's application-assembly-reuse warning, which JasperFx detects and leaves to
    ///     its consumers to say out loud (fisher#142).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Logged here rather than from a startup activator, which is where the siblings put
    ///         it.</b> Polecat logs it from <c>PolecatActivator</c>, an always-registered hosted service;
    ///         all three of Fisher's are conditional (<c>ApplyAllDatabaseChangesOnStartup</c>,
    ///         <c>SeedInitialDataOnStartup</c>, <c>AddAsyncDaemon</c>), so a plain <c>AddFisher</c> has no
    ///         startup hook at all. Registering an unconditional one for a single rare warning would
    ///         change what every consumer's container holds, and <c>Configured</c> already runs exactly
    ///         once per store with the container in hand.
    ///     </para>
    ///     <para>
    ///         <b>Once per container, not once per store or once per process.</b> The condition belongs
    ///         to the host, so several Fisher stores in one container would otherwise each repeat the
    ///         same four-sentence warning. A process-wide flag would be worse than the noise it saves:
    ///         the warning exists <em>because</em> a second host started in this process, so suppressing
    ///         repeats globally would silence it for precisely the host that needs it. Keying on the
    ///         <see cref="JasperFx.JasperFxOptions" /> instance — one per container — draws the line in
    ///         the right place, and the weak table lets a finished container's entry go.
    ///     </para>
    /// </remarks>
    private static void WarnAboutApplicationAssemblyReuse(IServiceProvider services, StoreOptions options,
        JasperFx.JasperFxOptions? jasperFx)
    {
        if (options.ApplicationAssemblyReuseWarning is not { } warning || jasperFx is null) return;

        lock (WarnedContainers)
        {
            if (!WarnedContainers.TryAdd(jasperFx, WarnedContainers)) return;
        }

        services.GetService<ILoggerFactory>()?
            .CreateLogger(typeof(DocumentStore))
            .LogWarning("{Warning}", warning);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JasperFx.JasperFxOptions, object>
        WarnedContainers = new();

    [UnconditionalSuppressMessage("Trimming", "IL2055:MakeGenericType",
        Justification = "IConfigureFisher<T> is closed over a marker interface the caller supplied to "
            + "AddFisherStore<T> at registration time, so the trimmer already sees the instantiation.")]
    private static IEnumerable<IConfigureFisher> TargetedAt(IServiceProvider services, Type? forStore)
        => forStore is null
            ? []
            : services.GetServices(typeof(IConfigureFisher<>).MakeGenericType(forStore))
                .OfType<IConfigureFisher>();

    private static bool AppliesTo(IConfigureFisher configure, Type? forStore)
    {
        var targeted = configure.GetType().GetInterfaces()
            .Where(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IConfigureFisher<>))
            .Select(x => x.GetGenericArguments()[0])
            .ToArray();

        // An untargeted contribution is about the primary store, which is the one an application that
        // never registers a second has.
        return targeted.Length == 0 ? forStore is null : forStore is not null && targeted.Contains(forStore);
    }

    /// <summary>
    ///     The real store behind a marker proxy, for the interfaces the store implements explicitly.
    /// </summary>
    /// <remarks>
    ///     <see cref="DispatchProxy" /> implements the interfaces it was asked for and no others, so a
    ///     proxy over <c>IOtherStore</c> is not an <c>IEventStore</c> — the tooling surfaces are
    ///     implemented explicitly and are not on <see cref="IDocumentStore" />. Reaching through to the
    ///     wrapped store is what keeps a secondary store visible to a monitoring console.
    /// </remarks>
    private static object UnwrapForTooling(IDocumentStore store) => SecondaryStoreProxy.Unwrap(store);
}

/// <summary>
///     Which stores this container has registered, so two that would share a table space are caught
///     rather than silently sharing one (fisher#46).
/// </summary>
/// <remarks>
///     <para>
///         <b>This is the mistake multi-store registration makes easy, and it is silent.</b> Two stores
///         over one file with different <c>DatabaseSchemaName</c>s are correctly isolated — that is a
///         supported and useful shape. Two over one file with the <em>same</em> schema name share every
///         table, so each will happily read and clean the other's rows.
///     </para>
///     <para>
///         Scoped to the container rather than to the process, deliberately. Building two
///         <c>DocumentStore</c>s over one file by hand is something tests and migrations legitimately
///         do — and <c>applying_the_configuration_again_is_a_no_op</c> is exactly that. What this
///         refuses is registering two, which is never what anyone means.
///     </para>
/// </remarks>
internal sealed class FisherStoreRegistry
{
    private readonly Dictionary<string, string> _registered = new(StringComparer.Ordinal);

    internal void Register(Type marker, StoreOptions options)
    {
        var key = $"{options.ConnectionString}|{options.DatabaseSchemaName}";

        lock (_registered)
        {
            if (_registered.TryGetValue(key, out var existing))
            {
                throw new InvalidOperationException(
                    $"'{marker.Name}' and '{existing}' are registered over the same database file with the "
                    + $"same DatabaseSchemaName ('{options.DatabaseSchemaName}'), so they would share every "
                    + "table — each would read, write and clean the other's rows. Give one a different "
                    + "ConnectionString (a second file, which also gives it its own write lock) or a "
                    + "different DatabaseSchemaName (the same file, isolated by table prefix).");
            }

            _registered[key] = marker.Name;
        }
    }
}

/// <summary>
///     The opt-ins available after <c>AddFisherStore&lt;T&gt;</c> (fisher#46).
/// </summary>
/// <remarks>
///     The same three as the primary store's, each resolving <typeparamref name="T" /> rather than
///     <see cref="IDocumentStore" /> — so a secondary store applies its own schema, seeds its own data
///     and runs its own daemon, independently and with its own hosted services.
/// </remarks>
public sealed class FisherStoreConfigurationExpression<T> where T : class, IDocumentStore
{
    private readonly IServiceCollection _services;

    internal FisherStoreConfigurationExpression(IServiceCollection services) => _services = services;

    /// <summary>
    ///     The service collection <c>AddFisherStore&lt;T&gt;</c> was called against.
    /// </summary>
    /// <remarks>
    ///     Exposed so an integration package can keep registering against the same container after the
    ///     Fisher call — <c>services.AddFisher(...).IntegrateWithWolverine()</c> being the case that
    ///     asked for it. Marten's and Polecat's equivalent expressions both surface this; without it an
    ///     integration has to make the caller pass the collection a second time.
    /// </remarks>
    public IServiceCollection Services => _services;

    /// <inheritdoc cref="FisherConfigurationExpression.ExposeDynamicTenantSource" />
    public FisherStoreConfigurationExpression<T> ExposeDynamicTenantSource()
    {
        FisherServiceCollectionExtensions.RegisterDynamicTenantSource<T>(_services);
        return this;
    }

    /// <inheritdoc cref="FisherConfigurationExpression.ApplyAllDatabaseChangesOnStartup" />
    public FisherStoreConfigurationExpression<T> ApplyAllDatabaseChangesOnStartup()
    {
        FisherActivation<T>.For(_services).ApplyChanges();
        return this;
    }

    /// <inheritdoc cref="FisherConfigurationExpression.AssertDatabaseMatchesConfigurationOnStartup" />
    public FisherStoreConfigurationExpression<T> AssertDatabaseMatchesConfigurationOnStartup()
    {
        FisherActivation<T>.For(_services).AssertSchema();
        return this;
    }

    /// <inheritdoc cref="FisherConfigurationExpression.SeedInitialDataOnStartup" />
    public FisherStoreConfigurationExpression<T> SeedInitialDataOnStartup()
    {
        FisherActivation<T>.For(_services).SeedInitialData();
        return this;
    }

    /// <inheritdoc cref="FisherConfigurationExpression.AddAsyncDaemon" />
    /// <remarks>
    ///     One daemon per store, so two stores over two files project independently — which is the
    ///     shape that gets two concurrent writers out of SQLite. <see cref="DaemonMode.HotCold" /> stays
    ///     refused for each of them, for the reason fisher#20 documented: a Fisher store is a file, and
    ///     SQLite does not make one safe to share across nodes.
    /// </remarks>
    public FisherStoreConfigurationExpression<T> AddAsyncDaemon(DaemonMode mode = DaemonMode.Solo)
    {
        switch (mode)
        {
            // fisher#790 (marten#5056's twin, jasperfx#1493): a second AddAsyncDaemon for the same store is a no-op,
            // so an application that registers the daemon from two places still hosts one coordinator, not two
            // daemons over one file.
            case DaemonMode.Solo when _services.Any(x => x.ServiceType == typeof(IProjectionCoordinator<T>)):
                break;

            case DaemonMode.Solo:
                // One instance, reachable two ways — as the hosted service that runs it and as the
                // coordinator application code resolves. Registering the hosted service on its own is
                // what left the daemon unreachable (fisher#138); registering them separately would run
                // two daemons over one file, which is two writers contending for one write lock.
                _services.AddSingleton<IProjectionCoordinator<T>>(sp => new FisherDaemonHostedService<T>(
                    sp.GetRequiredService<T>(),
                    sp.GetService<ILogger<FisherDaemonHostedService>>()));
                _services.AddSingleton<IHostedService>(sp =>
                    sp.GetRequiredService<IProjectionCoordinator<T>>());
                break;

            case DaemonMode.HotCold:
                throw new NotSupportedException(
                    "Fisher has no hot-cold daemon coordination, for a secondary store as for the primary "
                    + "one. Leadership failover requires several nodes sharing one database, and a Fisher "
                    + "store is a file. Use DaemonMode.Solo, or DaemonMode.ExternallyManaged.");

            case DaemonMode.Disabled:
            case DaemonMode.ExternallyManaged:
                break;
        }

        return this;
    }

    /// <inheritdoc cref="FisherServiceCollectionExtensions.AddProjectionWithServices{TProjection,TStore}" />
    public FisherStoreConfigurationExpression<T> AddProjectionWithServices<TProjection>(ProjectionLifecycle lifecycle,
        ServiceLifetime lifetime = ServiceLifetime.Scoped, Action<ProjectionBase>? configure = null)
        where TProjection : class, IFisherRegistrable
    {
        TProjection.Register<TProjection, T>(_services, lifecycle, lifetime, configure);
        return this;
    }

    /// <inheritdoc cref="FisherServiceCollectionExtensions.AddProjectionWithServices{TProjection,TStore}" />
    public FisherStoreConfigurationExpression<T> AddProjectionWithServices<TProjection>(ProjectionLifecycle lifecycle,
        ServiceLifetime lifetime, string projectionName)
        where TProjection : class, IFisherRegistrable
        => AddProjectionWithServices<TProjection>(lifecycle, lifetime, x => x.Name = projectionName);

    /// <inheritdoc cref="FisherServiceCollectionExtensions.AddSubscriptionWithServices{TSubscription,TStore}" />
    public FisherStoreConfigurationExpression<T> AddSubscriptionWithServices<TSubscription>(
        ServiceLifetime lifetime = ServiceLifetime.Scoped, Action<ISubscriptionOptions>? configure = null)
        where TSubscription : class, Subscriptions.ISubscription
    {
        _services.AddSubscriptionWithServices<TSubscription, T>(lifetime, configure);
        return this;
    }
}

/// <summary>
///     The opt-ins available after <c>AddFisher</c>.
/// </summary>
public sealed class FisherConfigurationExpression
{
    private readonly IServiceCollection _services;

    internal FisherConfigurationExpression(IServiceCollection services) => _services = services;

    /// <summary>
    ///     The service collection <c>AddFisher</c> was called against.
    /// </summary>
    /// <remarks>
    ///     Exposed so an integration package can keep registering against the same container after the
    ///     Fisher call — <c>services.AddFisher(...).IntegrateWithWolverine()</c> being the case that
    ///     asked for it. Marten's and Polecat's equivalent expressions both surface this; without it an
    ///     integration has to make the caller pass the collection a second time.
    /// </remarks>
    public IServiceCollection Services => _services;

    /// <summary>
    ///     Expose this store's tenant registry as
    ///     <see cref="JasperFx.MultiTenancy.IDynamicTenantSource{T}">IDynamicTenantSource&lt;string&gt;</see>, which
    ///     store-agnostic tenant administration (CritterWatch's tenant handlers, JasperFx's
    ///     <c>DynamicTenantSources()</c>) resolves through <c>GetServices()</c> (fisher#718, marten#6196).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The source is the store's <see cref="Storage.MasterTableTenantSource" />, from
    ///         <see cref="StoreOptions.MultiTenantedDatabasesInRegistry(string)" />, resolved lazily from the built
    ///         store. Resolving it throws when the store's tenancy turns out not to be a registry, rather than handing
    ///         a null to consumers that don't filter one out.
    ///     </para>
    ///     <para>
    ///         An explicit call, because every <c>AddFisher</c> form builds its options when the store is first
    ///         resolved, so Fisher can't tell at registration whether the tenancy will be dynamic. Calling it twice is
    ///         harmless.
    ///     </para>
    /// </remarks>
    public FisherConfigurationExpression ExposeDynamicTenantSource()
    {
        FisherServiceCollectionExtensions.RegisterDynamicTenantSource<IDocumentStore>(_services);
        return this;
    }

    /// <summary>
    ///     Apply every configured schema change when the host starts.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Without this a consumer has to call
    ///         <see cref="DocumentStore.ApplyAllConfiguredChangesToDatabaseAsync" /> itself, which is what
    ///         every Fisher application did before fisher#20. Honours
    ///         <see cref="StoreOptions.AutoCreateSchemaObjects" />: under
    ///         <see cref="AutoCreate.None" /> the hosted service starts and does nothing, rather than
    ///         this method being the thing that quietly overrides the policy.
    ///     </para>
    ///     <para>
    ///         Document tables are still created on demand at first write, because a document type can
    ///         be stored without ever being registered — so this covers the tables the schema knows
    ///         about, not every table that will exist.
    ///     </para>
    /// </remarks>
    public FisherConfigurationExpression ApplyAllDatabaseChangesOnStartup()
    {
        FisherActivation<IDocumentStore>.For(_services).ApplyChanges();
        return this;
    }

    /// <summary>
    ///     Refuse to start the host unless every database this store spans already matches the
    ///     configured schema (fisher#172).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The counterpart to <see cref="ApplyAllDatabaseChangesOnStartup" /> for a deployment where
    ///         the schema is applied out of band — by <c>db-apply</c> in a release step, or by a DBA
    ///         running <c>Advanced.ToDatabaseScript()</c>. Marten ships the same pair, and the reason to
    ///         want the assertion is that the failure it catches is otherwise silent: a store reading a
    ///         table whose shape has drifted does not error, it answers wrongly.
    ///     </para>
    ///     <para>
    ///         <b>The two are alternatives, and asking for both is refused by name.</b> Applying changes
    ///         makes the assertion vacuous — it would verify the schema this very startup just wrote —
    ///         so a host registering both is expressing a contradiction rather than being careful, and
    ///         silently accepting it would leave somebody believing they had a guard they do not have.
    ///     </para>
    ///     <para>
    ///         <b>Deliberately not gated on <see cref="AutoCreate.None" />.</b> That setting says
    ///         "the schema is not yours to change", which is the natural companion but not a
    ///         prerequisite — and the on-demand document table path honours it separately (fisher#81).
    ///         This one only ever reads.
    ///     </para>
    /// </remarks>
    public FisherConfigurationExpression AssertDatabaseMatchesConfigurationOnStartup()
    {
        FisherActivation<IDocumentStore>.For(_services).AssertSchema();
        return this;
    }

    /// <summary>
    ///     Run <see cref="StoreOptions.InitialData" /> at startup (fisher#39).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Seeding always runs after the schema step, whichever was called first</b> (fisher#465).
    ///         All three startup opt-ins configure one <c>JasperFx.Resources.StoreActivator</c> per store,
    ///         which migrates or asserts and then seeds, in that order. Fisher 1.x registered three hosted
    ///         services that started in registration order, and refused this call before
    ///         <see cref="ApplyAllDatabaseChangesOnStartup" /> for that reason alone; the refusal is gone with
    ///         the cause.
    ///     </para>
    ///     <para>
    ///         Seeders run once per host start and are expected to be idempotent; Fisher keeps no
    ///         "already seeded" marker. See <see cref="IInitialData" />.
    ///     </para>
    /// </remarks>
    public FisherConfigurationExpression SeedInitialDataOnStartup()
    {
        FisherActivation<IDocumentStore>.For(_services).SeedInitialData();
        return this;
    }

    /// <summary>
    ///     Host the async projection daemon for the lifetime of the application.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b><see cref="DaemonMode.HotCold" /> is refused</b>, and that is a real limitation rather
    ///         than an omission. Hot-cold failover means several nodes competing for one leadership
    ///         lease through the database, and a Fisher store is a file — usually a local one, and one
    ///         that SQLite does not make safe to share over a network filesystem. Accepting the mode and
    ///         silently running Solo would give an application the opposite of the guarantee it asked
    ///         for: every node projecting at once.
    ///     </para>
    ///     <para>
    ///         <see cref="DaemonMode.Solo" /> starts the daemon here.
    ///         <see cref="DaemonMode.Disabled" /> registers nothing.
    ///         <see cref="DaemonMode.ExternallyManaged" /> also registers nothing, on the understanding that
    ///         something else is running the projections — which is exactly what that mode means.
    ///     </para>
    /// </remarks>
    public FisherConfigurationExpression AddAsyncDaemon(DaemonMode mode = DaemonMode.Solo)
    {
        switch (mode)
        {
            // fisher#790 (marten#5056's twin, jasperfx#1493): a second AddAsyncDaemon is a no-op, so an application
            // that registers the daemon from two places still hosts one coordinator, not two daemons over one file.
            case DaemonMode.Solo when _services.Any(x => x.ServiceType == typeof(IProjectionCoordinator)):
                break;

            case DaemonMode.Solo:
                // See the ancillary overload: one instance, registered as the coordinator and resolved
                // from there as the hosted service, so the daemon that runs is the daemon you reach.
                _services.AddSingleton<IProjectionCoordinator, FisherDaemonHostedService>();
                _services.AddSingleton<IHostedService>(sp =>
                    sp.GetRequiredService<IProjectionCoordinator>());
                break;

            case DaemonMode.HotCold:
                throw new NotSupportedException(
                    "Fisher has no hot-cold daemon coordination. Leadership failover requires several "
                    + "nodes sharing one database, and a SQLite store is a file — SQLite does not make "
                    + "one safe to share across nodes. Use DaemonMode.Solo, or DaemonMode.ExternallyManaged if "
                    + "something else runs the projections.");

            case DaemonMode.Disabled:
            case DaemonMode.ExternallyManaged:
                break;
        }

        return this;
    }

    /// <inheritdoc cref="FisherServiceCollectionExtensions.AddProjectionWithServices{TProjection}" />
    public FisherConfigurationExpression AddProjectionWithServices<TProjection>(ProjectionLifecycle lifecycle,
        ServiceLifetime lifetime = ServiceLifetime.Scoped, Action<ProjectionBase>? configure = null)
        where TProjection : class, IFisherRegistrable
    {
        TProjection.Register<TProjection>(_services, lifecycle, lifetime, configure);
        return this;
    }

    /// <inheritdoc cref="FisherServiceCollectionExtensions.AddProjectionWithServices{TProjection}" />
    public FisherConfigurationExpression AddProjectionWithServices<TProjection>(ProjectionLifecycle lifecycle,
        ServiceLifetime lifetime, string projectionName)
        where TProjection : class, IFisherRegistrable
        => AddProjectionWithServices<TProjection>(lifecycle, lifetime, x => x.Name = projectionName);

    /// <inheritdoc cref="FisherServiceCollectionExtensions.AddSubscriptionWithServices{TSubscription}" />
    public FisherConfigurationExpression AddSubscriptionWithServices<TSubscription>(
        ServiceLifetime lifetime = ServiceLifetime.Scoped, Action<ISubscriptionOptions>? configure = null)
        where TSubscription : class, Subscriptions.ISubscription
    {
        _services.AddSubscriptionWithServices<TSubscription>(lifetime, configure);
        return this;
    }
}

/// <summary>
///     Which of the three startup steps a store opted into, registered once per store type.
/// </summary>
/// <remarks>
///     The three opt-ins configure one activator rather than registering one hosted service each, so the
///     order is the activator's (migrate or assert, then seed) rather than the registration order.
/// </remarks>
internal sealed class FisherActivation<T> where T : class, IDocumentStore
{
    private bool _applyChanges;
    private bool _assertSchema;
    private bool _seedInitialData;

    public bool ShouldApplyChanges => _applyChanges;
    public bool ShouldAssertSchema => _assertSchema;
    public bool ShouldSeedInitialData => _seedInitialData;

    /// <summary>
    ///     This store's settings, registering them and the store's one activator on first use.
    /// </summary>
    public static FisherActivation<T> For(IServiceCollection services)
    {
        var existing = services
            .Where(x => x.ServiceType == typeof(FisherActivation<T>))
            .Select(x => x.ImplementationInstance)
            .OfType<FisherActivation<T>>()
            .FirstOrDefault();

        if (existing is not null)
        {
            return existing;
        }

        var activation = new FisherActivation<T>();
        services.AddSingleton(activation);
        services.AddSingleton<IHostedService>(sp => new FisherStoreActivator(sp.GetRequiredService<T>(),
            activation.ShouldApplyChanges, activation.ShouldAssertSchema, activation.ShouldSeedInitialData,
            sp.GetService<ILoggerFactory>()?.CreateLogger<FisherStoreActivator>()));

        return activation;
    }

    public void ApplyChanges()
    {
        // Symmetric with AssertSchema, because which of the two was called first must not decide whether
        // the contradiction is reported.
        if (_assertSchema) throw Contradiction();
        _applyChanges = true;
    }

    public void AssertSchema()
    {
        if (_applyChanges) throw Contradiction();
        _assertSchema = true;
    }

    public void SeedInitialData() => _seedInitialData = true;

    private static InvalidOperationException Contradiction() => new(
        "ApplyAllDatabaseChangesOnStartup() and AssertDatabaseMatchesConfigurationOnStartup() are "
        + "alternatives: applying the configured changes at startup makes the assertion a check on "
        + "the schema this same startup just wrote, which proves nothing. Keep the one that matches "
        + "how this deployment gets its schema.");
}

/// <summary>
///     A store's startup: apply or assert the schema, then seed (fisher#39, fisher#172, fisher#465).
/// </summary>
/// <remarks>
///     <para>
///         <b>JasperFx's <see cref="StoreActivator{TStore,TDatabase}" /></b> (jasperfx#1054), which replaced
///         Fisher's three hosted services. The store is its own single database here, as the base's remarks
///         describe: <see cref="IDocumentStore.ApplyAllConfiguredChangesToDatabaseAsync" /> already spans
///         every database, and its <c>TenantMigrationException</c> is what reports which tenants are
///         current after a partial failure. Handing the base one database per tenant would lose that.
///     </para>
///     <para>
///         <b><see cref="AutoCreate.None" /> wins over applying the changes</b>: the activator starts and
///         skips the step, rather than the registration quietly overriding the schema policy.
///     </para>
///     <para>
///         <b>Asserting is deliberately not gated on <see cref="AutoCreate.None" />.</b> That setting says the
///         schema is not Fisher's to change, and asserting changes nothing. Declining to verify because the
///         store was told not to write would turn the strictest configuration into the one with the fewest
///         guarantees. The exception propagates, which is the point of the opt-in.
///     </para>
///     <para>
///         <c>ApplicationAssemblyReuseWarning</c> is not overridden: <c>Configured</c> already logs it once
///         per container (fisher#142), whether or not any startup step was opted into.
///     </para>
/// </remarks>
internal sealed class FisherStoreActivator : StoreActivator<IDocumentStore, IDocumentStore>
{
    private readonly bool _applyChanges;
    private readonly bool _assertSchema;
    private readonly bool _seedInitialData;

    public FisherStoreActivator(IDocumentStore store, bool applyChanges, bool assertSchema, bool seedInitialData,
        ILogger? logger) : base(store, logger)
    {
        _applyChanges = applyChanges;
        _assertSchema = assertSchema;
        _seedInitialData = seedInitialData;
    }

    protected override bool ShouldApplyChangesOnStartup
        => _applyChanges && Store.Options.AutoCreateSchemaObjects != AutoCreate.None;

    protected override bool ShouldAssertDatabaseMatchesConfigurationOnStartup => _assertSchema;

    protected override IEnumerable<JasperFx.IInitialData<IDocumentStore>> InitialData
        => _seedInitialData ? Store.Options.InitialData : [];

    protected override ValueTask<IReadOnlyList<IDocumentStore>> BuildDatabasesAsync(CancellationToken token)
        => new([Store]);

    protected override Task ApplyChangesAsync(IDocumentStore database, CancellationToken token)
        => database.ApplyAllConfiguredChangesToDatabaseAsync(token);

    protected override Task AssertDatabaseMatchesConfigurationAsync(IDocumentStore database, CancellationToken token)
        => database.AssertDatabaseMatchesConfigurationAsync(token);

    protected override string DescribeDatabase(IDocumentStore database) => database.Options.StoreName;
}

/// <summary>
///     Runs the async projection daemon for the host's lifetime.
/// </summary>
/// <remarks>
///     <para>
///         <b>One daemon per database</b> — one under every tenancy but database-per-tenant, where it is
///         one per tenant file (fisher#57). A second daemon over the <em>same</em> file would mean two
///         writers contending for one write lock and two shards replaying the same range, which is why
///         this holds the instances rather than building them per call; N daemons over N files is the
///         opposite situation, and they do not contend at all.
///     </para>
///     <para>
///         <b>It is also the store's <see cref="IProjectionCoordinator" />, which is how application
///         code reaches the running daemon</b> (fisher#138). Before that it held its daemons privately
///         and implemented nothing else, so neither documented route worked — the service was not
///         registered, and the <c>GetServices&lt;IHostedService&gt;().OfType&lt;IProjectionCoordinator&gt;()</c>
///         fallback found nothing. Marten and Polecat have registered the JasperFx interface since
///         jasperfx#430, so store-agnostic code could do daemon operations against them and not
///         against Fisher. Fisher registers <em>that</em> interface rather than a Fisher-local
///         sub-interface: the siblings' local ones add no members and are historical.
///     </para>
///     <para>
///         <b>No leadership loop, deliberately.</b> Polecat and Marten close over JasperFx's
///         <c>ProjectionCoordinatorBase</c>, which exists to elect a leader across nodes; Fisher
///         refuses <see cref="DaemonMode.HotCold" /> outright, because a Fisher store is a file. What
///         is left of a coordinator here is the daemon cache and the pause/resume pair, both of which
///         this class already had in all but name.
///     </para>
///     <para>
///         <b>The WAL check runs here, and this is the point of putting it here.</b>
///         <c>BuildProjectionDaemonAsync</c> has warned about a non-WAL journal since the daemon
///         landed, but only a consumer building a daemon by hand ever saw it. Under a hosted service
///         the warning reaches the application log at startup, which is where somebody is actually
///         looking — and the misconfiguration it describes presents as a slow projection rather than
///         as an error, so being seen is the whole value. It stays a warning rather than a refusal:
///         a non-WAL store still projects correctly, just serialised against its writers.
///     </para>
///     <para>
///         <b>Every call that changes the daemons is serialized by one lock</b> (fisher#718, marten#5843,
///         jasperfx#1148). Under <c>WebApplicationFactory</c> or Alba with JasperFx's <c>RunCommand</c>, two
///         <c>IHost.StopAsync</c> calls are in flight at once, and JasperFx's <c>ProjectionCoordinatorBase</c>, which
///         serializes its own, is the class this one deliberately doesn't derive from. Start, stop, pause, resume, the
///         tenant poller's sweep and <see cref="DaemonForDatabase" />'s sweep all take it. Stop waits on it with no
///         cancellation, so a shutdown always finishes. The poller waits with its own token, so a stop that cancels it
///         while the poller is queued behind the stop doesn't deadlock. The daemon list is replaced, never mutated, so
///         the readers that don't take the lock see a consistent snapshot.
///     </para>
/// </remarks>
internal class FisherDaemonHostedService : IProjectionCoordinator, IDisposable
{
    private readonly IDocumentStore _store;
    private readonly ILogger<FisherDaemonHostedService> _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    // Copy on write, under _lifecycle; read without it
    private IProjectionDaemon[] _daemons = [];

    // Only touched under _lifecycle
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _polling;
    private Task? _poller;

    public FisherDaemonHostedService(IDocumentStore store, ILogger<FisherDaemonHostedService>? logger = null)
    {
        _store = store;
        _logger = logger ?? NullLogger<FisherDaemonHostedService>.Instance;
    }

    /// <summary>
    ///     How often to look for tenant databases that have appeared since startup (fisher#58).
    /// </summary>
    /// <remarks>
    ///     Polling rather than a notification, because the set of tenants belongs to the application and
    ///     Fisher is not told when it changes — an <c>ITenantSource</c> is asked, never pushed. A minute
    ///     is chosen so a new tenant's projections start without anyone waiting on them; a tenant's
    ///     <em>sessions</em> work immediately either way, because resolution does not go through here.
    ///     Only runs when the store's tenancy can actually gain a database.
    /// </remarks>
    public static TimeSpan TenantPollingInterval { get; set; } = TimeSpan.FromMinutes(1);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await startAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task startAsync(CancellationToken cancellationToken)
    {
        // Published so Advanced.ResetAllDataAsync can pause around a wipe (fisher#138). Set on every
        // start rather than in the constructor, because it is a claim that daemons are running, and
        // unwrapped because an ancillary store arrives here as its marker proxy.
        if (Concrete() is { } starting) starting.RunningDaemons = this;

        // Drain first, so a second StartAsync is equivalent to PauseAsync followed by StartAsync —
        // the property JasperFx's own coordinator base establishes, and the one ResumeAsync rests on.
        await StopPollingAsync().ConfigureAwait(false);

        // Ahead of the restart below, or a resume would start agents over a tenant's disposed database.
        if (_store.Tenancy is Storage.DynamicTenancy tenancy)
        {
            await tenancy.RefreshAsync(cancellationToken).ConfigureAwait(false);
            await StopDaemonsOfRevokedTenantsAsync().ConfigureAwait(false);
        }

        // Agents on daemons this instance already holds, which is what a resume after PauseAsync
        // needs: startAnyNewDaemonsAsync skips a database already in _running, so on its own it would
        // resume nothing at all.
        foreach (var daemon in _daemons)
        {
            await daemon.StartAllAsync().ConfigureAwait(false);
        }

        await startAnyNewDaemonsAsync().ConfigureAwait(false);

        if (_store.Tenancy.Cardinality != DatabaseCardinality.DynamicMultiple)
        {
            return;
        }

        _polling = new CancellationTokenSource();
        _poller = PollForNewTenantsAsync(_polling.Token);
    }

    /// <inheritdoc />
    public IProjectionDaemon DaemonForMainDatabase()
        => _daemons is { Length: > 0 } daemons
            ? daemons[0]
            : throw new InvalidOperationException(
                "No projection daemon is running. AddAsyncDaemon() registers this coordinator as a "
                + "hosted service, so its daemons exist only once the host has started — resolve it "
                + "after StartAsync rather than while the container is still being built.");

    /// <inheritdoc />
    public async ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier)
    {
        if (TryFindDaemon(databaseIdentifier, out var daemon)) return daemon;

        // A tenant database that has appeared since the last poll has no daemon yet, and the
        // interface's own contract expects an implementation to go and look. Only worth a sweep under
        // a tenancy that can gain a database; anywhere else the answer cannot change.
        if (_store.Tenancy.Cardinality == DatabaseCardinality.DynamicMultiple)
        {
            await _lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                await startAnyNewDaemonsAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycle.Release();
            }

            if (TryFindDaemon(databaseIdentifier, out daemon)) return daemon;
        }

        throw new ArgumentOutOfRangeException(nameof(databaseIdentifier),
            $"No projection daemon is running for database '{databaseIdentifier}'. Running: "
            + $"{string.Join(", ", _daemons.Select(IdentifierOf))}.");
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync()
        => new((IReadOnlyList<IProjectionDaemon>)_daemons);

    /// <summary>
    ///     Stop every agent without disposing anything, so <see cref="ResumeAsync" /> can restart them.
    /// </summary>
    /// <remarks>
    ///     The tenant poller stops too, and that is the half a caller would not think to ask for: it
    ///     builds and starts daemons of its own, so leaving it running would let a tenant appearing
    ///     mid-pause quietly begin projecting. "Paused" has to mean paused for tenants that do not
    ///     exist yet.
    /// </remarks>
    public async Task PauseAsync()
    {
        // No cancellation: a pause, like the stop that is one, always finishes
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await pauseAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task pauseAsync()
    {
        await StopPollingAsync().ConfigureAwait(false);

        foreach (var daemon in _daemons)
        {
            try
            {
                await daemon.StopAllAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException e)
            {
                // Benign during shutdown, where a second pause can fan out over daemons the first
                // already disposed. Same reading JasperFx's own coordinator base takes.
                _logger.LogDebug(e, "Fisher projection daemon was already disposed while pausing.");
            }
        }
    }

    /// <inheritdoc />
    public Task ResumeAsync() => StartAsync(CancellationToken.None);

    /// <summary>
    ///     The concrete store behind whatever this service was handed — an ancillary store arrives as
    ///     the <see cref="DispatchProxy" /> over its marker interface, which is not a
    ///     <see cref="DocumentStore" />.
    /// </summary>
    private DocumentStore? Concrete() => SecondaryStoreProxy.Unwrap(_store) as DocumentStore;

    private bool TryFindDaemon(string databaseIdentifier, out IProjectionDaemon daemon)
    {
        foreach (var candidate in _daemons)
        {
            if (string.Equals(((Events.Daemon.FisherProjectionDaemon)candidate).Database.Identifier,
                    databaseIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                daemon = candidate;
                return true;
            }
        }

        daemon = null!;
        return false;
    }

    /// <remarks>Called under <c>_lifecycle</c>. Each field is read once, into a local (fisher#718).</remarks>
    private async Task StopPollingAsync()
    {
        var polling = _polling;
        var poller = _poller;
        _polling = null;
        _poller = null;

        if (polling is not null)
        {
            await polling.CancelAsync().ConfigureAwait(false);
        }

        if (poller is not null)
        {
            try
            {
                await poller.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected: that is how the loop ends.
            }
        }

        polling?.Dispose();
    }

    /// <remarks>Called under <c>_lifecycle</c>.</remarks>
    private async Task startAnyNewDaemonsAsync()
    {
        var current = await _store.BuildProjectionDaemonsAsync(_logger).ConfigureAwait(false);

        await StopDaemonsOfRevokedTenantsAsync().ConfigureAwait(false);

        foreach (var daemon in current)
        {
            // Keyed by database, because starting a second daemon over one file is two writers
            // contending for one write lock and two shards replaying the same range. The database is
            // on the concrete daemon rather than on IProjectionDaemon, hence the cast.
            if (!_running.Add(IdentifierOf(daemon)))
            {
                daemon.Dispose();
                continue;
            }

            _daemons = [.. _daemons, daemon];
            await daemon.StartAllAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     A tenant that was suspended or removed has lost its database, so a daemon still running over it
    ///     is projecting through a disposed data source (fisher#487). The same poll that finds new tenants
    ///     retires these, and a tenant that comes back gets a new daemon.
    /// </summary>
    private async Task StopDaemonsOfRevokedTenantsAsync()
    {
        var databases = _store.Tenancy.AllDatabases().Select(x => x.Identifier)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var daemon in _daemons.Where(x => !databases.Contains(IdentifierOf(x))).ToArray())
        {
            _daemons = _daemons.Where(x => !ReferenceEquals(x, daemon)).ToArray();
            _running.Remove(IdentifierOf(daemon));

            try
            {
                await daemon.StopAllAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Its database is gone, so a failed stop is unsurprising, and it must not cost the
                // other tenants' daemons this poll.
                _logger.LogWarning(e, "Fisher could not cleanly stop the daemon of a revoked tenant.");
            }

            daemon.Dispose();
        }
    }

    private static string IdentifierOf(IProjectionDaemon daemon)
        => ((Events.Daemon.FisherProjectionDaemon)daemon).Database.Identifier;

    private async Task PollForNewTenantsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TenantPollingInterval, token).ConfigureAwait(false);

                // With the poller's own token: a stop holding the lock cancels it and then waits for this loop
                // to end, so a sweep queued behind the stop must give up rather than wait for it.
                await _lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await startAnyNewDaemonsAsync().ConfigureAwait(false);
                }
                finally
                {
                    _lifecycle.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                // A tenant whose database cannot be reached must not take down the daemons already
                // running for every other tenant. Logged and retried on the next tick.
                _logger.LogError(e, "Fisher could not start projections for a newly discovered tenant.");
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Withdrawn before the agents stop, so a wipe racing shutdown does not pause a coordinator
        // that is on its way out and then resume it.
        if (Concrete() is { } stopping) stopping.RunningDaemons = null;

        // Never cancelled, so a shutdown always finishes (fisher#718)
        await PauseAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="Storage.FisherDatabase.Dispose" />
    public void Dispose()
    {
        _polling?.Dispose();

        // Taken and cleared in one step, so nothing is disposed twice
        var daemons = Interlocked.Exchange(ref _daemons, []);
        foreach (var daemon in daemons)
        {
            daemon.Dispose();
        }

        _running.Clear();
    }
}

/// <summary>
///     The same coordinator, addressable by an ancillary store's marker interface.
/// </summary>
/// <remarks>
///     One non-generic <see cref="IProjectionCoordinator" /> can only mean one store, so a second store
///     needs a second registration to be reachable at all — which is what JasperFx's marker variant is
///     for. The primary store keeps the unmarked registration; a marker-typed store gets this and not
///     that, so resolving <see cref="IProjectionCoordinator" /> is never ambiguous about which store's
///     daemons it hands back.
/// </remarks>
internal sealed class FisherDaemonHostedService<T> : FisherDaemonHostedService, IProjectionCoordinator<T>
    where T : class
{
    public FisherDaemonHostedService(IDocumentStore store, ILogger<FisherDaemonHostedService>? logger = null)
        : base(store, logger)
    {
    }
}
