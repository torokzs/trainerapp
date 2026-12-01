# TrainerApp

A bilingual running and road-cycling race planner for completion and time goals. The home page is the training calendar (`/`, also `/plan`). Without a saved plan it shows which inputs are saved and links to the next missing step. Pick a race, confirm your **usual** training week, set the days and time you can train **from now on**, then choose your training method. Once saved, the calendar opens on the current week, even on rest days.

## What goes into a plan

The future **weekly time limit is optional**. Leaving it blank recalculates a ceiling from the selected sports’ confirmed baselines, long-session needs, race duration (if known) and retained cross-training. It is not a first-week target. Entering a number makes it a hard cap. Each method shows its effort pattern and any unmet eligibility conditions. When fixed sessions prevent a full calendar, the athlete can try an undoable adjustment: preserve as many days as possible, shorten sessions if that suffices, and validate the whole calendar without touching training history.

Age, sex and weight are not required for this effort-based calendar. It does not provide medical clearance, nutritional targets or individual heart-rate/power zones. A runner accustomed to two runs can redistribute training across a third available day on a half- or full-marathon build after four planned weeks with long and shorter runs, if the baseline is at least eight regular weeks and 90 minutes per week. This planner rule is not a clinical threshold. Changing the goal or reviewed schedule requires rebuilding before the old calendar or coach assessment is presented as current; recorded workouts survive regeneration.

- **Strava history plus athlete input:** the planner checks 32 weeks (224 days) for sport-specific consistency. Usual weekly time and frequency still come from the last 4 weeks, the longest effort from 6, and recurring sessions from 8. The athlete confirms or overrides the prefill and supplies the event distance/date, optional target time, previous result and climbing. Without recent sessions in that sport, fields stay empty rather than inferring current fitness from an old peak.
- The local planner chooses between easy endurance, pyramidal and polarized approaches. It distinguishes intensity distribution from volume, threshold workouts and block scheduling. See the [evidence, athlete-specific tradeoffs and study limitations (HU)](docs/felkeszulesi-modszerek.md). Feasibility cutoffs are conservative product guidelines, not validated predictions of readiness.
- The calendar respects available days, long/club days and a shared session/time budget across sports. A race is fixed to its event date even when it is not a usual training day. When no finish time is known, the event week is reserved rather than pretending to know its remaining time budget. Conflicting races require a priority decision. Completed workouts in a manual plan are kept when replanning; missed sessions are not doubled up.
- The menu links to Calendar, Activities, Set a goal, Training method, and Account (signed in). The dedicated method screen (`/goals/method`) checks prerequisites, lists the recommended method and alternatives, and previews the chosen method against the actual calendar. The season profile and AI assessment sit below the week. Athletes can request a fresh assessment of a current plan without changing workouts; the model distinguishes recent aggregate training from sessions actually marked complete. Session time measures duration, not physiological load; race duration and other sports are excluded from the race-sport chart.
- If an otherwise valid single-event calendar cannot fit its minimum long rehearsal before taper, the preview explains the actual shortfall. The athlete may change the inputs or explicitly save **only the opening block** (up to 28 days, ending before taper). This is not a full race plan: the race goal and date stay unchanged, no race is scheduled in the block, and other validation or scheduling failures are not bypassed.
- Recurring cross-training (e.g. Pilates, basketball, strength, swimming) is detected from Strava: the same sport on the same weekday in at least 3 of the last 8 weeks, including two consecutive weeks and one in the last 3 weeks. Intensity comes from heart rate when recorded, otherwise from a per-sport default. Detected sessions are placed into the weekly schedule once (the long day may move away from a hard session) and the result is shown; anything that would clash is listed instead. They can also be entered directly or suggested from the athlete's **independent diary** (recent dates, sport, minutes and perceived effort, 1–10). These sessions take time and recovery capacity; they do not earn equivalent running or cycling distance.
- The AI coach (Azure AI Foundry, medium reasoning) is optional and initiated by the athlete. It receives the goal, schedule and **aggregates from the last 90 days** — weekly minutes per sport, sessions, longest session, pace/speed, intensity shares, change from the previous four weeks, sport mix and recurring sessions. It does not receive activity names, IDs, dates, routes, heart-rate streams, athlete identity or tokens. It cannot change the approved calendar; an unavailable explanation is shown as such.

## Strava and multiple athletes

The application is approved by Strava for up to 999 athletes (300 read requests per 15 minutes, 3,000 per day). Each athlete signs in independently; accounts are never shared. The app requests `read,activity:read_all`; athletes with narrower scopes must reconnect to include private activities. The connection receipt and planner share a 32-week read, newest first, up to 10 pages of 100. A progress bar follows the dates reached; incomplete reads are labelled. Aggregates are cached in memory for 30 minutes per login; raw activities are not stored. The optional AI coach’s Strava summary remains limited to the last 90 days. The owner-only viewer reads individual pages on demand. Details: [Strava data handling](docs/strava-retention.md) and the [Strava API Policy](https://www.strava.com/legal/api_policy).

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

The optional coach uses the verified `gpt-6.2-astra` deployment on `ta-ai-api52kum` with `reasoning_effort: medium`. Set `AzureOpenAI:Endpoint` to that resource and `AzureOpenAI:ApiKey` using user secrets or Key Vault; `AzureOpenAI:PlanningDeploymentName` defaults to `gpt-6.2-astra`. The old router `DeploymentName` is ignored; the app never silently changes models. No Foundry configuration is needed for local planning. Do not redeploy Bicep to select the already provisioned coach.

## Gift layer

An optional, purely decorative layer for chosen athletes: rising hearts, a Mikulás hat and snowflakes from mid-November to Epiphany, a welcome card and rotating Hungarian love notes. It never changes plans or data, never intercepts taps, rests under `prefers-reduced-motion`, and the athlete can switch it off (or back on) on the Account page. Strava does not share e-mail addresses, so recipients are chosen by app settings, which must never be committed because this repository is public:

| Setting | Meaning |
|---|---|
| `Gift__ClaimCode` | At least 12 random characters. Opening `/ajandek/<code>` switches the layer on for whoever signs in; before sign-in it shows a teaser and completes the claim after Strava. Any other code redirects home. |
| `Gift__StravaAthleteIds` | Optional comma-separated Strava athlete IDs that get the layer without the link. |
| `Gift__Name` | Name used in the messages; defaults to the Strava first name. |
| `Gift__From` | Signature; defaults to "a Te Mikulásod". |

Apply them with `./tools/deploy-dev.ps1 -AppSetting 'Gift__Name=<name>', 'Gift__ClaimCode=<code>'`. Telemetry records `GiftShown`, `GiftClaimed`, `GiftToggled`, `GiftWelcomeAccepted` and `GiftNextMessage`.

## Deploy to the dev App Service

`tools/deploy-dev.ps1` ships the committed code to the existing `ta-dev-api52kum` app in `rg-trainerapp-dev` without redeploying the Bicep template. It needs PowerShell 7.4+, Azure CLI, the .NET 9 SDK and a clean working tree.

```powershell
./tools/deploy-dev.ps1 -Tenant <tenant-id>   # -Dotnet <path> if dotnet is not the .NET 9 SDK; -UseDeviceCode in a headless shell
./tools/deploy-dev.ps1 -SmokeTestOnly
```

It runs the tests, publishes a Release build and signs in with a throwaway Azure CLI profile that is signed out and deleted afterwards. It stops unless the database lives under `/home` outside `wwwroot`, copies it through Kudu to `<database>.bak-<timestamp>` next to it, zip-deploys, then checks the public pages and the Strava redirect. The restart signs everyone out. The backup holds the same personal and legacy Strava data as the database: keep it restricted, delete it when it is no longer needed and include it in the [legacy data review](docs/strava-retention.md). `-SkipBackup` deploys without a copy. `-AppSetting NAME=value, ...` sets app settings in the same sign-in, before the package, without printing their values.

## Foundry comparison

The [live pilot and paired controls (HU)](docs/foundry-osszevetes.md) used synthetic profiles only. Astra met every mandatory check on 6/6 first-week cases, the router on 5/6. The router was faster; labelling *usual workload* separately from *available time* resolved its observed error. This was not a clinical trial or proof of superior full-season performance.

To repeat the bounded pilot against deployments you control, sign into your intended Azure tenant first. Each run issues billable requests. The script does not read the app database.

```powershell
$env:FOUNDRY_EVAL_TOKEN = az account get-access-token --resource https://cognitiveservices.azure.com --query accessToken -o tsv
node tools/foundry-pilot.mjs https://YOUR-RESOURCE.cognitiveservices.azure.com
node tools/foundry-pilot.mjs https://YOUR-RESOURCE.cognitiveservices.azure.com ride-control
node tools/foundry-pilot.mjs https://YOUR-RESOURCE.cognitiveservices.azure.com cycles
Remove-Item Env:FOUNDRY_EVAL_TOKEN
```

`ROUTER_DEPLOYMENT` and `ASTRA_DEPLOYMENT` override names. Optionally set `EVAL_REPORT` to a separate local JSON output path per run for offline review. Before changing the production deployment, compare repeated full cycles and mixed events in both languages, actual billing rates, latency and blind coach review. Protect hard calendar constraints independently of prose quality.
