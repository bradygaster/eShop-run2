namespace eShop.Ordering.UnitTests.Application;

using Microsoft.AspNetCore.Http.HttpResults;
using eShop.Ordering.API.Application.Queries;
using eShop.Ordering.API.Application.Models;
using Order = eShop.Ordering.API.Application.Queries.Order;
using NSubstitute.ExceptionExtensions;

[TestClass]
public class OrdersWebApiTest
{
    private readonly IMediator _mediatorMock;
    private readonly IOrderQueries _orderQueriesMock;
    private readonly IIdentityService _identityServiceMock;
    private readonly ILogger<OrderServices> _loggerMock;

    public OrdersWebApiTest()
    {
        _mediatorMock = Substitute.For<IMediator>();
        _orderQueriesMock = Substitute.For<IOrderQueries>();
        _identityServiceMock = Substitute.For<IIdentityService>();
        _loggerMock = Substitute.For<ILogger<OrderServices>>();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_order_uses_caller_identity_and_preserves_payload(bool matchingBody)
    {
        _identityServiceMock.GetUserIdentity().Returns("caller");
        _identityServiceMock.GetUserName().Returns("Caller name");
        IdentifiedCommand<CreateOrderCommand, bool> sent = null;
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<CreateOrderCommand, bool>>(), default)
            .Returns(call =>
            {
                sent = call.Arg<IdentifiedCommand<CreateOrderCommand, bool>>();
                return true;
            });
        var requestId = Guid.NewGuid();
        var request = CreateRequest(matchingBody ? "caller" : "spoofed",
            matchingBody ? "Caller name" : "Spoofed name");
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CreateOrderAsync(requestId, request, services);

        Assert.IsInstanceOfType<Ok>(result.Result);
        Assert.IsNotNull(sent);
        Assert.AreEqual(requestId, sent.Id);
        Assert.AreEqual("caller", sent.Command.UserId);
        Assert.AreEqual("Caller name", sent.Command.UserName);
        Assert.AreEqual(request.City, sent.Command.City);
        Assert.AreEqual(request.Street, sent.Command.Street);
        Assert.AreEqual(request.State, sent.Command.State);
        Assert.AreEqual(request.Country, sent.Command.Country);
        Assert.AreEqual(request.ZipCode, sent.Command.ZipCode);
        Assert.AreEqual(request.PaymentToken, sent.Command.PaymentToken);
        var item = sent.Command.OrderItems.Single();
        Assert.AreEqual(12, item.ProductId);
        Assert.AreEqual("Test product", item.ProductName);
        Assert.AreEqual(10m, item.UnitPrice);
        Assert.AreEqual(2, item.Units);
        Assert.AreEqual("/test.png", item.PictureUrl);
        await _mediatorMock.Received(1).Send(Arg.Any<IdentifiedCommand<CreateOrderCommand, bool>>(), default);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" \t ")]
    public async Task Create_order_rejects_missing_subject_without_dispatch(string subject)
    {
        _identityServiceMock.GetUserIdentity().Returns(subject);
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CreateOrderAsync(Guid.NewGuid(), CreateRequest(), services);

        var badRequest = Assert.IsInstanceOfType<BadRequest<string>>(result.Result);
        Assert.AreEqual("Authenticated user identity is missing.", badRequest.Value);
        Assert.IsFalse(_mediatorMock.ReceivedCalls().Any());
        Assert.IsTrue(_loggerMock.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == "Log" && call.GetArguments()[0].Equals(LogLevel.Warning)));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" \t ")]
    public async Task Create_order_uses_trusted_subject_when_name_is_missing(string name)
    {
        _identityServiceMock.GetUserIdentity().Returns("caller");
        _identityServiceMock.GetUserName().Returns(name);
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CreateOrderAsync(Guid.NewGuid(), CreateRequest(), services);

        Assert.IsInstanceOfType<Ok>(result.Result);
        await _mediatorMock.Received(1).Send(Arg.Is<IdentifiedCommand<CreateOrderCommand, bool>>(
            command => command.Command.UserId == "caller" && command.Command.UserName == "caller"), default);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("caller")]
    public async Task Create_order_keeps_empty_request_id_precedence(string subject)
    {
        _identityServiceMock.GetUserIdentity().Returns(subject);
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CreateOrderAsync(Guid.Empty, CreateRequest(), services);

        var badRequest = Assert.IsInstanceOfType<BadRequest<string>>(result.Result);
        Assert.AreEqual("RequestId is missing.", badRequest.Value);
        Assert.IsFalse(_mediatorMock.ReceivedCalls().Any());
    }

    private static CreateOrderRequest CreateRequest(string userId = "spoofed", string userName = "Spoofed name")
        => new(userId, userName, "City", "Street", "State", "Country", "12345", "pm_test_123", "unused",
            [new BasketItem { ProductId = 12, ProductName = "Test product", UnitPrice = 10m,
                Quantity = 2, PictureUrl = "/test.png" }]);

    [TestMethod]
    public async Task Cancel_order_with_requestId_success()
    {
        // Arrange
        _identityServiceMock.GetUserIdentity().Returns("owner");
        _orderQueriesMock.GetOrderAsync(1, "owner").Returns(new Order());
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<CancelOrderCommand, bool>>(), default)
            .Returns(Task.FromResult(true));

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.CancelOrderAsync(Guid.NewGuid(), new CancelOrderCommand(1), orderServices);

        // Assert
        Assert.IsInstanceOfType<Ok>(result.Result);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Cancel_order_returns_not_found_for_missing_subject(string subject)
    {
        _identityServiceMock.GetUserIdentity().Returns(subject);
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CancelOrderAsync(Guid.NewGuid(), new CancelOrderCommand(1), services);

        Assert.IsInstanceOfType<NotFound>(result.Result);
        Assert.IsFalse(_mediatorMock.ReceivedCalls().Any());
    }

    [TestMethod]
    public async Task Cancel_order_returns_not_found_without_dispatch_for_foreign_or_missing_order()
    {
        _identityServiceMock.GetUserIdentity().Returns("caller");
        _orderQueriesMock.GetOrderAsync(1, "caller").Throws(new KeyNotFoundException());
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CancelOrderAsync(Guid.NewGuid(), new CancelOrderCommand(1), services);

        Assert.IsInstanceOfType<NotFound>(result.Result);
        Assert.IsFalse(_mediatorMock.ReceivedCalls().Any());
    }

    [TestMethod]
    public async Task Cancel_order_propagates_unexpected_lookup_failure()
    {
        _identityServiceMock.GetUserIdentity().Returns("caller");
        _orderQueriesMock.GetOrderAsync(1, "caller").Throws(new InvalidOperationException("db down"));
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => OrdersApi.CancelOrderAsync(Guid.NewGuid(), new CancelOrderCommand(1), services));
        Assert.IsFalse(_mediatorMock.ReceivedCalls().Any());
    }

    [TestMethod]
    public async Task Cancel_order_bad_request_takes_precedence_over_missing_subject()
    {
        _identityServiceMock.GetUserIdentity().Returns((string)null);
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CancelOrderAsync(Guid.Empty, new CancelOrderCommand(1), services);

        Assert.IsInstanceOfType<BadRequest<string>>(result.Result);
    }

    [TestMethod]
    public async Task Cancel_order_bad_request()
    {
        // Arrange
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<CancelOrderCommand, bool>>(), default)
            .Returns(Task.FromResult(true));

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.CancelOrderAsync(Guid.Empty, new CancelOrderCommand(1), orderServices);

        // Assert
        Assert.IsInstanceOfType<BadRequest<string>>(result.Result);
    }

    [TestMethod]
    public async Task Ship_order_with_requestId_success()
    {
        // Arrange
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<ShipOrderCommand, bool>>(), default)
            .Returns(Task.FromResult(true));

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.ShipOrderAsync(Guid.NewGuid(), new ShipOrderCommand(1), orderServices);

        // Assert
        Assert.IsInstanceOfType<Ok>(result.Result);

    }

    [TestMethod]
    public async Task Ship_order_bad_request()
    {
        // Arrange
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<CreateOrderCommand, bool>>(), default)
            .Returns(Task.FromResult(true));

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.ShipOrderAsync(Guid.Empty, new ShipOrderCommand(1), orderServices);

        // Assert
        Assert.IsInstanceOfType<BadRequest<string>>(result.Result);
    }

    [TestMethod]
    public async Task Get_orders_success()
    {
        // Arrange
        var fakeDynamicResult = Enumerable.Empty<OrderSummary>();

        _identityServiceMock.GetUserIdentity()
            .Returns(Guid.NewGuid().ToString());

        _orderQueriesMock.GetOrdersFromUserAsync(Guid.NewGuid().ToString())
            .Returns(Task.FromResult(fakeDynamicResult));

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.GetOrdersByUserAsync(orderServices);

        // Assert
        Assert.IsInstanceOfType<Ok<IEnumerable<OrderSummary>>>(result);
    }

    [TestMethod]
    public async Task Get_order_success()
    {
        // Arrange
        var fakeOrderId = 123;
        var fakeDynamicResult = new Order();
        _identityServiceMock.GetUserIdentity().Returns("user-a");
        _orderQueriesMock.GetOrderAsync(Arg.Any<int>(), Arg.Any<string>())
            .Returns(Task.FromResult(fakeDynamicResult));

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.GetOrderAsync(fakeOrderId, orderServices);

        // Assert
        Assert.IsInstanceOfType<Ok<Order>>(result.Result);
        Assert.AreSame(fakeDynamicResult, ((Ok<Order>)result.Result).Value);
        await _orderQueriesMock.Received(1).GetOrderAsync(fakeOrderId, "user-a");
    }

    [TestMethod]
    public async Task Get_order_fails()
    {
        // Arrange
        var fakeOrderId = 123;
#pragma warning disable NS5003
        _orderQueriesMock.GetOrderAsync(Arg.Any<int>(), Arg.Any<string>())
            .Throws(new KeyNotFoundException());
#pragma warning restore NS5003

        // Act
        var orderServices = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);
        var result = await OrdersApi.GetOrderAsync(fakeOrderId, orderServices);

        // Assert
        Assert.IsInstanceOfType<NotFound>(result.Result);
    }

    [TestMethod]
    public async Task Get_order_propagates_unexpected_asynchronous_failure()
    {
        var failure = new InvalidOperationException("Unexpected order query failure");
        _identityServiceMock.GetUserIdentity().Returns("user-a");
        _orderQueriesMock.GetOrderAsync(123, "user-a").Returns(_ => FailAsync());
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var actual = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => OrdersApi.GetOrderAsync(123, services));

        Assert.AreSame(failure, actual);
        await _orderQueriesMock.Received(1).GetOrderAsync(123, "user-a");

        async Task<Order> FailAsync()
        {
            await Task.Yield();
            throw failure;
        }
    }

    [TestMethod]
    public async Task Cancel_order_returns_problem_when_command_fails()
    {
        _identityServiceMock.GetUserIdentity().Returns("owner");
        _orderQueriesMock.GetOrderAsync(1, "owner").Returns(new Order());
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<CancelOrderCommand, bool>>(), default)
            .Returns(Task.FromResult(false));
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.CancelOrderAsync(Guid.NewGuid(), new CancelOrderCommand(1), services);

        var problem = Assert.IsInstanceOfType<ProblemHttpResult>(result.Result);
        Assert.AreEqual(500, problem.StatusCode);
    }

    [TestMethod]
    public async Task Ship_order_returns_problem_when_command_fails()
    {
        _mediatorMock.Send(Arg.Any<IdentifiedCommand<ShipOrderCommand, bool>>(), default)
            .Returns(Task.FromResult(false));
        var services = new OrderServices(_mediatorMock, _orderQueriesMock, _identityServiceMock, _loggerMock);

        var result = await OrdersApi.ShipOrderAsync(Guid.NewGuid(), new ShipOrderCommand(1), services);

        var problem = Assert.IsInstanceOfType<ProblemHttpResult>(result.Result);
        Assert.AreEqual(500, problem.StatusCode);
    }
}
