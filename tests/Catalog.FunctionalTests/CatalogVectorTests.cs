#nullable enable
using System.Net.Http.Json;
using System.Threading;
using System.Text.Json;
using Asp.Versioning;
using Asp.Versioning.Http;
using eShop.Catalog.API.Infrastructure;
using eShop.Catalog.API.Model;
using eShop.Catalog.API.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pgvector;

namespace eShop.Catalog.FunctionalTests;

public sealed class CatalogVectorTests : IClassFixture<CatalogApiFixture>
{
    private const int Dimensions = 384;
    private const string QueryText = "synthetic-vector-query";
    private const string NearName = "Zq Vector Probe Near";
    private const string FarName = "Zq Vector Probe Far";

    private readonly CatalogApiFixture _fixture;
    private readonly JsonSerializerOptions _jsonSerializerOptions = new(JsonSerializerDefaults.Web);

    public CatalogVectorTests(CatalogApiFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void FixtureRunsPinnedPgvectorImage()
    {
        TestContext.Current.TestOutputHelper?.WriteLine($"Catalog test PostgreSQL: image={_fixture.ResolvedImage} container={_fixture.ContainerId}");
        Assert.NotNull(_fixture.ResolvedImage);
        Assert.EndsWith("pgvector/pgvector:0.8.7-pg15", _fixture.ResolvedImage);
        Assert.False(string.IsNullOrEmpty(_fixture.ContainerId));
    }

    [Fact]
    public async Task FreshStorageCheckRejectsServerWithExistingData()
    {
        // Touching Services migrates and seeds this fixture's throwaway server, so it now holds data.
        Assert.NotNull(_fixture.Services);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CatalogApiFixture.EnsureEmptyStorageAsync(_fixture.PostgresConnectionString));
        Assert.Contains("refusing to run", ex.Message);
    }

    [Fact]
    public async Task FreshDatabaseUsesPostgres15WithPgvector087()
    {
        using var scope = _fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT current_setting('server_version_num')::int / 10000, (SELECT extversion FROM pg_extension WHERE extname = 'vector')";
            using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(15, reader.GetInt32(0));
            Assert.Equal("0.8.7", reader.GetString(1));
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    [Fact]
    public async Task CosineDistanceOperatorsWorkOnSyntheticVectors()
    {
        using var scope = _fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (@a::vector <=> @a::vector), (@a::vector <=> @b::vector)";
            command.Parameters.Add(new Npgsql.NpgsqlParameter("a", Vector(1, 0)));
            command.Parameters.Add(new Npgsql.NpgsqlParameter("b", Vector(0, 1)));
            using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0d, reader.GetDouble(0), 6);
            Assert.Equal(1d, reader.GetDouble(1), 6);
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public async Task SemanticRelevanceOrdersAndPagesByCosineDistance(double version)
    {
        var (nearId, farId) = version switch
        {
            1.0 => (20001, 20002),
            2.0 => (20003, 20004),
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, null)
        };

        using var factory = _fixture.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICatalogAI>();
                services.AddSingleton<ICatalogAI, DeterministicCatalogAI>();
            }));
        var handler = new ApiVersionHandler(new QueryStringApiVersionWriter(), new ApiVersion(version));
        using var client = factory.CreateDefaultClient(handler);

        var created = new List<int>();
        try
        {
            // The far item is created first so insertion order cannot explain the result order.
            await CreateItemAsync(client, farId, FarName);
            created.Add(farId);
            await CreateItemAsync(client, nearId, NearName);
            created.Add(nearId);

            var firstPage = await GetSemanticPageAsync(client, version, pageIndex: 0);
            var secondPage = await GetSemanticPageAsync(client, version, pageIndex: 1);
            var bothOnOnePage = await GetSemanticPageAsync(client, version, pageIndex: 0, pageSize: 5);

            Assert.Equal([nearId], firstPage.Data.Select(i => i.Id));
            Assert.Equal([farId], secondPage.Data.Select(i => i.Id));
            Assert.Equal([nearId, farId], bothOnOnePage.Data.Select(i => i.Id));
            Assert.Equal(1, firstPage.PageSize);
            Assert.Equal(1, secondPage.PageIndex);
        }
        finally
        {
            // Only rows this test created are deleted; CancellationToken.None keeps cleanup from being skipped.
            foreach (var id in created)
            {
                var response = await client.DeleteAsync($"/api/catalog/items/{id}", CancellationToken.None);
                response.EnsureSuccessStatusCode();
            }
        }
    }

    private static async Task CreateItemAsync(HttpClient client, int id, string name)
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
        var response = await client.PostAsJsonAsync("/api/catalog/items", item, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task<PaginatedItems<CatalogItem>> GetSemanticPageAsync(HttpClient client, double version, int pageIndex, int pageSize = 1)
    {
        var url = version == 1.0
            ? $"/api/catalog/items/withsemanticrelevance/{QueryText}?PageSize={pageSize}&PageIndex={pageIndex}"
            : $"/api/catalog/items/withsemanticrelevance?text={QueryText}&PageSize={pageSize}&PageIndex={pageIndex}";
        var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return JsonSerializer.Deserialize<PaginatedItems<CatalogItem>>(body, _jsonSerializerOptions)!;
    }

    private static Vector Vector(float x, float y)
    {
        var values = new float[Dimensions];
        values[0] = x;
        values[1] = y;
        return new Vector(values);
    }

    private sealed class DeterministicCatalogAI : ICatalogAI
    {
        public bool IsEnabled => true;

        public ValueTask<Vector?> GetEmbeddingAsync(string text) =>
            ValueTask.FromResult<Vector?>(text == QueryText ? Vector(1, 0) : null);

        public ValueTask<Vector?> GetEmbeddingAsync(CatalogItem item) =>
            ValueTask.FromResult<Vector?>(item.Name switch
            {
                NearName => Vector(1, 0.1f),
                FarName => Vector(1, 1),
                _ => null
            });

        public ValueTask<IReadOnlyList<Vector>?> GetEmbeddingsAsync(IEnumerable<CatalogItem> items) =>
            ValueTask.FromResult<IReadOnlyList<Vector>?>(null);
    }
}
