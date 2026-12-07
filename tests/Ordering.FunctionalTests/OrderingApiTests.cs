using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Asp.Versioning;
using Asp.Versioning.Http;
using eShop.Ordering.API.Application.Commands;
using eShop.Ordering.API.Application.IntegrationEvents;
using eShop.Ordering.API.Application.IntegrationEvents.Events;
using eShop.Ordering.API.Application.Models;
using eShop.Ordering.API.Application.Queries;
using eShop.Ordering.Domain.AggregatesModel.BuyerAggregate;
using eShop.Ordering.Domain.AggregatesModel.OrderAggregate;
using eShop.Ordering.Infrastructure;
using eShop.IntegrationEventLogEF;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Order = eShop.Ordering.API.Application.Queries.Order;
using PersistedOrder = eShop.Ordering.Domain.AggregatesModel.OrderAggregate.Order;

namespace eShop.Ordering.FunctionalTests;

public sealed class OrderingApiTests : IClassFixture<OrderingApiFixture>
{
    private readonly WebApplicationFactory<Program> _webApplicationFactory;
    private readonly HttpClient _httpClient;
    private readonly OrderingApiFixture _fixture;

    public OrderingApiTests(OrderingApiFixture fixture)
    {
        _fixture = fixture;
        var handler = new ApiVersionHandler(new QueryStringApiVersionWriter(), new ApiVersion(1.0));

        _webApplicationFactory = fixture;
        _httpClient = _webApplicationFactory.CreateDefaultClient(handler);
    }

    [Fact]
    public async Task GetAllStoredOrdersWorks()
    {
        // Act
        var response = await _httpClient.GetAsync("api/orders", TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CancelWithEmptyGuidFails()
    {
        // Act
        var content = new StringContent(BuildOrder(), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.Empty.ToString() } }
        };
        var response = await _httpClient.PutAsync("/api/orders/cancel", content, TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CancelNonExistentOrderFails()
    {
        // Act
        var content = new StringContent(BuildOrder(), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.NewGuid().ToString() } }
        };
        var response = await _httpClient.PutAsync("api/orders/cancel", content, TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task ShipWithEmptyGuidFails()
    {
        // Act
        var content = new StringContent(BuildOrder(), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.Empty.ToString() } }
        };
        var response = await _httpClient.PutAsync("api/orders/ship", content, TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ShipNonExistentOrderFails()
    {
        // Act
        var content = new StringContent(BuildOrder(), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.NewGuid().ToString() } }
        };
        var response = await _httpClient.PutAsync("api/orders/ship", content, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task GetStoredOrdersWithOrderId()
    {
        // Act
        var response = await _httpClient.GetAsync("api/orders/1", TestContext.Current.CancellationToken);
        var responseStatus = response.StatusCode;

        // Assert
        Assert.Equal("NotFound", responseStatus.ToString());
    }

    [Fact]
    public async Task GetOrderIsScopedToOwner()
    {
        var ct = TestContext.Current.CancellationToken;
        var ownerId = Guid.NewGuid().ToString();
        const int missingId = int.MaxValue;
        await using var scope = _webApplicationFactory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
        var buyer = new Buyer(ownerId, "Ownership test buyer");
        context.Buyers.Add(buyer);
        await context.SaveChangesAsync(ct);

        var address = new Address("123 Test Street", "Test City", "Test State", "Test Country", "12345");
        var seededOrder = new PersistedOrder(ownerId, buyer.Name, address, "pm_test_123", buyerId: buyer.Id);
        seededOrder.AddOrderItem(12, "First test product", 10m, 0m, "/first.png", 2);
        seededOrder.AddOrderItem(13, "Second test product", 7.5m, 0m, "/second.png", 3);
        context.Orders.Add(seededOrder);
        await context.SaveChangesAsync(ct);
        await context.Entry(seededOrder).ReloadAsync(ct);
        Assert.False(await context.Orders.AnyAsync(o => o.Id == missingId, ct));

        using var ownerRequest = new HttpRequestMessage(HttpMethod.Get, $"api/orders/{seededOrder.Id}");
        ownerRequest.Headers.Add("x-test-user", ownerId);
        using var owner = await _httpClient.SendAsync(ownerRequest, ct);
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
        var payload = JsonSerializer.Deserialize<Order>(
            await owner.Content.ReadAsStringAsync(ct),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(payload);
        Assert.Equal(seededOrder.Id, payload.OrderNumber);
        Assert.Equal(seededOrder.OrderDate, payload.Date);
        Assert.Equal(seededOrder.OrderStatus.ToString(), payload.Status);
        Assert.Equal(seededOrder.Description, payload.Description);
        Assert.Equal(address.Street, payload.Street);
        Assert.Equal(address.City, payload.City);
        Assert.Equal(address.State, payload.State);
        Assert.Equal(address.Country, payload.Country);
        Assert.Equal(address.ZipCode, payload.Zipcode);
        Assert.Equal(42.5m, payload.Total);
        Assert.Collection(payload.OrderItems.OrderBy(i => i.ProductName),
            first =>
            {
                Assert.Equal("First test product", first.ProductName);
                Assert.Equal(2, first.Units);
                Assert.Equal(10d, first.UnitPrice);
                Assert.Equal("/first.png", first.PictureUrl);
            },
            second =>
            {
                Assert.Equal("Second test product", second.ProductName);
                Assert.Equal(3, second.Units);
                Assert.Equal(7.5d, second.UnitPrice);
                Assert.Equal("/second.png", second.PictureUrl);
            });

        using var otherRequest = new HttpRequestMessage(HttpMethod.Get, $"api/orders/{seededOrder.Id}");
        otherRequest.Headers.Add("x-test-user", Guid.NewGuid().ToString());
        using var other = await _httpClient.SendAsync(otherRequest, ct);
        using var missingRequest = new HttpRequestMessage(HttpMethod.Get, $"api/orders/{missingId}");
        missingRequest.Headers.Add("x-test-user", ownerId);
        using var missing = await _httpClient.SendAsync(missingRequest, ct);

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(ct), await other.Content.ReadAsStringAsync(ct));
        Assert.Equal(missing.Content.Headers.ContentType?.ToString(), other.Content.Headers.ContentType?.ToString());
        Assert.Equal(missing.Content.Headers.ContentLength, other.Content.Headers.ContentLength);
        Assert.Equal(missing.Headers.CacheControl?.ToString(), other.Headers.CacheControl?.ToString());
        Assert.Equal(missing.Headers.WwwAuthenticate.ToString(), other.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task UnexpectedOrderQueryFailureReturns500AndLogsOnProductionKestrel()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new ProductionKestrelOrderingFactory(_fixture);
        factory.StartServer();

        Assert.Equal(Environments.Production,
            factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
        var server = factory.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();
        Assert.NotNull(addresses);
        var address = new Uri(Assert.Single(addresses.Addresses));
        Assert.True(address.IsLoopback);
        Assert.True(address.Port > 0);
        Assert.Equal(Uri.UriSchemeHttp, address.Scheme);

        using var handler = new ApiVersionHandler(new QueryStringApiVersionWriter(), new ApiVersion(1.0))
        {
            InnerHandler = new HttpClientHandler()
        };
        using var client = new HttpClient(handler) { BaseAddress = address };
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/orders/123");
        request.Headers.Add("x-test-user", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request, ct);

        Assert.Equal(address, client.BaseAddress);
        Assert.Equal(new Uri(address, "api/orders/123").GetLeftPart(UriPartial.Path),
            request.RequestUri.GetLeftPart(UriPartial.Path));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var logged = await factory.ServerError.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Same(factory.QueryFailure, logged);
    }

    [Fact]
    public async Task AddNewEmptyOrder()
    {
        // Act
        var content = new StringContent(JsonSerializer.Serialize(new Order()), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.Empty.ToString() } }
        };
        var response = await _httpClient.PostAsync("api/orders", content, TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateOrderPersistsOnlyCallerIdentityAndRejectsMissingSubject()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = _webApplicationFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped<OrderingIntegrationEventService>();
                services.Replace(ServiceDescriptor.Scoped<IOrderingIntegrationEventService,
                    SaveOnlyOrderingIntegrationEventService>());
            }));
        using var client = factory.CreateDefaultClient(
            new ApiVersionHandler(new QueryStringApiVersionWriter(), new ApiVersion(1.0)));
        var caller = Guid.NewGuid().ToString();
        var spoofed = Guid.NewGuid().ToString();
        var body = new CreateOrderRequest(spoofed, "Spoofed name", "City", "123 Test Street",
            "State", "Country", "12345", "pm_test_123", "unused",
            [new BasketItem { ProductId = 12, ProductName = "Test product", UnitPrice = 10m, Quantity = 2 }]);

        var before = await Snapshot();
        foreach (var mode in new[] { "missing", "empty", "whitespace" })
        {
            using var rejected = await Post(caller, "Caller name", Guid.NewGuid(), subjectMode: mode);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("Authenticated user identity is missing.", await rejected.Content.ReadFromJsonAsync<string>(ct));
            await AssertUnchanged(before);
        }

        var requestId = Guid.NewGuid();
        using var created = await Post(caller, "Caller name", requestId);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        int orderId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
            var buyer = await context.Buyers.SingleAsync(b => b.IdentityGuid == caller, ct);
            Assert.Equal("Caller name", buyer.Name);
            var order = await context.Orders.Include(o => o.OrderItems).SingleAsync(o => o.BuyerId == buyer.Id, ct);
            orderId = order.Id;
            Assert.Equal(body.Street, order.Address.Street);
            Assert.Equal(2, Assert.Single(order.OrderItems).Units);
            Assert.False(await context.Buyers.AnyAsync(b => b.IdentityGuid == spoofed, ct));
            var entries = await context.Set<IntegrationEventLogEntry>()
                .Where(e => e.EventTypeName == typeof(OrderStartedIntegrationEvent).FullName).ToListAsync(ct);
            var events = entries.Select(e => JsonSerializer.Deserialize<OrderStartedIntegrationEvent>(e.Content)).ToList();
            Assert.Single(events, e => e.UserId == caller);
            Assert.DoesNotContain(events, e => e.UserId == spoofed);
        }
        Assert.Contains(await OrdersFor(caller), o => o.OrderNumber == orderId);
        Assert.DoesNotContain(await OrdersFor(spoofed), o => o.OrderNumber == orderId);
        var after = await Snapshot();
        Assert.Equal(before.Buyers.Length + 1, after.Buyers.Length);
        Assert.Equal(before.Orders.Length + 1, after.Orders.Length);
        var callerEvents = after.Events.Except(before.Events).ToArray();
        Assert.NotEmpty(callerEvents);

        using var replay = await Post(caller, "Caller name", requestId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        await AssertUnchanged(after);

        body = body with { UserId = caller, UserName = "New caller name" };
        using var matching = await Post(caller, "New caller name", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, matching.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
            Assert.Equal("Caller name", (await context.Buyers.SingleAsync(b => b.IdentityGuid == caller, ct)).Name);
        }

        foreach (var mode in new[] { "missing", "empty", "whitespace" })
        {
            var fallbackCaller = Guid.NewGuid().ToString();
            using var fallback = await Post(fallbackCaller, "Ignored name", Guid.NewGuid(), nameMode: mode);
            Assert.Equal(HttpStatusCode.OK, fallback.StatusCode);
            await using var scope = factory.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
            var buyer = await context.Buyers.SingleAsync(b => b.IdentityGuid == fallbackCaller, ct);
            Assert.Equal(fallbackCaller, buyer.Name);
            Assert.True(await context.Orders.AnyAsync(o => o.BuyerId == buyer.Id, ct));
        }

        async Task<HttpResponseMessage> Post(string user, string name, Guid id,
            string subjectMode = "default", string nameMode = "default")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/orders") { Content = JsonContent.Create(body) };
            request.Headers.Add("x-requestid", id.ToString());
            request.Headers.Add("x-test-user", user);
            request.Headers.Add("x-test-name", name);
            request.Headers.Add("x-test-subject-mode", subjectMode);
            request.Headers.Add("x-test-name-mode", nameMode);
            return await client.SendAsync(request, ct);
        }

        async Task<List<OrderSummary>> OrdersFor(string user)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/orders");
            request.Headers.Add("x-test-user", user);
            using var response = await client.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var orders = await response.Content.ReadFromJsonAsync<List<OrderSummary>>(ct);
            Assert.NotNull(orders);
            return orders;
        }

        async Task<(int[] Buyers, int[] Orders, Guid[] Events)> Snapshot()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<OrderingContext>();
            return (await context.Buyers.OrderBy(b => b.Id).Select(b => b.Id).ToArrayAsync(ct),
                await context.Orders.OrderBy(o => o.Id).Select(o => o.Id).ToArrayAsync(ct),
                await context.Set<IntegrationEventLogEntry>().OrderBy(e => e.EventId).Select(e => e.EventId).ToArrayAsync(ct));
        }

        async Task AssertUnchanged((int[] Buyers, int[] Orders, Guid[] Events) expected)
        {
            var actual = await Snapshot();
            Assert.Equal(expected.Buyers, actual.Buyers);
            Assert.Equal(expected.Orders, actual.Orders);
            Assert.Equal(expected.Events, actual.Events);
        }
    }

    [Fact]
    public async Task AddNewOrder()
    {
        // Act
        var item = new BasketItem
        {
            Id = "1",
            ProductId = 12,
            ProductName = "Test",
            UnitPrice = 10,
            OldUnitPrice = 9,
            Quantity = 1,
            PictureUrl = null
        };
        var OrderRequest = new CreateOrderRequest("1", "TestUser", null, null, null, null, null, "pm_test_123", null, new List<BasketItem> { item });
        var content = new StringContent(JsonSerializer.Serialize(OrderRequest), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.NewGuid().ToString() } }
        };
        var response = await _httpClient.PostAsync("api/orders", content, TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task PostDraftOrder()
    {
        // Act
        var item = new BasketItem
        {
            Id = "1",
            ProductId = 12,
            ProductName = "Test",
            UnitPrice = 10,
            OldUnitPrice = 9,
            Quantity = 1,
            PictureUrl = null
        };
        var bodyContent = new CustomerBasket("1", new List<BasketItem> { item });
        var content = new StringContent(JsonSerializer.Serialize(bodyContent), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.NewGuid().ToString() } }
        };
        var response = await _httpClient.PostAsync("api/orders/draft", content, TestContext.Current.CancellationToken);
        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CreateOrderDraftSucceeds()
    {
        var payload = FakeOrderDraftCommand();
        var content = new StringContent(JsonSerializer.Serialize(FakeOrderDraftCommand()), UTF8Encoding.UTF8, "application/json")
        {
            Headers = { { "x-requestid", Guid.NewGuid().ToString() } }
        };
        var response = await _httpClient.PostAsync("api/orders/draft", content, TestContext.Current.CancellationToken);

        var s = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var responseData = JsonSerializer.Deserialize<OrderDraftDTO>(s, new JsonSerializerOptions() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(payload.Items.Count(), responseData.OrderItems.Count());
        Assert.Equal(payload.Items.Sum(o => o.Quantity * o.UnitPrice), responseData.Total);
        AssertThatOrderItemsAreTheSameAsRequestPayloadItems(payload, responseData);
    }

    private CreateOrderDraftCommand FakeOrderDraftCommand()
    {
        return new CreateOrderDraftCommand(
            BuyerId: Guid.NewGuid().ToString(),
            new List<BasketItem>()
            {
                new BasketItem()
                {
                    Id = Guid.NewGuid().ToString(),
                    ProductId = 1,
                    ProductName = "Test Product 1",
                    UnitPrice = 10.2m,
                    OldUnitPrice = 9.8m,
                    Quantity = 2,
                    PictureUrl = Guid.NewGuid().ToString(),
                }
            });
    }

    private static void AssertThatOrderItemsAreTheSameAsRequestPayloadItems(CreateOrderDraftCommand payload, OrderDraftDTO responseData)
    {
        // check that OrderItems contain all product Ids from the payload
        var payloadItemsProductIds = payload.Items.Select(x => x.ProductId);
        var orderItemsProductIds = responseData.OrderItems.Select(x => x.ProductId);
        Assert.All(orderItemsProductIds, orderItemProdId => payloadItemsProductIds.Contains(orderItemProdId));
        // TODO: might need to add more asserts in here
    }

    string BuildOrder()
    {
        var order = new
        {
            OrderNumber = "-1"
        };
        return JsonSerializer.Serialize(order);
    }
}
