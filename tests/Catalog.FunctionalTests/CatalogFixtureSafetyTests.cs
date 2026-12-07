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
}
