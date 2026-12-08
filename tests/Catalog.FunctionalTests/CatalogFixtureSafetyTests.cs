using System.Threading;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace eShop.Catalog.FunctionalTests;

public sealed class CatalogFixtureSafetyTests
{
    private static IDistributedApplicationBuilder CreateBuilder() =>
        DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            AssemblyName = typeof(CatalogApiFixture).Assembly.FullName,
            DisableDashboard = true
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsRetainedStorage(bool mounted)
    {
        var postgres = CreateBuilder().AddPostgres("retained");
        if (mounted)
        {
            postgres.WithDataVolume();
        }
        else
        {
            postgres.WithLifetime(ContainerLifetime.Persistent);
        }
        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.EnsureThrowawayResource(postgres.Resource));
    }

    [Fact]
    public void AllowsAnImageVolumeOutsideTheDataDirectory()
    {
        const string dataDirectory = "/catalog-fixture-test";
        const string mounts = """
            1 0 0:1 / / rw - overlay overlay rw
            2 1 0:2 / /var/lib/postgresql/data rw - ext4 /dev/example rw

            """;
        CatalogApiFixture.EnsureWritableLayerDataDirectory(dataDirectory, dataDirectory, mounts);
    }

    [Theory]
    [InlineData("/catalog-fixture-test")]
    [InlineData("/catalog-fixture-test/base")]
    public void RejectsEffectiveMountsOverOrInsideTheDataDirectory(string mountPoint)
    {
        const string dataDirectory = "/catalog-fixture-test";
        var mounts = $"""
            1 0 0:1 / / rw - overlay overlay rw
            2 1 0:2 / {mountPoint} rw - ext4 /dev/example rw

            """;
        Assert.Throws<InvalidOperationException>(() =>
            CatalogApiFixture.EnsureWritableLayerDataDirectory(dataDirectory, dataDirectory, mounts));
    }

    [Fact]
    public void RejectsAnUnverifiedDataDirectory()
    {
        const string mounts = "1 0 0:1 / / rw - ext4 /dev/example rw\n";
        const string writableLayer = "1 0 0:1 / / rw - overlay overlay rw\n";
        Assert.Throws<InvalidOperationException>(() =>
            CatalogApiFixture.EnsureWritableLayerDataDirectory("/catalog-fixture-test", "/catalog-fixture-test", mounts));
        Assert.Throws<InvalidOperationException>(() =>
            CatalogApiFixture.EnsureWritableLayerDataDirectory("/catalog-fixture-test", "/var/lib/postgresql/data", writableLayer));
    }

    [Fact]
    public void RejectsUnexpectedOrRetainedImageVolumes()
    {
        var name = new string('a', 64);
        var mounts = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { Type = "volume", Name = name, Driver = "local", Destination = "/var/lib/postgresql/data" }
        });
        Assert.Equal(name, CatalogApiFixture.GetOnlyImageVolume(mounts));
        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.GetOnlyImageVolume("[]"));
        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.GetOnlyImageVolume(
            """[{"Type":"bind","Name":"","Driver":"local","Destination":"/var/lib/postgresql/data"}]"""));

        CatalogApiFixture.EnsureAnonymousVolume("docker", """{"com.docker.volume.anonymous":""}""");
        CatalogApiFixture.EnsureAnonymousVolume("podman", "true");
        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.EnsureAnonymousVolume("docker", "{}"));
        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.EnsureAnonymousVolume("podman", "false"));

        CatalogApiFixture.EnsureExclusiveVolumeUse(name, name + "\n");
        Assert.Throws<InvalidOperationException>(() =>
            CatalogApiFixture.EnsureExclusiveVolumeUse(name, name + "\n" + new string('b', 64)));
    }

    [Fact]
    public async Task HealthWaitIsBounded()
    {
        var builder = CreateBuilder();
        var postgres = builder.AddPostgres("pending");
        await using var app = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            CatalogApiFixture.WaitForHealthyAsync(app, postgres.Resource.Name, timeout.Token));
    }

    [Fact]
    public async Task UnavailableResourceFailsWithoutWaitingForDeadline()
    {
        var builder = CreateBuilder();
        var postgres = builder.AddPostgres("unavailable");
        await using var app = builder.Build();
        var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
        await notifications.PublishUpdateAsync(postgres.Resource, snapshot => snapshot with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, null)
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
            CatalogApiFixture.WaitForHealthyAsync(app, postgres.Resource.Name, timeout.Token));
        Assert.IsNotType<TimeoutException>(exception);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task RejectsUserRelationsInTemplate1WithoutChangingThem()
    {
        var fixture = new CatalogApiFixture();
        await fixture.InitializeAsync();
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString)
            {
                Database = "template1",
                Pooling = false
            }.ConnectionString;
            await using var connection = new Npgsql.NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE public.fixture_guard_probe (value integer); INSERT INTO public.fixture_guard_probe VALUES (42)";
            await command.ExecuteNonQueryAsync(cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.EnsureEmptyStorageAsync(fixture.PostgresConnectionString, cancellationToken));
            Assert.Contains("template1", exception.Message);

            command.CommandText = "SELECT value FROM public.fixture_guard_probe";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.Equal(42, reader.GetInt32(0));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task RejectsUnexpectedTemplateDatabaseWithoutChangingIt()
    {
        var fixture = new CatalogApiFixture();
        await fixture.InitializeAsync();
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE DATABASE fixture_guard_template WITH TEMPLATE template0 IS_TEMPLATE true";
            await command.ExecuteNonQueryAsync(cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.EnsureEmptyStorageAsync(fixture.PostgresConnectionString, cancellationToken));
            Assert.Contains("unexpected databases", exception.Message);

            command.CommandText = "SELECT datistemplate FROM pg_database WHERE datname = 'fixture_guard_template'";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.True(reader.GetBoolean(0));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task RejectsUserRelationsInTemplate0WithoutChangingThem()
    {
        var fixture = new CatalogApiFixture();
        await fixture.InitializeAsync();
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString);
            await connection.OpenAsync(cancellationToken);

            async Task WithTemplate0Async(Func<Npgsql.NpgsqlConnection, Task> action)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "ALTER DATABASE template0 WITH ALLOW_CONNECTIONS true";
                await command.ExecuteNonQueryAsync(cancellationToken);
                try
                {
                    var templateConnectionString = new Npgsql.NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString)
                    {
                        Database = "template0",
                        Pooling = false
                    }.ConnectionString;
                    await using var template = new Npgsql.NpgsqlConnection(templateConnectionString);
                    await template.OpenAsync(cancellationToken);
                    await action(template);
                }
                finally
                {
                    command.CommandText = "ALTER DATABASE template0 WITH ALLOW_CONNECTIONS false";
                    await command.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }

            await WithTemplate0Async(async template =>
            {
                await using var command = template.CreateCommand();
                command.CommandText = "CREATE TABLE public.fixture_guard_probe (value integer); INSERT INTO public.fixture_guard_probe VALUES (42)";
                await command.ExecuteNonQueryAsync(cancellationToken);
            });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.EnsureEmptyStorageAsync(fixture.PostgresConnectionString, cancellationToken));
            Assert.Contains("template0", exception.Message);

            await WithTemplate0Async(async template =>
            {
                await using var command = template.CreateCommand();
                command.CommandText = "SELECT value FROM public.fixture_guard_probe";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                Assert.True(await reader.ReadAsync(cancellationToken));
                Assert.Equal(42, reader.GetInt32(0));
            });
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
