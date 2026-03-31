# TrainerApp 🏃‍♂️🚴

**AI-powered training plan generator for runners and cyclists, integrated with Strava.**

> ### 🎨 100% Vibe Coded
>
> This entire project — every line of code, every Bicep template, every CSS rule — was built through **vibe coding** with [GitHub Copilot CLI](https://githubnext.com/projects/copilot-cli/) powered by **Claude Opus 4.6**. No code was written manually. The app was designed, implemented, debugged, and deployed entirely through natural language conversation with an AI pair programmer.
>
> This is a demonstration of what's possible when you combine a clear product vision with AI-assisted development — from zero to a fully deployed, Strava-integrated, AI-powered training platform in conversational iterations.

## Features

- **Strava Integration** — Connect your Strava account, auto-sync runs and rides
- **AI Training Plans** — GPT-powered periodized plans based on your fitness and goals
- **5 Research-Backed Methodologies** — Polarized, Pyramidal, Threshold, High Volume, Block Periodization
- **Mixed Sport Support** — Combined running + cycling plans
- **Multi-Language** — English and Hungarian (🇬🇧 / 🇭🇺)
- **AI Coach Explanation** — Personalized description of why your plan is structured the way it is

## Tech Stack

| Component | Technology |
|-----------|-----------|
| Frontend | Blazor Server (.NET 9) |
| Database | SQLite |
| AI | Azure OpenAI (GPT-4o-mini) |
| Auth | Strava OAuth 2.0 |
| Hosting | Azure App Service (Linux) |
| Secrets | Azure Key Vault |
| Monitoring | Application Insights |
| **Built With** | **GitHub Copilot CLI + Claude Opus 4.6** |

---

## Local Development

### Prerequisites

- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- [Strava API Application](https://www.strava.com/settings/api) (get Client ID and Secret)
- Azure OpenAI resource with a GPT model deployed

### Setup

```bash
# 1. Clone the repo
git clone <repo-url>
cd trainerapp

# 2. Set user secrets (never commit secrets!)
dotnet user-secrets set "Strava:ClientId" "<your-client-id>"
dotnet user-secrets set "Strava:ClientSecret" "<your-client-secret>"
dotnet user-secrets set "AzureOpenAI:Endpoint" "<your-endpoint>"
dotnet user-secrets set "AzureOpenAI:DeploymentName" "<your-deployment>"
dotnet user-secrets set "AzureOpenAI:ApiKey" "<your-api-key>"

# 3. Run
dotnet run --urls "http://localhost:5000"
```

Open http://localhost:5000 and click "Connect with Strava".

---

## Azure Deployment

### Architecture

```
┌──────────────────────────────────────┐
│         Azure App Service            │
│      (Linux, .NET 9, B1 SKU)         │
│   ┌──────────────────────────────┐   │
│   │    TrainerApp (Blazor)       │   │
│   │  - SignalR (WebSockets)      │   │
│   │  - SQLite on /home/data/     │   │
│   └──────────────────────────────┘   │
└──────────┬────────────┬──────────────┘
           │            │
    ┌──────▼──────┐ ┌───▼────────────┐
    │  Key Vault  │ │ App Insights   │
    │  (secrets)  │ │ (monitoring)   │
    └─────────────┘ └────────────────┘
           │
    ┌──────▼──────────────┐
    │  Azure AI Services  │
    │  (GPT-4o-mini)      │
    └─────────────────────┘
```

### Prerequisites

- [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) installed and logged in
- Azure subscription with permissions to create resources

### Step 1: Deploy Infrastructure (Bicep)

```bash
# Login to Azure
az login

# Deploy all resources — pass your Strava credentials
az deployment sub create \
  --location swedencentral \
  --template-file infra/main.bicep \
  --parameters infra/main.parameters.json \
  --parameters stravaClientId="<your-strava-client-id>" \
               stravaClientSecret="<your-strava-client-secret>"

# Optional: use a different region or resource group
#  --parameters location="westeurope"
#  --parameters resourceGroupName="my-existing-rg"

# Note the outputs:
#   APP_URL        → your app URL
#   RESOURCE_GROUP → resource group name
#   KEY_VAULT      → Key Vault name (all secrets auto-configured)
#   AI_ENDPOINT    → Azure OpenAI endpoint
#   AI_DEPLOYMENT  → gpt-5.4-mini
```

This creates and **fully configures**:
| Resource | Purpose |
|----------|---------|
| App Service Plan (B1 Linux) | Compute |
| App Service (.NET 9) | Web hosting with WebSockets |
| Azure AI Services (S0) | OpenAI GPT endpoint |
| GPT-5.4-mini deployment | AI model for plan generation |
| Key Vault | All 5 secrets auto-populated |
| Application Insights | Monitoring & logging |

**Zero manual secret configuration!** All secrets (Strava + OpenAI) are stored in Key Vault and referenced by the App Service automatically.

> **Re-running is safe:** Bicep is idempotent — existing resources are updated, nothing duplicated.

> **Resource Group:** Defaults to `rg-trainerapp-dev`. Pass `resourceGroupName` to use an existing one.

### Step 2: Deploy the Application

```bash
# Build and publish
dotnet publish -c Release -o ./publish

# Deploy to App Service (replace <app-name> with your app service name)
cd publish && zip -r ../deploy.zip . && cd ..
az webapp deploy \
  --resource-group rg-trainerapp-dev \
  --name <app-name> \
  --src-path deploy.zip \
  --type zip
```

### Step 3: Update Strava Redirect URI

Go to https://www.strava.com/settings/api and update the **Authorization Callback Domain** to your App Service URL (e.g., `trainerapp-dev-xxxxx.azurewebsites.net`).

### Step 4: Verify

Open the App Service URL from Step 1 output. You should see the TrainerApp landing page. Click "Connect with Strava" to start!

---

## Project Structure

```
trainerapp/
├── Data/                    # DbContext
├── Models/                  # Entity models (Goal, Workout, TrainingPlan, etc.)
├── Pages/                   # Blazor pages (Index, Goals, Plan, Activities)
├── Services/                # Business logic (StravaService, TrainingPlanGenerator, etc.)
├── Shared/                  # Layout, NavMenu
├── wwwroot/                 # Static files (CSS, manifest)
├── infra/                   # Bicep infrastructure templates
│   ├── main.bicep           # Entry point (subscription scope)
│   ├── main.parameters.json # Parameters
│   └── modules/
│       └── resources.bicep  # All Azure resources
├── .azure/
│   └── plan.md              # Deployment plan
├── Program.cs               # App startup, middleware, endpoints
└── appsettings.json         # Config (secrets via User Secrets / Key Vault)
```

## Strava API Rate Limits

| Limit | Value |
|-------|-------|
| Read requests / 15 min | 100 |
| Read requests / day | 1,000 |
| Activities per request | 200 (max) |

The app uses `after` timestamps for incremental sync and checks rate limit headers to avoid 429 errors.

## How This Was Built

This project was built entirely through **vibe coding** — a development approach where the developer describes what they want in natural language, and an AI assistant writes all the code.

**Tools used:**
- **[GitHub Copilot CLI](https://githubnext.com/projects/copilot-cli/)** — Terminal-based AI coding assistant
- **Claude Opus 4.6** — The AI model powering the code generation

**What "vibe coded" means here:**
- Every `.cs`, `.razor`, `.bicep`, `.json`, and `.css` file was generated by AI
- Architecture decisions, debugging, and refactoring were done through conversation
- The human provided the product vision, requirements, and feedback
- The AI wrote, tested, and iterated on all implementation details

## License

MIT License — see [LICENSE](LICENSE) for details.
