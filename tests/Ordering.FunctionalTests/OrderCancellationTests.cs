using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Text;
using System.Text.Json;
using Asp.Versioning;
using Asp.Versioning.Http;
using eShop.IntegrationEventLogEF;
using eShop.Ordering.API.Application.IntegrationEvents;
using eShop.Ordering.API.Application.IntegrationEvents.EventHandling;
using eShop.Ordering.API.Application.IntegrationEvents.Events;
using eShop.Ordering.API.Application.Queries;
using eShop.Ordering.Domain.AggregatesModel.BuyerAggregate;
using eShop.Ordering.Domain.AggregatesModel.OrderAggregate;
using eShop.Ordering.Domain.Events;
using eShop.Ordering.Infrastructure;
using eShop.Ordering.Infrastructure.Idempotency;
using MediatR;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PersistedOrder = eShop.Ordering.Domain.AggregatesModel.OrderAggregate.Order;

namespace eShop.Ordering.FunctionalTests;

public sealed class OrderCancellationTests : IClassFixture<OrderingApiFixture>, IAsyncLifetime
{
    private readonly ConcurrentBag<int> _cancelledOrders = [];
    private readonly OrderingApiFixture _fixture;
    private WebApplicationFactory<Program> _factory;
    private HttpClient _client;
    private bool _markPaidAfterOwnershipCheck;

    public OrderCancellationTests(OrderingApiFixture fixture) => _fixture = fixture;

    public ValueTask InitializeAsync()
    {
        _factory = _fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddScoped<OrderingIntegrationEventService>();
            services.Replace(ServiceDescriptor.Scoped<IOrderingIntegrationEventService,
                SaveOnlyOrderingIntegrationEventService>());
            services.AddSingleton<INotificationHandler<OrderCancelledDomainEvent>>(
                new CancelledObserver(_cancelledOrders));
            DecorateQueries(services, this);
        }));
        _client = _factory.CreateDefaultClient(
            new ApiVersionHandler(new QueryStringApiVersionWriter(), new ApiVersion(1.0)));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task OwnerCancelsAndReplayDoesNotEmitSecondEvent()
    {
        var (owner, orderId) = await SeedOrderAsync();
        var requestId = Guid.NewGuid();

        using var first = await CancelAsync(orderId, requestId, owner);
        using var replay = await CancelAsync(orderId, requestId, owner);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(OrderStatus.Cancelled, await StatusAsync(orderId));
        Assert.Single(_cancelledOrders, id => id == orderId);
        Assert.Single(await CancelledOutboxAsync(orderId));
        Assert.True(await RequestExistsAsync(requestId), "Owner request ID should be recorded.");
    }

    [Fact]
    public async Task ForeignBuyerCannotReplayOwnersRequestId()
    {
        var (owner, orderId) = await SeedOrderAsync();
        var (foreignBuyer, _) = await SeedOrderAsync();
        var requestId = Guid.NewGuid();

        using var ownerResponse = await CancelAsync(orderId, requestId, owner);
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);

        var originalRequest = await RequestAsync(requestId);
        var originalEventCount = _cancelledOrders.Count(id => id == orderId);
        Assert.Equal(1, originalEventCount);
        var originalOutbox = Assert.Single(await CancelledOutboxAsync(orderId));

        using var foreignResponse = await CancelAsync(orderId, requestId, foreignBuyer);

        Assert.Equal(HttpStatusCode.NotFound, foreignResponse.StatusCode);
        Assert.Equal(OrderStatus.Cancelled, await StatusAsync(orderId));
        var request = await RequestAsync(requestId);
        Assert.Equal((originalRequest.Id, originalRequest.Name, originalRequest.Time),
            (request.Id, request.Name, request.Time));
        Assert.Equal(originalEventCount, _cancelledOrders.Count(id => id == orderId));
        var outbox = Assert.Single(await CancelledOutboxAsync(orderId));
        Assert.Equal(
            (originalOutbox.EventId, originalOutbox.EventTypeName, originalOutbox.State, originalOutbox.TimesSent,
                originalOutbox.CreationTime, originalOutbox.Content, originalOutbox.TransactionId),
            (outbox.EventId, outbox.EventTypeName, outbox.State, outbox.TimesSent,
                outbox.CreationTime, outbox.Content, outbox.TransactionId));
    }

    [Fact]
    public async Task ForeignAndMissingOrdersAreIndistinguishableAndNotDispatched()
    {
        var (owner, orderId) = await SeedOrderAsync();
        var foreignRequest = Guid.NewGuid();
        var missingRequest = Guid.NewGuid();

        using var foreign = await CancelAsync(orderId, foreignRequest, Guid.NewGuid().ToString());
        using var missing = await CancelAsync(int.MaxValue, missingRequest, owner);

        await AssertSameNotFound(foreign, missing);
        Assert.False(await RequestExistsAsync(foreignRequest));
        Assert.False(await RequestExistsAsync(missingRequest));
        Assert.Equal(OrderStatus.Submitted, await StatusAsync(orderId));
        Assert.DoesNotContain(orderId, _cancelledOrders);
        Assert.Empty(await CancelledOutboxAsync(orderId));

        // A fresh ID rejected for a foreign caller remains usable by the owner.
        using var ownerCall = await CancelAsync(orderId, foreignRequest, owner);
        Assert.Equal(HttpStatusCode.OK, ownerCall.StatusCode);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    public async Task MissingOrBlankSubjectReturnsNotFound(string mode)
    {
        var (owner, orderId) = await SeedOrderAsync();
        using var reference = await CancelAsync(int.MaxValue, Guid.NewGuid(), owner);

        using var response = await CancelAsync(orderId, Guid.NewGuid(), owner, mode);

        await AssertSameNotFound(response, reference);
        Assert.Equal(OrderStatus.Submitted, await StatusAsync(orderId));
        Assert.Empty(await CancelledOutboxAsync(orderId));
    }

    [Fact]
    public async Task EmptyRequestIdKeepsBadRequestPrecedence()
    {
        using var response = await CancelAsync(int.MaxValue, Guid.Empty, "anyone", "missing");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task OrderPaidAfterOwnershipCheckStaysPaid()
    {
        var (owner, orderId) = await SeedOrderAsync();
        _markPaidAfterOwnershipCheck = true;

        using var response = await CancelAsync(orderId, Guid.NewGuid(), owner);

        _markPaidAfterOwnershipCheck = false;
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(OrderStatus.Paid, await StatusAsync(orderId));
        Assert.DoesNotContain(orderId, _cancelledOrders);
        Assert.Empty(await CancelledOutboxAsync(orderId));
    }

    [Fact]
    public async Task PaymentFailureCancelsWithoutHttpIdentity()
    {
        var (_, orderId) = await SeedOrderAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var handler = ActivatorUtilities.CreateInstance<OrderPaymentFailedIntegrationEventHandler>(scope.ServiceProvider);

        await handler.Handle(new OrderPaymentFailedIntegrationEvent(orderId));

        Assert.Equal(OrderStatus.Cancelled, await StatusAsync(orderId));
        Assert.Single(_cancelledOrders, id => id == orderId);
        Assert.Single(await CancelledOutboxAsync(orderId));
    }

    private async Task<HttpResponseMessage> CancelAsync(int orderId, Guid requestId, string subject, string subjectMode = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "api/orders/cancel")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { OrderNumber = orderId }), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-requestid", requestId.ToString());
        request.Headers.Add("x-test-user", subject);
        if (subjectMode is not null)
        {
            request.Headers.Add("x-test-subject-mode", subjectMode);
        }
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task AssertSameNotFound(HttpResponseMessage expected, HttpResponseMessage actual)
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(HttpStatusCode.NotFound, expected.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, actual.StatusCode);
        Assert.Equal(await expected.Content.ReadAsStringAsync(ct), await actual.Content.ReadAsStringAsync(ct));
        Assert.Equal(expected.Content.Headers.ContentType?.ToString(), actual.Content.Headers.ContentType?.ToString());
        Assert.Equal(expected.Content.Headers.ContentLength, actual.Content.Headers.ContentLength);
        Assert.Equal(expected.Headers.CacheControl?.ToString(), actual.Headers.CacheControl?.ToString());
    }

    private async Task<(string Owner, int OrderId)> SeedOrderAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid().ToString();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
        var buyer = new Buyer(owner, "Cancellation test buyer");
        context.Buyers.Add(buyer);
        await context.SaveChangesAsync(ct);
        var order = new PersistedOrder(owner, buyer.Name,
            new Address("123 Test Street", "Test City", "Test State", "Test Country", "12345"),
            "pm_test_123", buyerId: buyer.Id);
        order.AddOrderItem(12, "Test product", 10m, 0m, "/test.png", 1);
        context.Orders.Add(order);
        await context.SaveChangesAsync(ct);
        return (owner, order.Id);
    }

    private async Task<OrderStatus> StatusAsync(int orderId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
        return await context.Orders.AsNoTracking().Where(o => o.Id == orderId)
            .Select(o => o.OrderStatus).SingleAsync(TestContext.Current.CancellationToken);
    }

    private async Task<bool> RequestExistsAsync(Guid requestId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
        return await context.Set<ClientRequest>().AnyAsync(r => r.Id == requestId, TestContext.Current.CancellationToken);
    }

    private async Task<ClientRequest> RequestAsync(Guid requestId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
        return await context.Set<ClientRequest>().AsNoTracking()
            .SingleAsync(r => r.Id == requestId, TestContext.Current.CancellationToken);
    }

    private async Task<List<IntegrationEventLogEntry>> CancelledOutboxAsync(int orderId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
        var entries = await context.Set<IntegrationEventLogEntry>()
            .Where(e => e.EventTypeName == typeof(OrderStatusChangedToCancelledIntegrationEvent).FullName)
            .ToListAsync(TestContext.Current.CancellationToken);
        return entries.Where(e => JsonDocument.Parse(e.Content).RootElement
            .GetProperty("OrderId").GetInt32() == orderId).ToList();
    }

    private sealed class CancelledObserver(ConcurrentBag<int> orders) : INotificationHandler<OrderCancelledDomainEvent>
    {
        public Task Handle(OrderCancelledDomainEvent notification, CancellationToken cancellationToken)
        {
            orders.Add(notification.Order.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class MarkPaidQueries(IOrderQueries inner, IServiceProvider root, OrderCancellationTests owner) : IOrderQueries
    {
        public async Task<API.Application.Queries.Order> GetOrderAsync(int id, string userId)
        {
            var result = await inner.GetOrderAsync(id, userId);
            if (owner._markPaidAfterOwnershipCheck)
            {
                await using var scope = root.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
                await context.Orders.Where(o => o.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.OrderStatus, OrderStatus.Paid));
            }
            return result;
        }

        public Task<IEnumerable<OrderSummary>> GetOrdersFromUserAsync(string userId) => inner.GetOrdersFromUserAsync(userId);
    }

    private static void DecorateQueries(IServiceCollection services, OrderCancellationTests test)
    {
        services.RemoveAll<IOrderQueries>();
        services.AddScoped<OrderQueries>();
        services.AddScoped<IOrderQueries>(sp => new MarkPaidQueries(
            sp.GetRequiredService<OrderQueries>(), sp.GetRequiredService<IServiceProvider>(), test));
    }
}
