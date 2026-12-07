# eShop Tests

This directory contains a collection of unit and functional tests for validating the behavior of various components in the eShop application.

**NOTE:** The functional tests use Aspire to start test containers (for example Redis and PostgreSQL), so they require a running OCI-compatible container runtime such as Docker or Podman.

## Server tests

`eShop.Web.slnf` includes the unit tests (`Basket.UnitTests`, `Ordering.UnitTests`, `Application.UnitTests`, `eShop.AppHost.UnitTests`) and the functional tests (`Basket.FunctionalTests`, `Catalog.FunctionalTests`, `Ordering.FunctionalTests`, `Webhooks.FunctionalTests`). Run them all from the repository root:

```bash
dotnet test --solution eShop.Web.slnf
```

The Playwright browser journeys live in [`e2e`](../e2e) rather than in this directory; see the [root README](../README.md#running-tests).

## ClientApp tests

Run the MAUI client unit tests (requires the MAUI workloads installed on the host):

```bash
dotnet test --project tests/ClientApp.UnitTests/ClientApp.UnitTests.csproj --no-progress --output detailed
```

`IdentityServiceTests` runs the real Duende `OidcClient` against a handwritten in-memory HTTP backchannel that serves a synthetic discovery document and token responses (cached token, refresh success, refresh rejection). This covers token handling only; it does not exercise the browser sign-in flow or a real identity server.

Device smoke checklist (manual, against the development identity server on a supported device or emulator): browser sign-in and callback, authenticated access, token refresh after expiry, sign-out, and cancelled sign-in. Never record tokens or credentials in results.
