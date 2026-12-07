#nullable enable
using System.Net.Http.Json;
using System.Threading;
using Asp.Versioning;
using Asp.Versioning.Http;
using eShop.Catalog.API.Infrastructure;
using eShop.Catalog.API.Model;
using eShop.Catalog.API.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace eShop.Catalog.FunctionalTests;

public sealed class CatalogVectorTests(CatalogApiFixture fixture) : IClassFixture<CatalogApiFixture>
{
    private const string QueryText = "synthetic-vector-query";
    private const string NearName = "Zq Vector Probe Near";
    private const string FarName = "Zq Vector Probe Far";

    [Fact]
    public async Task FreshDatabaseRunsPinnedImageAndVectorOperators()
    {
        TestContext.Current.TestOutputHelper?.WriteLine($"Orchestrator image reference (not a digest): {fixture.ResolvedImage}");
        Assert.EndsWith("pgvector/pgvector:0.8.7-pg15", fixture.ResolvedImage);
        using var scope = fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT current_setting('server_version_num')::int / 10000,
              (SELECT extversion FROM pg_extension WHERE extname = 'vector'),
              (@a::vector <=> @a::vector), (@a::vector <=> @b::vector)
            """;
        command.Parameters.Add(new Npgsql.NpgsqlParameter("a", Embedding(1, 0)));
        command.Parameters.Add(new Npgsql.NpgsqlParameter("b", Embedding(0, 1)));
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(15, reader.GetInt32(0));
        Assert.Equal("0.8.7", reader.GetString(1));
        Assert.Equal(0d, reader.GetDouble(2), 6);
        Assert.Equal(1d, reader.GetDouble(3), 6);
    }

    [Fact]
    public async Task RejectsExistingUserRelationsWithoutChangingThem()
    {
        // This fixture owns the fresh server; initialize only its application data.
        using var scope = fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var ids = await context.CatalogItems.OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(ids);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogApiFixture.EnsureEmptyStorageAsync(fixture.PostgresConnectionString, TestContext.Current.CancellationToken));
        Assert.Equal(ids, await context.CatalogItems.OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(1.0, false)]
    [InlineData(2.0, false)]
    [InlineData(1.0, true)]
    [InlineData(2.0, true)]
    public async Task SemanticRelevanceOrdersAndPagesByCosineDistance(double version, bool debug)
    {
        using var scope = fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var seedIds = await context.CatalogItems.OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(seedIds);
        Assert.All(await context.CatalogItems.ToArrayAsync(TestContext.Current.CancellationToken), item => Assert.Null(item.Embedding));
        var farId = seedIds.Max() + 1000;
        var nearId = farId + 1;
        var ai = new DeterministicCatalogAI();
        using var factory = fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging =>
            {
                logging.AddFilter(typeof(CatalogServices).FullName, debug ? LogLevel.Debug : LogLevel.Information);
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICatalogAI>();
                services.AddSingleton<ICatalogAI>(ai);
            });
        });
        using var client = factory.CreateDefaultClient(
            new ApiVersionHandler(new QueryStringApiVersionWriter(), new ApiVersion(version)));
        using var derivedScope = factory.Services.CreateScope();
        var derivedContext = derivedScope.ServiceProvider.GetRequiredService<CatalogContext>();
        Assert.Equal(debug, derivedScope.ServiceProvider.GetRequiredService<ILogger<CatalogServices>>().IsEnabled(LogLevel.Debug));
        Assert.Equal(seedIds, await derivedContext.CatalogItems.OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.All(await derivedContext.CatalogItems.ToArrayAsync(TestContext.Current.CancellationToken), item => Assert.Null(item.Embedding));
        Assert.Equal(0, ai.ItemEmbeddingCalls);
        Assert.Equal(0, ai.BulkEmbeddingCalls);

        var created = new List<int>();
        try
        {
            await CreateItemAsync(farId, FarName);
            await CreateItemAsync(nearId, NearName);
            Assert.Equal(2, ai.ItemEmbeddingCalls);
            Assert.True(nearId > farId);
            Assert.Equal([nearId, farId], await GetPageAsync(0, 2));
            Assert.Equal([nearId], await GetPageAsync(0, 1));
            Assert.Equal([farId], await GetPageAsync(1, 1));
        }
        finally
        {
            foreach (var id in created)
            {
                using var response = await client.DeleteAsync($"/api/catalog/items/{id}", CancellationToken.None);
                response.EnsureSuccessStatusCode();
            }
        }

        async Task CreateItemAsync(int id, string name)
        {
            var item = new CatalogItem(name)
            {
                Id = id,
                Description = "Synthetic vector test item",
                Price = 1m,
                CatalogTypeId = 8,
                CatalogBrandId = 13,
                AvailableStock = 1,
                RestockThreshold = 0,
                MaxStockThreshold = 10
            };
            using var response = await client.PostAsJsonAsync("/api/catalog/items", item, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            created.Add(id);
        }

        async Task<int[]> GetPageAsync(int pageIndex, int pageSize)
        {
            var route = version == 1.0
                ? $"/api/catalog/items/withsemanticrelevance/{QueryText}?"
                : $"/api/catalog/items/withsemanticrelevance?text={QueryText}&";
            using var response = await client.GetAsync($"{route}pageIndex={pageIndex}&pageSize={pageSize}", TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<PaginatedItems<CatalogItem>>(TestContext.Current.CancellationToken);
            Assert.NotNull(page);
            Assert.Equal(pageIndex, page.PageIndex);
            Assert.Equal(pageSize, page.PageSize);
            return page.Data.Select(i => i.Id).ToArray();
        }
    }

    private static Vector Embedding(float x, float y)
    {
        var values = new float[384];
        values[0] = x;
        values[1] = y;
        return new Vector(values);
    }

    private sealed class DeterministicCatalogAI : ICatalogAI
    {
        public bool IsEnabled => true;
        public int ItemEmbeddingCalls { get; private set; }
        public int BulkEmbeddingCalls { get; private set; }
        public ValueTask<Vector?> GetEmbeddingAsync(string text) =>
            ValueTask.FromResult<Vector?>(text == QueryText ? Embedding(1, 0) : null);
        public ValueTask<Vector?> GetEmbeddingAsync(CatalogItem item)
        {
            ItemEmbeddingCalls++;
            return ValueTask.FromResult<Vector?>(ForItem(item));
        }
        public ValueTask<IReadOnlyList<Vector>?> GetEmbeddingsAsync(IEnumerable<CatalogItem> items)
        {
            BulkEmbeddingCalls++;
            return ValueTask.FromResult<IReadOnlyList<Vector>?>(items.Select(ForItem).ToArray());
        }
        private static Vector ForItem(CatalogItem item) =>
            item.Name == NearName ? Embedding(1, 0.1f) : Embedding(1, 1);
    }
}
