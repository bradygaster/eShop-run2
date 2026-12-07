#nullable enable annotations
using System.Reflection;
using System.Threading;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using eShop.Catalog.API.Model;
using eShop.Catalog.API.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pgvector;

namespace eShop.Catalog.FunctionalTests;

public sealed class CatalogApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly IHost _app;

    public IResourceBuilder<PostgresServerResource> Postgres { get; private set; }
    private string _postgresConnectionString;
    public string ResolvedImage { get; private set; }
    internal string PostgresConnectionString => _postgresConnectionString;

    public CatalogApiFixture()
    {
        var options = new DistributedApplicationOptions { AssemblyName = typeof(CatalogApiFixture).Assembly.FullName, DisableDashboard = true };
        var appBuilder = DistributedApplication.CreateBuilder(options);
        Postgres = appBuilder.AddPostgres("CatalogDB")
            .WithImage("pgvector/pgvector")
            .WithImageTag("0.8.7-pg15");
        _app = appBuilder.Build();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICatalogAI>();
            services.AddSingleton<ICatalogAI, DisabledCatalogAI>();
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(config =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string>
            {
                { $"ConnectionStrings:{Postgres.Resource.Name}", _postgresConnectionString },
                });
        });
        return base.CreateHost(builder);
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _app.StopAsync();
        if (_app is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            _app.Dispose();
        }
    }

    public async ValueTask InitializeAsync()
    {
        EnsureThrowawayResource(Postgres.Resource);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await _app.StartAsync(timeout.Token);
            var healthy = await WaitForHealthyAsync(_app, Postgres.Resource.Name, timeout.Token);
            ResolvedImage = healthy.Snapshot.Properties.First(p => p.Name == "container.image").Value?.ToString()
                ?? throw new InvalidOperationException("The orchestrator did not report the running image.");
            if (!ResolvedImage.EndsWith("pgvector/pgvector:0.8.7-pg15", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected Catalog test image: {ResolvedImage}");
            }
            _postgresConnectionString = await Postgres.Resource.GetConnectionStringAsync(timeout.Token);
            await EnsureEmptyStorageAsync(_postgresConnectionString, timeout.Token);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    internal static void EnsureThrowawayResource(ContainerResource resource)
    {
        if (resource.Annotations.OfType<ContainerMountAnnotation>().Any() ||
            resource.Annotations.OfType<ContainerLifetimeAnnotation>().Any(a => a.Lifetime != ContainerLifetime.Session))
        {
            throw new InvalidOperationException("Catalog tests require session-scoped storage without mounts.");
        }
    }

    internal static async Task<ResourceEvent> WaitForHealthyAsync(IHost app, string name, CancellationToken cancellationToken)
    {
        try
        {
            return await app.Services.GetRequiredService<ResourceNotificationService>()
                .WaitForResourceHealthyAsync(name, WaitBehavior.StopOnResourceUnavailable, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Catalog test resource '{name}' did not become healthy before the deadline.");
        }
    }

    internal static async Task EnsureEmptyStorageAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT current_database() = 'postgres' AND count(*) = 3 AND
              count(*) FILTER (WHERE
                (datname = 'postgres' AND NOT datistemplate AND datallowconn) OR
                (datname = 'template0' AND datistemplate AND NOT datallowconn) OR
                (datname = 'template1' AND datistemplate AND datallowconn)) = 3
            FROM pg_database
            """;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) || !reader.GetBoolean(0))
            {
                throw new InvalidOperationException("Expected fresh PostgreSQL storage; refusing to run against unexpected databases or template configuration.");
            }
        }

        var templateConnectionString = new Npgsql.NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = "template1",
            Pooling = false
        }.ConnectionString;
        await using var templateConnection = new Npgsql.NpgsqlConnection(templateConnectionString);
        await templateConnection.OpenAsync(cancellationToken);

        foreach (var (database, databaseConnection) in new[] { ("template1", templateConnection), ("postgres", connection) })
        {
            await using var relationsCommand = databaseConnection.CreateCommand();
            relationsCommand.CommandText = """
                SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_toast%'
                """;
            await using var reader = await relationsCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) != 0)
            {
                throw new InvalidOperationException($"Expected fresh PostgreSQL storage; refusing to run against user relations in '{database}'.");
            }
        }
    }

    private sealed class DisabledCatalogAI : ICatalogAI
    {
        public bool IsEnabled => false;
        public ValueTask<Vector?> GetEmbeddingAsync(string text) => ValueTask.FromResult<Vector?>(null);
        public ValueTask<Vector?> GetEmbeddingAsync(CatalogItem item) => ValueTask.FromResult<Vector?>(null);
        public ValueTask<IReadOnlyList<Vector>?> GetEmbeddingsAsync(IEnumerable<CatalogItem> items) =>
            ValueTask.FromResult<IReadOnlyList<Vector>?>(null);
    }
}
