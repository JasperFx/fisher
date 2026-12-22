using Fisher.Projections.Vectors;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests.DotNet;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Vectors;

namespace JasperFx.Events.ComplianceTests.DotNet
{
    // fisher#790: the suite's embedding documents are partial so a store can give them its own document contract.
    // Fisher's vector projection writes an IVectorized<TId> document.
    public partial class ComplianceArticleEmbedding : IVectorized<string>;

    public partial class ComplianceMemoEmbedding : IVectorized<string>;
}

namespace Fisher.Tests.Compliance
{
    /// <summary>A Fisher vector projection whose map is declared by a delegate, for the shared suite's projections.</summary>
    public class ComplianceVectorProjection<TDoc>(IEmbeddingProvider provider, Action<VectorProjectionMap<string>> configure)
        : VectorProjection<TDoc, string>(provider)
        where TDoc : class, IVectorized<string>, new()
    {
        protected override void Configure(VectorProjectionMap<string> map) => configure(map);
    }

    // One type per registered projection, so each has a name of its own
    public class ComplianceArticleVectorProjection(IEmbeddingProvider provider)
        : ComplianceVectorProjection<ComplianceArticleEmbedding>(provider, ComplianceVectorMaps.Articles);

    public class ComplianceMemoVectorProjection(IEmbeddingProvider provider)
        : ComplianceVectorProjection<ComplianceMemoEmbedding>(provider, ComplianceVectorMaps.Memos);

    /// <summary>
    ///     fisher#790: Fisher's side of the shared vector projection suite (jasperfx#1475). One throwaway SQLite file per
    ///     fixture; both projections are async, because Fisher refuses an Inline vector projection (embedding is a
    ///     metered network call that Inline would put inside every SaveChangesAsync).
    /// </summary>
    public class FisherVectorProjectionFixture : VectorProjectionComplianceFixture
    {
        private readonly ComplianceEmbeddingProvider _provider = new();
        private TemporaryDatabase? _database;
        private DocumentStore? _store;
        private IProjectionDaemon? _daemon;

        private DocumentStore Store => _store ?? throw new InvalidOperationException("Not initialized");

        public override ComplianceEmbeddingProvider Embeddings => _provider;

        public override async ValueTask InitializeAsync()
        {
            _database = TemporaryDatabase.Create("vector-projection-compliance");

            _store = DocumentStore.For(options =>
            {
                options.ConnectionString = _database.ConnectionString;
                options.AutoCreateSchemaObjects = JasperFx.AutoCreate.All;
                options.Events.StreamIdentity = StreamIdentity.AsString;

                options.Schema.For<ComplianceArticleEmbedding>().VectorIndex(x => x.Embedding, 3);
                options.Schema.For<ComplianceMemoEmbedding>().VectorIndex(x => x.Embedding, 3);

                options.Projections.Add(new ComplianceArticleVectorProjection(_provider), ProjectionLifecycle.Async);
                options.Projections.Add(new ComplianceMemoVectorProjection(_provider), ProjectionLifecycle.Async);
            });

            await _store.ApplyAllConfiguredChangesToDatabaseAsync(Cancellation);
        }

        public override async ValueTask DisposeAsync()
        {
            if (_daemon != null)
            {
                await _daemon.StopAllAsync();
                _daemon.Dispose();
            }

            if (_store != null)
            {
                await _store.DisposeAsync();
            }

            _database?.Dispose();
        }

        public override async Task ProjectAsync(string streamKey, params object[] events)
        {
            await using (var session = Store.LightweightSession())
            {
                session.Events.Append(streamKey, events);
                await session.SaveChangesAsync(Cancellation);
            }

            if (_daemon == null)
            {
                _daemon = await Store.BuildProjectionDaemonAsync();
                await _daemon.StartAllAsync();
            }

            await Store.Database.WaitForNonStaleProjectionDataAsync(DaemonWait.Timeout);
        }

        public override Task<ComplianceStoredEmbedding?> LoadArticleAsync(string id)
            => loadAsync<ComplianceArticleEmbedding>(id);

        public override Task<ComplianceStoredEmbedding?> LoadMemoAsync(string id)
            => loadAsync<ComplianceMemoEmbedding>(id);

        public override async Task SeedArticleAsync(string id, string content, string contentHash)
        {
            await using var session = Store.LightweightSession();
            session.Store(new ComplianceArticleEmbedding
            {
                Id = id, Content = content, ContentHash = contentHash, Embedding = [0f, 0f, 0f]
            });
            await session.SaveChangesAsync(Cancellation);
        }

        public override object BuildProjection(Action<VectorProjectionMap<string>> configure)
            => new ComplianceVectorProjection<ComplianceArticleEmbedding>(_provider, configure);

        public override async Task ApplyDirectlyAsync(Action<VectorProjectionMap<string>> configure,
            IReadOnlyList<IEvent> events)
        {
            var projection = new ComplianceVectorProjection<ComplianceArticleEmbedding>(_provider, configure);

            await using var session = Store.LightweightSession();
            await projection.ApplyAsync(session, events, Cancellation);
            await session.SaveChangesAsync(Cancellation);
        }

        private async Task<ComplianceStoredEmbedding?> loadAsync<TDoc>(string id) where TDoc : class, IVectorized<string>
        {
            await using var session = Store.QuerySession();
            var document = await session.LoadAsync<TDoc>(id, Cancellation);
            return document == null ? null : new ComplianceStoredEmbedding(id, document.Content, document.ContentHash);
        }
    }
}
