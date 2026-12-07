using eShop.WebhookClient.Services;
using eShop.WebhookClient.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;

namespace eShop.Application.UnitTests;

[TestClass]
public class WebhookClientTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task HooksRepositoryStoresHooksAndNotifiesActiveSubscribers()
    {
        var repository = new HooksRepository();
        var notifications = 0;
        using var subscription = repository.Subscribe(() =>
        {
            notifications++;
            return Task.CompletedTask;
        });
        var hook = new WebHookReceived
        {
            Data = "payload",
            Token = "token",
            When = DateTime.UtcNow
        };

        await repository.AddNew(hook);

        Assert.AreEqual(1, notifications);
        Assert.Contains(hook, await repository.GetAll());
    }

    [TestMethod]
    public async Task DisposedSubscriptionIsNotNotified()
    {
        var repository = new HooksRepository();
        var notifications = 0;
        var subscription = repository.Subscribe(() =>
        {
            notifications++;
            return Task.CompletedTask;
        });
        subscription.Dispose();

        await repository.AddNew(new WebHookReceived());

        Assert.AreEqual(0, notifications);
    }

    [TestMethod]
    public async Task WebhookEndpointsValidateTokenAndPersistAcceptedPayload()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["ValidateToken"] = "true";
        builder.Configuration["WebhookClientOptions:Token"] = "expected";
        builder.Services.AddSingleton<HooksRepository>();
        await using var app = builder.Build();
        app.MapWebhookEndpoints();
        await app.StartAsync(TestContext.CancellationToken);
        var client = app.GetTestClient();

        using var invalidCheck = new HttpRequestMessage(HttpMethod.Options, "/check");
        invalidCheck.Headers.Add("X-eshop-whtoken", "wrong");
        var invalidCheckResponse = await client.SendAsync(invalidCheck, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidCheckResponse.StatusCode);

        using var validCheck = new HttpRequestMessage(HttpMethod.Options, "/check");
        validCheck.Headers.Add("X-eshop-whtoken", "expected");
        var validCheckResponse = await client.SendAsync(validCheck, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, validCheckResponse.StatusCode);
        Assert.AreEqual("expected", validCheckResponse.Headers.GetValues("X-eshop-whtoken").Single());

        var payload = new WebhookData
        {
            When = DateTime.UtcNow,
            Payload = "payload",
            Type = "OrderPaid"
        };
        using var acceptedRequest = new HttpRequestMessage(HttpMethod.Post, "/webhook-received")
        {
            Content = JsonContent.Create(payload)
        };
        acceptedRequest.Headers.Add("X-eshop-whtoken", "expected");
        var acceptedResponse = await client.SendAsync(acceptedRequest, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, acceptedResponse.StatusCode);

        var repository = app.Services.GetRequiredService<HooksRepository>();
        var received = (await repository.GetAll()).Single();
        Assert.AreEqual("payload", received.Data);
        Assert.AreEqual("expected", received.Token);
    }

    [TestMethod]
    [DataRow(true, "tok-a", new[] { "tok-b" }, true, false, HttpStatusCode.BadRequest)]
    [DataRow(true, "tok-a", new[] { "tok-a" }, true, true, HttpStatusCode.OK)]
    [DataRow(true, null, null, false, true, HttpStatusCode.OK)]
    [DataRow(true, "tok-a,tok-b", new[] { "tok-a", "tok-b" }, true, false, HttpStatusCode.BadRequest)]
    [DataRow(false, "tok-a", new[] { "tok-b" }, true, false, HttpStatusCode.OK)]
    [DataRow(false, "tok-a", new[] { "tok-a" }, true, true, HttpStatusCode.OK)]
    [DataRow(false, "tok-a", null, false, false, HttpStatusCode.OK)]
    public async Task ReceiverDiagnosticRedactsTokensAndReportsBooleans(bool validate, string? configured, string[]? received, bool supplied, bool matched, HttpStatusCode expected)
    {
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(logs);
        builder.Configuration["ValidateToken"] = validate.ToString();
        if (configured is not null)
        {
            builder.Configuration["WebhookClientOptions:Token"] = configured;
        }
        builder.Services.AddSingleton<HooksRepository>();
        await using var app = builder.Build();
        string[]? arrivedTokens = null;
        app.Use(async (context, next) =>
        {
            arrivedTokens = context.Request.Headers["X-eshop-whtoken"].ToArray()!;
            await next(context);
        });
        app.MapWebhookEndpoints();
        await app.StartAsync(TestContext.CancellationToken);

        var payload = new WebhookData
        {
            When = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Payload = "payload",
            Type = "OrderPaid"
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhook-received")
        {
            Content = JsonContent.Create(payload)
        };
        if (received is not null)
        {
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-eshop-whtoken", received));
        }
        var response = await app.GetTestClient().SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreSequenceEqual(received ?? [], arrivedTokens!);

        var entry = logs.Entries.Single(e => e.Properties.Any(p => p.Key == "TokenSupplied"));
        Assert.AreEqual(supplied, entry.Properties.Single(p => p.Key == "TokenSupplied").Value);
        Assert.AreEqual(matched, entry.Properties.Single(p => p.Key == "TokenMatched").Value);
        Assert.AreEqual(validate, entry.Properties.Single(p => p.Key == "ValidateToken").Value);
        foreach (var secret in (received ?? []).Append(configured).OfType<string>())
        {
            Assert.DoesNotContain(secret, entry.Message);
            Assert.DoesNotContain(p => p.Value?.ToString()?.Contains(secret) == true, entry.Properties);
        }

        var stored = (await app.Services.GetRequiredService<HooksRepository>().GetAll()).ToList();
        if (expected == HttpStatusCode.OK)
        {
            var expectedToken = received is null ? null : string.Join(",", received);
            var hook = stored.Single();
            Assert.AreEqual(payload.Payload, hook.Data);
            Assert.AreEqual(payload.When, hook.When);
            Assert.AreEqual(expectedToken, hook.Token);

            var body = await response.Content.ReadFromJsonAsync<WebHookReceived>(TestContext.CancellationToken);
            Assert.IsNotNull(body);
            Assert.AreEqual(payload.Payload, body.Data);
            Assert.AreEqual(payload.When, body.When);
            Assert.AreEqual(expectedToken, body.Token);
        }
        else
        {
            Assert.IsEmpty(stored);
            Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        }
    }

    private sealed record LogEntry(string Message, List<KeyValuePair<string, object?>> Properties);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<LogEntry> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Capture(Entries);
        public void Dispose() { }

        private sealed class Capture(List<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var props = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList() ?? [];
                lock (entries) { entries.Add(new LogEntry(formatter(state, exception), props)); }
            }
        }
    }
}
