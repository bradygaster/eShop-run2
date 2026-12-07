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

        var userName = httpContext.Request.Headers.TryGetValue("x-test-name", out var name)
            ? name.ToString()
            : userId;
        var subject = ClaimValue("x-test-subject-mode", userId);
        userName = ClaimValue("x-test-name-mode", userName);
        if (subject != null)
        {
            identity.AddClaim(new Claim("sub", subject));
        }
        if (userName != null)
        {
            identity.AddClaim(new Claim("unique_name", userName));
            identity.AddClaim(new Claim(ClaimTypes.Name, userName));
        }

        httpContext.User = new ClaimsPrincipal(identity);

        await _next.Invoke(httpContext);

        string ClaimValue(string header, string defaultValue) => httpContext.Request.Headers[header].ToString() switch
        {
            "missing" => null,
            "empty" => "",
            "whitespace" => " \t ",
            _ => defaultValue
        };
    }
}
