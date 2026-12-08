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

### Order cancellation ownership

`Ordering.UnitTests` (`OrdersWebApiTest`) covers the cancel endpoint's authorization
outcomes, request-ID precedence, no dispatch on rejection and unexpected lookup
failures. `Ordering.FunctionalTests` (`OrderCancellationTests`) uses real PostgreSQL
to cover ownership, matching 404 responses, missing/blank subjects, request-ID
persistence, owner replay, rejection of a different buyer replaying the owner's
request ID, a stale-state race (order becomes Paid after the ownership check) and
payment-failure cancellation without an HTTP identity, asserting domain events and
outbox entries. Use the focused commands above; broker delivery is not covered.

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
when a subscription is created) omits URLs and tokens from its two Information
messages: "Sending the OPTIONS grant check" reports `TokenSupplied`, and
"Grant check response code" reports `StatusCode`, `TokenSupplied` and `TokenMatched`.
This does not apply to all service logs: the cross-origin rejection warning still
logs the hook and grant URLs. [`GrantUrlTesterServiceTests`](Application.UnitTests/GrantUrlTesterServiceTests.cs)
covers matching, mismatching, missing and empty tokens, checks the same-origin
grant-check logs for URL and token disclosure, and confirms the `OPTIONS` request
still carries the original URL and `X-eshop-whtoken` header. The cross-origin case
checks rejection without sending, not log redaction. These tests run in the same
command as above.

## ClientApp tests

Run the MAUI client unit tests (requires the MAUI workloads installed on the host):

```bash
dotnet test --project tests/ClientApp.UnitTests/ClientApp.UnitTests.csproj --no-progress --output detailed
```

`IdentityServiceTests` runs the real Duende `OidcClient` against a handwritten in-memory HTTP backchannel that serves a synthetic discovery document and token responses (cached token, refresh success, refresh rejection). This covers token handling only; it does not exercise the browser sign-in flow or a real identity server.

Device smoke checklist (manual, against the development identity server on a supported device or emulator): browser sign-in and callback, authenticated access, token refresh after expiry, sign-out, and cancelled sign-in. Never record tokens or credentials in results.

## Catalog functional tests

The Catalog fixture uses `pgvector/pgvector:0.8.7-pg15` (PostgreSQL major 15,
vector extension 0.8.7). Use the SDK selected by `global.json` and a running
OCI-compatible container engine:

```bash
dotnet test --project tests/Catalog.FunctionalTests/Catalog.FunctionalTests.csproj --no-progress --output detailed
```

The fixture places PostgreSQL's data directory at a unique path in the container's
writable layer, outside the image's default volume. It uses the Docker or Podman CLI
to verify that the image-created volume is anonymous and exclusive to the fixture,
and verifies that the volume is empty. Before application migration or seeding, it
checks the effective mounts, rejects persistent or mounted data storage, unexpected
databases (including custom templates), non-default template settings, and user
relations in `postgres` and both templates. To inspect the normally
non-connectable `template0` without changing it, the fixture copies it into a uniquely
named database on the verified disposable layer. The fixture tracks these probe
databases and leaves their cleanup to its session container. Startup/health checks
have a five-minute deadline and fail promptly for unavailable resources. Cleanup owns
only the fixture's session container and successfully created test rows; retained data
is never deleted or reseeded. The orchestrator-reported image reference is checked,
not an immutable digest. Database tests observe the server/extension versions and
known 384-dimensional cosine operations.

The shared host disables AI explicitly. Derived hosts use deterministic embeddings,
check that seed rows are neither duplicated nor re-embedded, and exercise both API
versions with near IDs greater than far IDs, including one-item pagination and
debug/normal query branches. Names do not match the query, so the existing no-AI
name-fallback tests cannot substitute for vector coverage. These synthetic vectors
do not test a real embedding provider or model quality.

The persistent AppHost and its existing data are unchanged.
