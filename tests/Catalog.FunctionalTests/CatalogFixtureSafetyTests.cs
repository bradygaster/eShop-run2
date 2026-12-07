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
                CatalogApiFixture.EnsureEmptyStorageAsync(fixture.PostgresConnectionString, cancellationToken));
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
                CatalogApiFixture.EnsureEmptyStorageAsync(fixture.PostgresConnectionString, cancellationToken));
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
}
