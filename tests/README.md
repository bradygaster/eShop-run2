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

## ClientApp tests

Run the MAUI client unit tests (requires the MAUI workloads installed on the host):

```bash
dotnet test --project tests/ClientApp.UnitTests/ClientApp.UnitTests.csproj --no-progress --output detailed
```

`IdentityServiceTests` runs the real Duende `OidcClient` against a handwritten in-memory HTTP backchannel that serves a synthetic discovery document and token responses (cached token, refresh success, refresh rejection). This covers token handling only; it does not exercise the browser sign-in flow or a real identity server.

Device smoke checklist (manual, against the development identity server on a supported device or emulator): browser sign-in and callback, authenticated access, token refresh after expiry, sign-out, and cancelled sign-in. Never record tokens or credentials in results.

## Catalog functional tests

`tests/Catalog.FunctionalTests` starts a fresh, throwaway PostgreSQL container from `pgvector/pgvector:0.8.7-pg15` (PostgreSQL major 15, pgvector 0.8.7). It only works on fresh storage:

- Before startup, the fixture refuses a resource that declares a mount or a non-session (persistent) container lifetime.
- It waits up to five minutes for PostgreSQL to become healthy and fails immediately if the container cannot start.
- Before the application migrates or seeds, it fails closed if the server has any user database or any user table in the default `postgres` database. It never writes to, deletes or prunes retained data.

The container's image reference, as reported by the orchestrator, is exposed as `CatalogApiFixture.ResolvedImage` and asserted by `FixtureRunsPinnedPgvectorImage`. That checks the requested reference, not a digest; `FreshDatabaseUsesPostgres15WithPgvector087` checks what actually ran (PostgreSQL major 15, `vector` 0.8.7). Tests clean up only the rows they create.

Prerequisite: a running container engine (for example Docker).

Run the full suite:

```bash
dotnet test --project tests/Catalog.FunctionalTests/Catalog.FunctionalTests.csproj --no-progress --output detailed
```

Coverage:
- `CatalogVectorTests` checks the PostgreSQL major version, the installed `vector` extension version, cosine distance operations, and API v1/v2 semantic ordering and pagination. A deterministic test `ICatalogAI` supplies the embeddings, so no embedding provider is needed.
- `CatalogFixtureSafetyTests` covers the storage guards and startup failure paths: mounted and persistent resources are rejected, an unstartable container fails promptly, and the health wait is bounded. `CatalogVectorTests` also checks that the empty-storage check rejects a server holding the fixture's own seeded data.
- The existing `CatalogApiTests` semantic test covers the no-AI fallback to name search.

The persistent AppHost database image is intentionally unchanged; moving it requires a separate data-preserving design.
