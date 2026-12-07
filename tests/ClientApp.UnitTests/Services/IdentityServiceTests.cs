using System.Net;
using System.Text;
using Duende.IdentityModel.OidcClient.Browser;
using eShop.ClientApp.Models.Token;
using eShop.ClientApp.Services.Identity;
using ClientApp.UnitTests.Mocks;
using IBrowser = Duende.IdentityModel.OidcClient.Browser.IBrowser;

namespace ClientApp.UnitTests.Services;

[TestClass]
public class IdentityServiceTests
{
    private const string Authority = "https://identity.test";

    [TestMethod]
    public async Task GetAuthToken_NoStoredToken_ReturnsEmpty()
    {
        var (service, _, handler) = CreateService(null);

        Assert.AreEqual(string.Empty, await service.GetAuthTokenAsync());
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task GetAuthToken_TokenOutsideRefreshWindow_ReturnsStoredToken()
    {
        var (service, _, handler) = CreateService(CreateToken("cached", DateTimeOffset.Now.AddHours(1)));

        Assert.AreEqual("cached", await service.GetAuthTokenAsync());
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task GetAuthToken_ExpiredToken_RefreshesAndPersistsNewToken()
    {
        var (service, settings, handler) = CreateService(CreateToken("old", DateTimeOffset.Now.AddMinutes(-1)));

        var token = await service.GetAuthTokenAsync();

        Assert.AreEqual("new-access", token);
        var stored = await settings.GetUserTokenAsync();
        Assert.AreEqual("new-access", stored!.AccessToken);
        Assert.AreEqual("new-refresh", stored.RefreshToken);
        Assert.IsTrue(handler.Requests.Any(r => r.StartsWith($"POST {Authority}/connect/token")));
        StringAssert.Contains(handler.TokenRequestBody, "grant_type=refresh_token");
        StringAssert.Contains(handler.TokenRequestBody, "refresh_token=stored-refresh");
    }

    [TestMethod]
    public async Task GetAuthToken_RefreshRejected_ReturnsEmptyAndKeepsStoredToken()
    {
        var (service, settings, handler) = CreateService(
            CreateToken("old", DateTimeOffset.Now.AddMinutes(-1)), refreshSucceeds: false);

        Assert.AreEqual(string.Empty, await service.GetAuthTokenAsync());
        Assert.AreEqual("old", (await settings.GetUserTokenAsync())!.AccessToken);
        Assert.IsTrue(handler.Requests.Any(r => r.StartsWith($"POST {Authority}/connect/token")));
    }

    private static UserToken CreateToken(string accessToken, DateTimeOffset expiresAt) =>
        new()
        {
            AccessToken = accessToken,
            IdToken = "stored-id",
            RefreshToken = "stored-refresh",
            ExpiresAt = expiresAt
        };

    private static (IdentityService Service, MockSettingsService Settings, FakeIdentityHandler Handler) CreateService(
        UserToken? token, bool refreshSucceeds = true)
    {
        var settings = new MockSettingsService
        {
            IdentityEndpointBase = Authority,
            ClientId = "maui",
            CallbackUri = "maui://authcallback"
        };
        settings.SetUserTokenAsync(token).GetAwaiter().GetResult();
        var handler = new FakeIdentityHandler(refreshSucceeds);

        return (new IdentityService(new UnexpectedBrowser(), settings, handler), settings, handler);
    }

    private sealed class UnexpectedBrowser : IBrowser
    {
        public Task<BrowserResult> InvokeAsync(BrowserOptions options, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Browser must not be used.");
    }

    private sealed class FakeIdentityHandler(bool refreshSucceeds) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string TokenRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add($"{request.Method} {url}");

            switch (url)
            {
                case $"{Authority}/.well-known/openid-configuration":
                    return Json($$"""
                        {
                          "issuer": "{{Authority}}",
                          "jwks_uri": "{{Authority}}/.well-known/jwks",
                          "authorization_endpoint": "{{Authority}}/connect/authorize",
                          "token_endpoint": "{{Authority}}/connect/token",
                          "userinfo_endpoint": "{{Authority}}/connect/userinfo",
                          "end_session_endpoint": "{{Authority}}/connect/endsession"
                        }
                        """);
                case $"{Authority}/.well-known/jwks":
                    return Json("""{ "keys": [] }""");
                case $"{Authority}/connect/token":
                    TokenRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                    return refreshSucceeds
                        ? Json("""
                            {
                              "access_token": "new-access",
                              "refresh_token": "new-refresh",
                              "token_type": "Bearer",
                              "expires_in": 3600
                            }
                            """)
                        : Json("""{ "error": "invalid_grant" }""", HttpStatusCode.BadRequest);
                default:
                    throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
            }
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
