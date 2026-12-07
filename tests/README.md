# eShop Tests

This directory contains a collection of unit and functional tests for validating the behavior of various components in the eShop application.

**NOTE:** Functional tests in this leverage the Aspire host to spin up test containers and require that Docker be running as a pre-requisite.

## ClientApp tests

Run the MAUI client unit tests (requires the MAUI workloads installed on the host):

```bash
dotnet test --project tests/ClientApp.UnitTests/ClientApp.UnitTests.csproj --no-progress --output detailed
```

`IdentityServiceTests` runs the real Duende `OidcClient` against a handwritten in-memory HTTP backchannel that serves a synthetic discovery document and token responses (cached token, refresh success, refresh rejection). This covers token handling only; it does not exercise the browser sign-in flow or a real identity server.

Device smoke checklist (manual, against the development identity server on a supported device or emulator): browser sign-in and callback, authenticated access, token refresh after expiry, sign-out, and cancelled sign-in. Never record tokens or credentials in results.

## Catalog functional tests

`tests/Catalog.FunctionalTests` starts a fresh, throwaway PostgreSQL container from `pgvector/pgvector:0.8.7-pg15` (PostgreSQL major 15, pgvector 0.8.7). The fixture waits for PostgreSQL to be healthy before checking storage. Before the application migrates or seeds, the fixture verifies the newly created server has no pre-existing user databases and fails the run otherwise; it never operates on retained data. The resolved image (registry, name, tag) is exposed as `CatalogApiFixture.ResolvedImage`. Tests clean up only the rows they create.

Prerequisite: a running container engine (for example Docker).

Run the full suite:

```bash
dotnet test --project tests/Catalog.FunctionalTests/Catalog.FunctionalTests.csproj --no-progress --output detailed
```

Coverage:
- `CatalogVectorTests` checks the PostgreSQL major version, the installed `vector` extension version, cosine distance operations, and API v1/v2 semantic ordering and pagination. A deterministic test `ICatalogAI` supplies the embeddings, so no embedding provider is needed.
- The existing `CatalogApiTests` semantic test covers the no-AI fallback to name search.

The persistent AppHost database image is intentionally unchanged; moving it requires a separate data-preserving design.
