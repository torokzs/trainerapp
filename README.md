# TrainerApp

A bilingual running and road-cycling race planner for completion and time goals. Pick an event, enter your **usual** training week and longest recent session, then set the time and days you can train **from now on**. These are different inputs. The app explains the recommended approach and its alternatives, then builds a dated calendar. On a phone, start with today's workout or page through the week; on desktop, use the same workouts in a weekly grid.

## What goes into a plan

- **Athlete-entered information only:** event distance/date, optional target time, previous result at that distance and climbing; usual weekly sessions and minutes, weeks of regular training and longest effort. No Strava autofill. Unknown history prompts for clarification rather than invented pace, power or heart-rate zones.
- The local planner chooses between easy endurance, pyramidal and polarized approaches. It distinguishes intensity distribution from volume, threshold workouts and block scheduling. See the [evidence, athlete-specific tradeoffs and study limitations (HU)](docs/felkeszulesi-modszerek.md). Feasibility cutoffs are conservative product guidelines, not validated predictions of readiness.
- The calendar respects available days, long/club days and a shared session/time budget across sports. A race is fixed to its event date even when it is not a usual training day. When no finish time is known, the event week is reserved rather than pretending to know its remaining time budget. Conflicting races require a priority decision. Completed workouts in a manual plan are kept when replanning; missed sessions are not doubled up.
- Foundry is optional and **off unless the athlete requests the note**. It receives a numeric, manually entered profile and the chosen methodology, not an athlete identifier, free-text goal name or activities. It explains the decision; it cannot set dates or override the calendar. No Foundry configuration is needed for plans.

## Strava and multiple athletes

Capacity approval allows additional athletes to authorize the same application; it does not share accounts, increase rate limits automatically or authorize AI use. Each athlete signs in independently and sees only their own activities. Activities are read on demand for display. The planner, dashboard and model evaluation do not consume them. See the [Strava API Policy](https://www.strava.com/legal/api_policy).

**Upgrading an existing database:** previous versions synced activities to SQLite and generated plans from them. New plans have `ManualBaseline` provenance; old plans are excluded from the diary and are never reused for AI or as an athlete baseline. The event editor asks before replacing a selected legacy plan and its workouts. Follow the [legacy data review and cleanup procedure](docs/strava-retention.md) for retained activity rows, derived plans, obsolete credentials and backups before rollout. Do not blanket-delete independently entered events or new manual plans. The repository changes do not perform a production deployment or an unreviewed purge.

## Run locally

Requires the .NET 9 SDK, SQLite (via EF Core) and a registered Strava application for sign-in. Set the callback for your local origin. Never put secrets in source control.

```powershell
dotnet user-secrets set "Strava:ClientId" "<client-id>"
dotnet user-secrets set "Strava:ClientSecret" "<client-secret>"
dotnet user-secrets set "Strava:RedirectUri" "http://localhost:5000/strava/callback"
dotnet run --urls "http://localhost:5000"
dotnet test tests/TrainerApp.Tests.csproj
```

For the optional coach, set `AzureOpenAI:Endpoint`, `AzureOpenAI:DeploymentName` (the **deployment** name, not a model family) and `AzureOpenAI:ApiKey` using user secrets or Key Vault. Hosting remains Blazor Server, .NET 9, SQLite and Azure App Service. The existing Bicep template in `infra` provisions its own deployment; don't redeploy it to select an already provisioned coach. Set the existing app's configuration/Key Vault reference deliberately when ready.

## Deploy to the dev App Service

`tools/deploy-dev.ps1` ships the committed code to the existing `ta-dev-api52kum` app in `rg-trainerapp-dev` without redeploying the Bicep template. It needs PowerShell 7.4+, Azure CLI, the .NET 9 SDK and a clean working tree.

```powershell
./tools/deploy-dev.ps1 -Tenant <tenant-id>   # -Dotnet <path> if dotnet is not the .NET 9 SDK; -UseDeviceCode in a headless shell
./tools/deploy-dev.ps1 -SmokeTestOnly
```

It runs the tests, publishes a Release build and signs in with a throwaway Azure CLI profile that is signed out and deleted afterwards. It stops unless the database lives under `/home` outside `wwwroot`, copies it through Kudu to `<database>.bak-<timestamp>` next to it, zip-deploys, then checks the public pages and the Strava redirect. The restart signs everyone out. The backup holds the same personal and legacy Strava data as the database: keep it restricted, delete it when it is no longer needed and include it in the [legacy data review](docs/strava-retention.md). `-SkipBackup` deploys without a copy.

## Foundry comparison

The [live pilot and paired controls (HU)](docs/foundry-osszevetes.md) used synthetic profiles only. Astra met every mandatory check on 6/6 first-week cases, the router on 5/6. The router was faster; labelling *usual workload* separately from *available time* resolved its observed error. This was not a clinical trial or a full-season model evaluation. No production model was switched.

To repeat the bounded pilot against deployments you control, sign into your intended Azure tenant first. Each run issues billable requests. The script does not read the app database.

```powershell
$env:FOUNDRY_EVAL_TOKEN = az account get-access-token --resource https://cognitiveservices.azure.com --query accessToken -o tsv
node tools/foundry-pilot.mjs https://YOUR-RESOURCE.cognitiveservices.azure.com
node tools/foundry-pilot.mjs https://YOUR-RESOURCE.cognitiveservices.azure.com ride-control
node tools/foundry-pilot.mjs https://YOUR-RESOURCE.cognitiveservices.azure.com cycles
Remove-Item Env:FOUNDRY_EVAL_TOKEN
```

`ROUTER_DEPLOYMENT` and `ASTRA_DEPLOYMENT` override names. Optionally set `EVAL_REPORT` to a separate local JSON output path per run for offline review. Before changing the production deployment, compare repeated full cycles and mixed events in both languages, actual billing rates, latency and blind coach review. Protect hard calendar constraints independently of prose quality.
