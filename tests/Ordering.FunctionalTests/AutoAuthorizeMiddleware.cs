namespace eShop.Ordering.FunctionalTests;

class AutoAuthorizeMiddleware
{
    public const string IDENTITY_ID = "9e3163b9-1ae6-4652-9dc6-7898ab7b7a00";

    private readonly RequestDelegate _next;

    public AutoAuthorizeMiddleware(RequestDelegate rd)
    {
        _next = rd;
    }

    public async Task Invoke(HttpContext httpContext)
    {
        var identity = new ClaimsIdentity("cookies");
        var userId = httpContext.Request.Headers.TryGetValue("x-test-user", out var user) && !string.IsNullOrEmpty(user)
            ? user.ToString()
            : IDENTITY_ID;

        identity.AddClaim(new Claim("sub", userId));
        identity.AddClaim(new Claim("unique_name", userId));
        identity.AddClaim(new Claim(ClaimTypes.Name, userId));

        httpContext.User.AddIdentity(identity);

        await _next.Invoke(httpContext);
    }
}
