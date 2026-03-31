# Azure Deployment Plan — TrainerApp

## Status: Ready for Validation

## Application Summary
- **Type**: Blazor Server (.NET 9) web application
- **Purpose**: AI-powered training plan generator with Strava integration
- **Database**: SQLite (file-based, persisted on App Service `/home` directory)
- **External Services**: Strava API (OAuth), Azure OpenAI (AI plan generation)
- **Auth**: Strava OAuth (cookie-based sessions)

## Architecture

```
┌─────────────────────────────────────┐
│         Azure App Service           │
│     (Linux, .NET 9, B1 SKU)         │
│  ┌───────────────────────────────┐  │
│  │     TrainerApp (Blazor)       │  │
│  │  - SignalR (Blazor Server)    │  │
│  │  - SQLite on /home/data/     │  │
│  └───────────────────────────────┘  │
└──────────┬──────────────┬───────────┘
           │              │
    ┌──────▼──────┐ ┌─────▼──────────┐
    │  Key Vault  │ │ App Insights   │
    │  (secrets)  │ │ (monitoring)   │
    └─────────────┘ └────────────────┘
           │
    External APIs:
    - Strava API (OAuth + activities)
    - Azure OpenAI (plan generation)
```

## Azure Services

| Service | SKU | Purpose |
|---------|-----|---------|
| App Service Plan | B1 (Linux) | Compute hosting |
| App Service | .NET 9 | Web app hosting |
| Azure AI Services | S0 (OpenAI) | GPT model hosting |
| GPT-4o-mini deployment | GlobalStandard | AI plan generation |
| Key Vault | Standard | Strava secrets |
| Application Insights | Free tier | Monitoring, logging |
| Log Analytics Workspace | Free tier | Log storage |

## Infrastructure (Bicep)

| File | Purpose |
|------|---------|
| `infra/main.bicep` | Entry point (subscription scope) |
| `infra/main.parameters.json` | Parameters (environment, location) |
| `infra/modules/resources.bicep` | All Azure resources |

## Deployment Steps

1. ✅ Create Bicep templates
2. ⬜ Deploy infrastructure: `az deployment sub create` with Strava params  
   → Auto-provisions ALL resources (App Service, AI Services, Key Vault, App Insights)  
   → Auto-populates ALL Key Vault secrets (OpenAI + Strava)  
   → Zero manual secret configuration needed
3. ⬜ Deploy app: `az webapp deploy`
4. ⬜ Update Strava OAuth redirect URI to match App Service URL
5. ⬜ Later: GitHub Actions CI/CD pipeline

## Notes
- SQLite persists on `/home/data/` which is durable on App Service Linux
- Key Vault stores Strava + Azure OpenAI secrets via Key Vault references
- App Service uses system-assigned managed identity to access Key Vault
- HTTPS enforced, WebSocket enabled (required for Blazor Server SignalR)
