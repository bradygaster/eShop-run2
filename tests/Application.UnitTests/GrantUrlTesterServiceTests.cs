using System.Net;
using eShop.WebhookClient.Endpoints;
using eShop.WebhookClient.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Webhooks.API.Services;

namespace eShop.Application.UnitTests;

[TestClass]
public class GrantUrlTesterServiceTests
{
    private const string HookUrl = "https://receiver.example/hooks/orders";
    private const string SuppliedToken = "supplied-token-sentinel-7f3a";
    private const string EchoedToken = "echoed-token-sentinel-91cd";
    private const string GrantUrl = "https://receiver.example/check?whtoken=" + SuppliedToken;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(SuppliedToken, HttpStatusCode.OK, SuppliedToken, true, true, true, DisplayName = "matching echo")]
    [DataRow(SuppliedToken, HttpStatusCode.OK, EchoedToken, false, true, false, DisplayName = "mismatching echo")]
    [DataRow(SuppliedToken, HttpStatusCode.OK, null, false, true, false, DisplayName = "missing echo")]
    [DataRow(SuppliedToken, HttpStatusCode.BadRequest, SuppliedToken, false, true, true, DisplayName = "unsuccessful status with matching echo")]
    [DataRow("", HttpStatusCode.OK, null, true, false, true, DisplayName = "empty token with missing echo")]
    public async Task GrantCheckRedactsDiagnosticsAndPreservesRequest(string token, HttpStatusCode status, string? echo, bool expected, bool supplied, bool matched)
    {
        var handler = new RecordingHandler(status, echo);
        var logger = new CapturingLogger();
        var service = new GrantUrlTesterService(FactoryFor(() => new HttpClient(handler)), logger);

        var result = await service.TestGrantUrl(HookUrl, GrantUrl, token);

        Assert.AreEqual(expected, result);
        Assert.AreEqual(HttpMethod.Options, handler.Method);
        Assert.AreEqual(new Uri(GrantUrl).AbsoluteUri, handler.RequestUri!.AbsoluteUri);
        Assert.AreEqual(new Uri(GrantUrl).Query, handler.RequestUri.Query);
        Assert.AreSequenceEqual(new[] { token }, handler.ForwardedTokens);

        var (sending, response) = GrantEvents(logger);
        Assert.AreEqual(supplied, Property(sending, "TokenSupplied"));
        Assert.AreEqual(supplied, Property(response, "TokenSupplied"));
        Assert.AreEqual(matched, Property(response, "TokenMatched"));
        Assert.AreEqual(status, Property(response, "StatusCode"));

        AssertRedacted(logger.Entries, GrantUrl, SuppliedToken, EchoedToken);
    }

    [TestMethod]
    public async Task CrossOriginGrantUrlIsRejectedWithoutSending()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, SuppliedToken);
        var service = new GrantUrlTesterService(FactoryFor(() => new HttpClient(handler)), new CapturingLogger());

        var result = await service.TestGrantUrl(HookUrl, "https://other.example/check?whtoken=" + SuppliedToken, SuppliedToken);

        Assert.IsFalse(result);
        Assert.IsNull(handler.Method);
    }

    [TestMethod]
    [DataRow("expected-receiver-token-5b21", true, true, DisplayName = "accepted credential")]
    [DataRow("wrong-receiver-token-c044", false, false, DisplayName = "rejected credential")]
    public async Task GrantCheckInteroperatesWithWebhookClientCheckEndpoint(string token, bool expected, bool matched)
    {
        const string configuredToken = "expected-receiver-token-5b21";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["ValidateToken"] = "true";
        builder.Configuration["WebhookClientOptions:Token"] = configuredToken;
        builder.Services.AddSingleton<HooksRepository>();
        await using var app = builder.Build();
        app.MapWebhookEndpoints();
        await app.StartAsync(TestContext.CancellationToken);

        var logger = new CapturingLogger();
        var service = new GrantUrlTesterService(FactoryFor(() => app.GetTestClient()), logger);
        var grantUrl = "http://localhost/check?whtoken=" + token;

        var result = await service.TestGrantUrl("http://localhost/webhook-received", grantUrl, token);

        Assert.AreEqual(expected, result);
        var (_, response) = GrantEvents(logger);
        Assert.IsTrue((bool)Property(response, "TokenSupplied")!);
        Assert.AreEqual(matched, Property(response, "TokenMatched"));
        Assert.AreEqual(expected ? HttpStatusCode.OK : HttpStatusCode.BadRequest, Property(response, "StatusCode"));
        AssertRedacted(logger.Entries, grantUrl, token, configuredToken);
    }

    private static IHttpClientFactory FactoryFor(Func<HttpClient> create)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => create());
        return factory;
    }

    private static (LogEntry Sending, LogEntry Response) GrantEvents(CapturingLogger logger)
    {
        var sending = logger.Entries.Single(e => e.Level == LogLevel.Information && e.Message.StartsWith("Sending the OPTIONS grant check", StringComparison.Ordinal));
        var response = logger.Entries.Single(e => e.Level == LogLevel.Information && e.Message.StartsWith("Grant check response code", StringComparison.Ordinal));
        return (sending, response);
    }

    private static object? Property(LogEntry entry, string name) => entry.Properties.Single(p => p.Key == name).Value;

    private static void AssertRedacted(IEnumerable<LogEntry> entries, params string[] secrets)
    {
        foreach (var entry in entries)
        {
            foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s)))
            {
                Assert.DoesNotContain(secret, entry.Message);
                Assert.DoesNotContain(p => p.Value?.ToString()?.Contains(secret) == true, entry.Properties);
            }
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, List<KeyValuePair<string, object?>> Properties);

    private sealed class CapturingLogger : ILogger<IGrantUrlTesterService>
    {
        public List<LogEntry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var props = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList() ?? [];
            lock (Entries) { Entries.Add(new LogEntry(logLevel, formatter(state, exception), props)); }
        }
    }

    private sealed class RecordingHandler(HttpStatusCode status, string? echo) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string[] ForwardedTokens { get; private set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            ForwardedTokens = request.Headers.TryGetValues("X-eshop-whtoken", out var values) ? values.ToArray() : [];

            var response = new HttpResponseMessage(status);
            if (echo is not null)
            {
                response.Headers.Add("X-eshop-whtoken", echo);
            }
            return Task.FromResult(response);
        }
    }
}
