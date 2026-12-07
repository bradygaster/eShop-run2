using System.Threading;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace eShop.Catalog.FunctionalTests;

public sealed class CatalogFixtureSafetyTests
{
    private static IDistributedApplicationBuilder CreateBuilder() =>
        DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            AssemblyName = typeof(CatalogApiFixture).Assembly.FullName,
            DisableDashboard = true
        });

    [Fact]
    public void ThrowawayResourceCheckRejectsMountedStorage()
    {
        var postgres = CreateBuilder().AddPostgres("mounted").WithDataVolume();

        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.EnsureThrowawayResource(postgres.Resource));
    }

    [Fact]
    public void ThrowawayResourceCheckRejectsPersistentLifetime()
    {
        var postgres = CreateBuilder().AddPostgres("persistent").WithLifetime(ContainerLifetime.Persistent);

        Assert.Throws<InvalidOperationException>(() => CatalogApiFixture.EnsureThrowawayResource(postgres.Resource));
    }

    [Fact]
    public async Task HealthWaitFailsPromptlyWhenContainerCannotStart()
    {
        var builder = CreateBuilder();
        var postgres = builder.AddPostgres("unstartable").WithImageRegistry("registry.invalid");
        await using var app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var started = DateTime.UtcNow;

            var ex = await Assert.ThrowsAnyAsync<Exception>(
                () => CatalogApiFixture.WaitForHealthyAsync(app, postgres.Resource.Name, timeout));

            Assert.IsNotType<TimeoutException>(ex);
            Assert.True(DateTime.UtcNow - started < timeout);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task HealthWaitIsBoundedByTimeout()
    {
        var builder = CreateBuilder();
        var postgres = builder.AddPostgres("slow").WithImageRegistry("registry.invalid");
        await using var app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            await Assert.ThrowsAsync<TimeoutException>(
                () => CatalogApiFixture.WaitForHealthyAsync(app, postgres.Resource.Name, TimeSpan.FromMilliseconds(1)));
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }
}
