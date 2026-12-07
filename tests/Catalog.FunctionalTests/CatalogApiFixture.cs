using System.Reflection;
using System.Threading;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace eShop.Catalog.FunctionalTests;

public sealed class CatalogApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly IHost _app;

    public IResourceBuilder<PostgresServerResource> Postgres { get; private set; }
    private string _postgresConnectionString;

    public CatalogApiFixture()
    {
        var options = new DistributedApplicationOptions { AssemblyName = typeof(CatalogApiFixture).Assembly.FullName, DisableDashboard = true };
        var appBuilder = DistributedApplication.CreateBuilder(options);
        Postgres = appBuilder.AddPostgres("CatalogDB")
            .WithImage("pgvector/pgvector")
            .WithImageTag("0.8.7-pg15");
        _app = appBuilder.Build();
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

    public static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The container image reference reported by the orchestrator (requested reference, not a digest).</summary>
    public string ResolvedImage { get; private set; }

    public string ContainerId { get; private set; }

    public string PostgresConnectionString => _postgresConnectionString;

    public async ValueTask InitializeAsync()
    {
        // Before anything starts: the resource must get a new container with no mounted storage.
        EnsureThrowawayResource(Postgres.Resource);

        await _app.StartAsync();
        var healthy = await WaitForHealthyAsync(_app, Postgres.Resource.Name, StartupTimeout);
        ResolvedImage = GetSnapshotProperty(healthy, "container.image");
        ContainerId = GetSnapshotProperty(healthy, "container.id");
        _postgresConnectionString = await Postgres.Resource.GetConnectionStringAsync();

        // Runs before the application migrates or seeds, so retained data is never written to.
        await EnsureEmptyStorageAsync(_postgresConnectionString);
    }

    public static void EnsureThrowawayResource(ContainerResource resource)
    {
        if (resource.Annotations.OfType<ContainerMountAnnotation>().Any())
        {
            throw new InvalidOperationException($"The test resource '{resource.Name}' must not declare a mount.");
        }

        if (resource.Annotations.OfType<ContainerLifetimeAnnotation>().Any(a => a.Lifetime != ContainerLifetime.Session))
        {
            throw new InvalidOperationException($"The test resource '{resource.Name}' must use a session (non-persistent) container lifetime.");
        }
    }

    // Fails promptly if the resource cannot start, and never waits longer than the timeout.
    public static async Task<ResourceEvent> WaitForHealthyAsync(IHost app, string resourceName, TimeSpan timeout)
    {
        var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            return await notifications.WaitForResourceHealthyAsync(resourceName, WaitBehavior.StopOnResourceUnavailable, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Resource '{resourceName}' did not become healthy within {timeout}.");
        }
    }

    // Fails closed if the server holds any user database or any user relation in the default database.
    public static async Task EnsureEmptyStorageAsync(string connectionString)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT count(*) FROM pg_database WHERE NOT datistemplate AND datname <> 'postgres'),
              (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_toast%')
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        var databases = reader.GetInt64(0);
        var relations = reader.GetInt64(1);
        if (databases != 0 || relations != 0)
        {
            throw new InvalidOperationException(
                $"Expected fresh PostgreSQL storage but found {databases} user database(s) and {relations} user relation(s); refusing to run without touching them.");
        }
    }

    private static string GetSnapshotProperty(ResourceEvent resourceEvent, string name) =>
        resourceEvent.Snapshot.Properties.FirstOrDefault(p => p.Name == name)?.Value?.ToString();
}
