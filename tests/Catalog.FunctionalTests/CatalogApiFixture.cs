#nullable enable annotations
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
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
    private readonly string _dataDirectory = $"/catalog-fixture-{Guid.NewGuid():N}";
    private readonly HashSet<string> _templateProbes = [];
    private readonly SemaphoreSlim _storageCheck = new(1, 1);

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
            .WithImageTag("0.8.7-pg15")
            .WithEnvironment("PGDATA", _dataDirectory);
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
            var containerId = healthy.Snapshot.Properties
                .Where(p => p.Name == "container.id")
                .Select(p => p.Value?.ToString())
                .SingleOrDefault()
                ?? throw new InvalidOperationException("The orchestrator did not report the running container ID.");
            await EnsureDisposableImageVolumeAsync(containerId, timeout.Token);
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

    internal async Task EnsureEmptyStorageAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await _storageCheck.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new Npgsql.NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using (var storageCommand = connection.CreateCommand())
            {
                storageCommand.CommandText = """
                    SELECT current_setting('data_directory'), pg_read_file('/proc/self/mountinfo', 0, 1048576),
                      NOT EXISTS (SELECT 1 FROM pg_ls_dir('/var/lib/postgresql/data'))
                    """;
                await using var reader = await storageCommand.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1) ||
                    reader.IsDBNull(2) || !reader.GetBoolean(2))
                {
                    throw new InvalidOperationException("The PostgreSQL data directory or its empty image volume could not be verified.");
                }
                EnsureWritableLayerDataDirectory(_dataDirectory, reader.GetString(0), reader.GetString(1));
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT current_database() = 'postgres' AND count(*) = 3 AND
                      count(*) FILTER (WHERE
                        (datname = 'postgres' AND NOT datistemplate AND datallowconn) OR
                        (datname = 'template0' AND datistemplate AND NOT datallowconn) OR
                        (datname = 'template1' AND datistemplate AND datallowconn)) = 3
                    FROM pg_database
                    WHERE datname::text <> ALL(@fixture_probes)
                    """;
                command.Parameters.AddWithValue("fixture_probes", _templateProbes.ToArray());
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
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

            await EnsureNoUserRelationsAsync(templateConnection, "template1", cancellationToken);
            await EnsureNoUserRelationsAsync(connection, "postgres", cancellationToken);

            var probeName = $"catalog_fixture_probe_{Guid.NewGuid():N}";
            await using (var cloneCommand = connection.CreateCommand())
            {
                cloneCommand.CommandText = $"""CREATE DATABASE "{probeName}" WITH TEMPLATE template0""";
                await cloneCommand.ExecuteNonQueryAsync(cancellationToken);
            }
            _templateProbes.Add(probeName);

            var probeConnectionString = new Npgsql.NpgsqlConnectionStringBuilder(connectionString)
            {
                Database = probeName,
                Pooling = false
            }.ConnectionString;
            await using var probeConnection = new Npgsql.NpgsqlConnection(probeConnectionString);
            await probeConnection.OpenAsync(cancellationToken);
            await EnsureNoUserRelationsAsync(probeConnection, "template0", cancellationToken);
        }
        finally
        {
            _storageCheck.Release();
        }
    }

    private static async Task EnsureDisposableImageVolumeAsync(string containerId, CancellationToken cancellationToken)
    {
        if (containerId.Length is < 12 or > 64 || containerId.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new InvalidOperationException("The orchestrator reported an invalid container ID.");
        }

        var configuredRuntime = Environment.GetEnvironmentVariable("ASPIRE_CONTAINER_RUNTIME")
            ?? Environment.GetEnvironmentVariable("DOTNET_ASPIRE_CONTAINER_RUNTIME");
        var runtimes = configuredRuntime?.ToLowerInvariant() switch
        {
            null or "" => new[] { "docker", "podman" },
            "docker" => ["docker"],
            "podman" => ["podman"],
            _ => throw new InvalidOperationException("Catalog tests can verify image volumes only with Docker or Podman.")
        };
        var errors = new List<string>();
        foreach (var runtime in runtimes)
        {
            var mounts = await RunContainerRuntimeAsync(runtime, cancellationToken,
                "container", "inspect", "--format", "{{json .Mounts}}", containerId);
            if (mounts.ExitCode != 0)
            {
                errors.Add($"{runtime}: {mounts.Error.Trim()}");
                continue;
            }

            var volumeName = GetOnlyImageVolume(mounts.Output);
            var volume = await RunContainerRuntimeAsync(runtime, cancellationToken, "volume", "inspect", "--format",
                runtime == "docker" ? "{{json .Labels}}" : "{{json .Anonymous}}", volumeName);
            if (volume.ExitCode != 0)
            {
                throw new InvalidOperationException($"Could not inspect the image volume with {runtime}: {volume.Error.Trim()}");
            }
            EnsureAnonymousVolume(runtime, volume.Output);

            var attachments = await RunContainerRuntimeAsync(runtime, cancellationToken,
                "ps", "--all", "--no-trunc", "--filter", $"volume={volumeName}", "--format", "{{.ID}}");
            if (attachments.ExitCode != 0)
            {
                throw new InvalidOperationException($"Could not inspect image volume attachments with {runtime}: {attachments.Error.Trim()}");
            }
            EnsureExclusiveVolumeUse(containerId, attachments.Output);
            return;
        }

        throw new InvalidOperationException($"Could not inspect the Catalog test container: {string.Join("; ", errors)}");
    }

    internal static string GetOnlyImageVolume(string mountsJson)
    {
        using var document = JsonDocument.Parse(mountsJson);
        var mounts = document.RootElement;
        if (mounts.ValueKind != JsonValueKind.Array || mounts.GetArrayLength() != 1)
        {
            throw new InvalidOperationException("Catalog tests require only the image's disposable default volume.");
        }

        var mount = mounts[0];
        static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var name = ReadString(mount, "Name");
        if (ReadString(mount, "Type") != "volume" || ReadString(mount, "Driver") != "local" ||
            ReadString(mount, "Destination") != "/var/lib/postgresql/data" ||
            name is null || name.Length != 64 || name.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new InvalidOperationException("The image's default volume is not verifiably disposable.");
        }
        return name;
    }

    internal static void EnsureAnonymousVolume(string runtime, string inspection)
    {
        using var document = JsonDocument.Parse(inspection);
        var volume = document.RootElement;
        if (runtime == "docker" && volume.ValueKind == JsonValueKind.Object &&
            volume.TryGetProperty("com.docker.volume.anonymous", out _))
        {
            return;
        }
        if (runtime == "podman" && volume.ValueKind == JsonValueKind.True)
        {
            return;
        }
        throw new InvalidOperationException("The image's default volume is not anonymous.");
    }

    internal static void EnsureExclusiveVolumeUse(string containerId, string attachments)
    {
        var containerIds = attachments.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (containerIds.Length != 1 || containerIds[0].Length != 64 ||
            !containerIds[0].StartsWith(containerId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The image's default volume is not exclusive to the fixture container.");
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunContainerRuntimeAsync(
        string runtime, CancellationToken cancellationToken, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(runtime)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return (-1, "", "The container runtime did not start.");
            }
        }
        catch (Win32Exception exception)
        {
            return (-1, "", exception.Message);
        }

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
            throw;
        }
        return (process.ExitCode, await output, await error);
    }

    internal static void EnsureWritableLayerDataDirectory(string expectedDirectory, string actualDirectory, string mountInfo)
    {
        if (!string.Equals(expectedDirectory, actualDirectory, StringComparison.Ordinal) ||
            System.Text.Encoding.UTF8.GetByteCount(mountInfo) >= 1048576 ||
            !mountInfo.EndsWith('\n'))
        {
            throw new InvalidOperationException("The PostgreSQL data directory or its effective storage could not be verified.");
        }

        var rootFound = false;
        foreach (var line in mountInfo.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var separator = Array.IndexOf(fields, "-");
            if (fields.Length < 10 || separator < 6 || separator + 3 >= fields.Length)
            {
                throw new InvalidOperationException("The PostgreSQL container's effective mounts could not be verified.");
            }

            var mountPoint = fields[4];
            if (mountPoint == "/")
            {
                if (rootFound || fields[3] != "/" || fields[separator + 1] is not ("overlay" or "fuse.fuse-overlayfs"))
                {
                    throw new InvalidOperationException("Catalog tests require a disposable container writable layer.");
                }
                rootFound = true;
            }
            else if (mountPoint == actualDirectory ||
                     actualDirectory.StartsWith(mountPoint + "/", StringComparison.Ordinal) ||
                     mountPoint.StartsWith(actualDirectory + "/", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Catalog tests do not allow mounted PostgreSQL data storage.");
            }
        }

        if (!rootFound)
        {
            throw new InvalidOperationException("The PostgreSQL container's writable layer could not be verified.");
        }
    }

    private static async Task EnsureNoUserRelationsAsync(Npgsql.NpgsqlConnection connection, string database, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_toast%'
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) != 0)
        {
            throw new InvalidOperationException($"Expected fresh PostgreSQL storage; refusing to run against user relations in '{database}'.");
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
