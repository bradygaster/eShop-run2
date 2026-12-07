using System.Reflection;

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

    public async ValueTask InitializeAsync()
    {
        await _app.StartAsync();
        var notifications = _app.Services.GetRequiredService<ResourceNotificationService>();
        await notifications.WaitForResourceHealthyAsync(Postgres.Resource.Name);
        _postgresConnectionString = await Postgres.Resource.GetConnectionStringAsync();
        await VerifyFreshStorageAsync();
    }

    public string ResolvedImage { get; private set; }

    // Runs before the application migrates or seeds, so retained data is never written to.
    private async Task VerifyFreshStorageAsync()
    {
        var image = Postgres.Resource.Annotations.OfType<ContainerImageAnnotation>().Last();
        ResolvedImage = $"{image.Registry}/{image.Image}:{image.Tag}".TrimStart('/');

        if (Postgres.Resource.Annotations.OfType<ContainerMountAnnotation>().Any())
        {
            throw new InvalidOperationException("The Catalog test PostgreSQL resource must not declare a mount.");
        }

        var csb = new Npgsql.NpgsqlConnectionStringBuilder(_postgresConnectionString);
        await using var connection = new Npgsql.NpgsqlConnection(csb.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pg_database WHERE NOT datistemplate AND datname <> 'postgres'";
        var userDatabases = Convert.ToInt32(await command.ExecuteScalarAsync());
        if (userDatabases != 0)
        {
            throw new InvalidOperationException(
                $"Expected fresh PostgreSQL storage for {ResolvedImage} but found {userDatabases} pre-existing database(s); refusing to run without touching them.");
        }
    }
}
