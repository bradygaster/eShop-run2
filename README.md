# eShop Reference Application - "AdventureWorks"

A reference .NET application implementing an e-commerce website using a services-based architecture with [Aspire](https://aspire.dev/).

![eShop Reference Application architecture diagram](img/eshop_architecture.png)

![eShop homepage screenshot](img/eshop_homepage.png)

## Getting Started

This version of eShop is based on .NET 11.

Previous eShop versions:

* [.NET 8](https://github.com/dotnet/eShop/tree/release/8.0)

### Prerequisites

1. Install a [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) that satisfies [`global.json`](global.json).
2. Install the [Aspire CLI](https://aspire.dev/get-started/install-cli/) and verify that it is available:

    ```console
    aspire --version
    ```

3. Install and start an OCI-compatible container runtime. [Docker Desktop](https://www.docker.com/products/docker-desktop/) is the recommended default. [Podman](https://podman.io/docs/installation) is also supported; follow the [Aspire prerequisites](https://aspire.dev/get-started/prerequisites/) to configure it.
4. Clone the repository:

    ```console
    git clone https://github.com/bradygaster/eShop-run2.git
    cd eShop-run2
    ```

No separate Aspire workload or Visual Studio component is required; the AppHost SDK and hosting integrations are referenced by the projects in this repository.

#### Optional IDE setup

- [Visual Studio](https://visualstudio.microsoft.com/vs/) with the `ASP.NET and web development` workload.
- [Visual Studio Code with C# Dev Kit](https://code.visualstudio.com/docs/csharp/get-started) and the [Aspire extension](https://aspire.dev/get-started/aspire-vscode-extension/).
- The [.NET MAUI workload](https://learn.microsoft.com/dotnet/maui/get-started/installation) if you want to run the client apps.

### Running the solution

> [!WARNING]
> Ensure that your container runtime is running before starting eShop.

#### From the terminal

From the repository root, run:

```console
aspire run
```

The root [`aspire.config.json`](aspire.config.json) selects `src/eShop.AppHost/eShop.AppHost.csproj`, avoiding ambiguity with the test AppHosts in the repository. When startup completes, the CLI prints a dashboard URL similar to:

```text
Dashboard: https://localhost:<port>/login?t=<token>
```

Press <kbd>Ctrl</kbd>+<kbd>C</kbd> to stop the AppHost. See the [`aspire run` command](https://aspire.dev/reference/cli/commands/aspire-run/) for additional options.

To run the AppHost in the background instead:

```console
aspire start
aspire ps
```

When you are finished, run `aspire stop`. See the [`aspire start` command](https://aspire.dev/reference/cli/commands/aspire-start/) for details.

#### From Visual Studio

1. Open `eShop.Web.slnf`.
2. Set `src/eShop.AppHost/eShop.AppHost.csproj` as the startup project.
3. Press <kbd>Ctrl</kbd>+<kbd>F5</kbd> to start eShop and open the Aspire dashboard.

### Running tests

Run the server tests:

```powershell
dotnet test --solution eShop.Web.slnf
```

Run the Playwright browser journeys. Playwright starts the AppHost automatically, so ensure your container runtime is running first.

Install [Node.js LTS](https://nodejs.org/en/download) (which includes npm) before running the browser-test commands below. The locked Playwright packages require Node.js 20 or newer; the [browser-test workflow](.github/workflows/playwright.yml) uses Node.js LTS. Node.js is not required for the server tests above.

The login setup signs in as a seeded user, so set `USERNAME1` and `PASSWORD` first. You can also put them in a `.env` file at the repository root, which `playwright.config.ts` loads and `.gitignore` excludes. CI additionally sets `ESHOP_USE_HTTP_ENDPOINTS=1` so the AppHost uses HTTP endpoints.

```powershell
$env:USERNAME1 = "bob"
$env:PASSWORD = 'Pass123$'
$env:ESHOP_USE_HTTP_ENDPOINTS = "1"
npm ci
npx playwright install chromium
npm run test:e2e
```

On [supported Ubuntu/Debian Linux hosts](https://playwright.dev/docs/intro#system-requirements), replace `npx playwright install chromium` above with the following command to install Chromium's system dependencies as well, matching the [browser-test workflow](.github/workflows/playwright.yml). Installing OS packages may require elevated privileges.

```console
npx playwright install --with-deps chromium
```

On other Linux distributions, such as Fedora, `--with-deps` cannot install the required packages because it uses `apt-get`. Run these browser-test steps in a supported Ubuntu/Debian virtual machine with the repository's prerequisites installed instead.

### Reading orders

`GET /api/orders/{orderId}?api-version=1.0` returns an order only when its buyer
identity matches the authenticated caller's `sub`. A missing order and an order
belonging to another buyer both return HTTP 404. `GET /api/orders?api-version=1.0`
also lists only the caller's orders. The Ordering API does not assume a default
version, so requests must include `api-version=1.0`.

The single-order endpoint maps any `KeyNotFoundException` from the order query or
identity lookup to HTTP 404. Other exceptions propagate as server errors (HTTP 500);
clients should not interpret those failures as a missing order. No error response
body format is guaranteed. See the [Ordering test guidance](tests/README.md#ordering-error-handling)
for the ownership and error-handling regression coverage.

### Cancelling orders

`PUT /api/orders/cancel?api-version=1.0` cancels an order only for the buyer who
owns it; ownership is checked against the caller's `sub` before the cancellation
command is dispatched. A nonexistent order, an order owned by another buyer, and a
missing, empty or whitespace `sub` all return the same HTTP 404. This intentionally
changes the previous 500 for a nonexistent order. An empty `x-requestid` still
returns HTTP 400 first, and rejected requests do not record the request ID or change
the order. Other lookup failures propagate as server errors. The request body and
header are unchanged, and the internal payment-failure cancellation is unaffected.

### Order creation identity

For both WebApp and MAUI, `POST /api/orders?api-version=1.0` keeps the existing request contract:
`UserId` and `UserName` are accepted but ignored, and `Buyer` remains unchanged and unused.
The authenticated caller's `sub` identifies the buyer; the principal's name supplies
the name for a fresh buyer, falling back only to the trusted subject if the name is
absent or blank. Existing buyer names are retained, so a fresh buyer's name may
differ from the body display name. Body/caller mismatches are not rejected.

Requests require authentication, an explicit API version and an `x-requestid`
header containing a non-empty GUID. The all-zero GUID returns HTTP 400 before
the subject is validated.

After the existing `x-requestid` validation, a missing, empty or whitespace subject
returns HTTP 400 without creating a buyer, order or outbox event. WebApp and MAUI
can continue sending their existing payloads; neither client needs a contract change.

### Optional: AI Chatbot with Microsoft Foundry

This option provisions a Microsoft Foundry resource during local development, so first authenticate to Azure and configure the subscription and location:

```powershell
az login
aspire secret set "Azure:SubscriptionId" "<subscription-id>"
aspire secret set "Azure:Location" "eastus"
```

Then enable Foundry and start eShop:

```powershell
$env:UseFoundry = "true"
aspire run
```

Aspire provisions the `gpt-4.1-mini` and `text-embedding-3-small` deployments and injects their connection information into the consuming projects. The Foundry hosting integration currently uses a preview package. See [local Azure provisioning](https://aspire.dev/integrations/cloud/azure/local-provisioning/) and the [Microsoft Foundry hosting integration](https://aspire.dev/integrations/cloud/azure/azure-ai-foundry/azure-ai-foundry-host/) for details.

### Deploy to Azure Container Apps

The AppHost is already configured with an Azure Container Apps environment, so the Aspire CLI can deploy directly from the application model. See the [Aspire Azure Container Apps deployment guide](https://aspire.dev/deployment/azure/container-apps/) for details.

> [!WARNING]
> This sample deploys PostgreSQL, Redis, and RabbitMQ as containers in Azure Container Apps. This configuration is intended for evaluation and demonstrations, not production data.

Prerequisites:

- The prerequisites listed above, including a running container runtime.
- The [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli), an active Azure subscription, and permission to create resources.

Sign in, optionally preview the deployment pipeline, and deploy:

```console
az login
aspire deploy --list-steps
aspire deploy
```

For local interactive use, `aspire deploy` prompts for missing Azure settings. For non-interactive use, provide them explicitly:

```powershell
$env:Azure__SubscriptionId = "<subscription-id>"
$env:Azure__Location = "eastus"
$env:Azure__ResourceGroup = "rg-eshop-demo"
aspire deploy --non-interactive
```

Use [`aspire publish`](https://aspire.dev/reference/cli/commands/aspire-publish/) when you need deployment artifacts for inspection or another deployment tool. Running it first is not required: `aspire deploy` invokes the deployment pipeline and its dependencies directly rather than consuming an earlier publish output.

When you no longer need the deployment, run [`aspire destroy`](https://aspire.dev/reference/cli/commands/aspire-destroy/). This deletes the entire configured resource group, including resources that Aspire did not create, so review the target carefully before confirming.

## Contributing

For more information on contributing to this repo, read [the contribution documentation](./CONTRIBUTING.md) and [the Code of Conduct](CODE-OF-CONDUCT.md).

### Sample data

The sample catalog data is defined in [catalog.json](src/Catalog.API/Setup/catalog.json). Those product names, descriptions, and brand names are fictional and were generated using [GPT-35-Turbo](https://learn.microsoft.com/en-us/azure/ai-services/openai/how-to/chatgpt), and the corresponding [product images](src/Catalog.API/Pics) were generated using [DALL·E 3](https://openai.com/dall-e-3).

## eShop on Azure

For a version of this app configured for deployment on Azure, please view [the eShop on Azure](https://github.com/Azure-Samples/eShopOnAzure) repo.
