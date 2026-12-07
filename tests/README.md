# eShop Tests

This directory contains a collection of unit and functional tests for validating the behavior of various components in the eShop application.

**NOTE:** The functional tests use Aspire to start test containers (for example Redis and PostgreSQL), so they require a running OCI-compatible container runtime such as Docker or Podman.

## Server tests

`eShop.Web.slnf` includes the unit tests (`Basket.UnitTests`, `Ordering.UnitTests`, `Application.UnitTests`, `eShop.AppHost.UnitTests`) and the functional tests (`Basket.FunctionalTests`, `Catalog.FunctionalTests`, `Ordering.FunctionalTests`, `Webhooks.FunctionalTests`). Run them all from the repository root:

```bash
dotnet test --solution eShop.Web.slnf
```

The Playwright browser journeys live in [`e2e`](../e2e) rather than in this directory; see the [root README](../README.md#running-tests).

### Ordering error handling

Run the focused Ordering suites from the repository root:

```bash
dotnet test --project tests/Ordering.UnitTests/Ordering.UnitTests.csproj
dotnet test --project tests/Ordering.FunctionalTests/Ordering.FunctionalTests.csproj
```

Use the SDK selected by `global.json`, with package restore access. Functional tests
require Docker or another OCI-compatible runtime for the existing PostgreSQL and
Identity resources, plus permission to bind a local loopback port. The unexpected
query failure regression uses a real Production Kestrel server on a dynamic port
and requires HTTP 500 with an exception-bearing server error log. The ownership
regressions still use the real query and PostgreSQL.

Unexpected single-order query failures intentionally change from 404 to 500;
missing and non-owned orders remain 404. Successful payloads, authentication and
API versioning are unchanged; no error response body format is guaranteed.

### Webhook receiver diagnostics

Run the application unit tests from the repository root:

```bash
dotnet test --project tests/Application.UnitTests/Application.UnitTests.csproj
```

[`WebhookClientTests`](Application.UnitTests/WebhookClientTests.cs) exercises the
receiver with an in-memory ASP.NET Core test server; these tests do not require
containers. The `/webhook-received` diagnostic logs `TokenSupplied`, `TokenMatched`
and `ValidateToken` booleans instead of the received or configured token.
`TokenMatched` reports the existing token comparison, not whether the request was
accepted: a mismatch is still accepted when validation is disabled.

The regression cases cover matching, mismatching and missing tokens with validation
enabled or disabled, plus multiple header values. They check the diagnostic message
and structured properties for token disclosure, HTTP status codes, accepted response
and stored payloads, and empty rejection bodies with no stored hook.
This redaction applies to the diagnostic log only; accepted response payloads and
stored hooks still retain their existing `Token` field.

The webhook grant check (`GrantUrlTesterService`, which sends the `OPTIONS` request
when a subscription is created) follows the same rule. Its two log messages report
`TokenSupplied`, `TokenMatched` and the response `StatusCode` instead of the grant URL
or the supplied and echoed tokens. [`GrantUrlTesterServiceTests`](Application.UnitTests/GrantUrlTesterServiceTests.cs)
covers matching, mismatching, missing and empty tokens, checks that neither the URL nor
any token appears in the log, and confirms the `OPTIONS` request still carries the
original URL and `X-eshop-whtoken` header; it runs in the same command as above.

## ClientApp tests

Run the MAUI client unit tests (requires the MAUI workloads installed on the host):

```bash
dotnet test --project tests/ClientApp.UnitTests/ClientApp.UnitTests.csproj --no-progress --output detailed
```

`IdentityServiceTests` runs the real Duende `OidcClient` against a handwritten in-memory HTTP backchannel that serves a synthetic discovery document and token responses (cached token, refresh success, refresh rejection). This covers token handling only; it does not exercise the browser sign-in flow or a real identity server.

Device smoke checklist (manual, against the development identity server on a supported device or emulator): browser sign-in and callback, authenticated access, token refresh after expiry, sign-out, and cancelled sign-in. Never record tokens or credentials in results.
