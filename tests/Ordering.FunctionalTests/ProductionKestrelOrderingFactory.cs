using Aspire.Hosting;
using eShop.Ordering.API.Application.Queries;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace eShop.Ordering.FunctionalTests;

internal sealed class ProductionKestrelOrderingFactory : WebApplicationFactory<Program>
{
    private readonly OrderingApiFixture _fixture;

    internal InvalidOperationException QueryFailure { get; } = new("Injected asynchronous order query failure");
    internal TaskCompletionSource<Exception> ServerError { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ProductionKestrelOrderingFactory(OrderingApiFixture fixture)
    {
        _fixture = fixture;
        UseKestrel(0);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Production);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOrderQueries>();
            services.AddSingleton<IOrderQueries>(new FailingOrderQueries(QueryFailure));
            services.AddSingleton<ILoggerProvider>(new ExceptionLoggerProvider(QueryFailure, ServerError));
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(config =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string>
            {
                { $"ConnectionStrings:{_fixture.Postgres.Resource.Name}", _fixture.PostgresConnectionString },
                { "Identity:Url", _fixture.IdentityApi.GetEndpoint("http").Url }
            });
        });
        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new OrderingApiFixture.AutoAuthorizeStartupFilter()));
        return base.CreateHost(builder);
    }

    private sealed class FailingOrderQueries(InvalidOperationException failure) : IOrderQueries
    {
        public async Task<Order> GetOrderAsync(int id, string userId)
        {
            await Task.Yield();
            throw failure;
        }

        public Task<IEnumerable<OrderSummary>> GetOrdersFromUserAsync(string userId) =>
            throw new InvalidOperationException("The failure regression must only query a single order.");
    }

    private sealed class ExceptionLoggerProvider(
        Exception expected, TaskCompletionSource<Exception> serverError) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ExceptionLogger(expected, serverError);
        public void Dispose() { }

        private sealed class ExceptionLogger(
            Exception expected, TaskCompletionSource<Exception> serverError) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception exception, Func<TState, Exception, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                for (var current = exception; current is not null; current = current.InnerException)
                {
                    if (ReferenceEquals(current, expected))
                    {
                        serverError.TrySetResult(current);
                        break;
                    }
                }
            }
        }
    }
}
