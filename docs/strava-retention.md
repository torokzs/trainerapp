# Strava accounts and legacy-data review

The connection receipt and goal wizard share an owner-only read of the last 32 weeks (224 days, including today). Pages arrive newest first; the app stops on reaching the cutoff, the end of the feed or 10 pages of 100. Capped reads are labelled as potentially incomplete. The local calendar uses a 32-week volume chart and consecutive training weeks, while the time/frequency baseline, longest session and recurring sessions still use 4, 6 and 8 weeks respectively. Raw rows are not written to the database. Summaries are cached in server memory for 30 minutes per browser login; ending that login expires its cache entry.

The longer history is for the local planner, **not an extension of the AI data window**. A separate aggregate is computed from only the most recent 90 days before preparing any Strava context for the optional Azure AI coach. The athlete-confirmed training inputs, including weeks of regular training, remain part of the plan context. No activity names, IDs, exact activity dates, routes, GPS, heart-rate data points, athlete identity or tokens are sent to the coach. The activity viewer still reads one bounded page at a time and discards it on leave.

The app requests `read,activity:read_all` so that private (“Only You”) activities count towards the training history. Existing users must reconnect to grant the wider scope; with an old `activity:read` grant only public and follower-visible activities are read. Strava's own application capacity (999 athletes), athlete approvals, scopes and shared rate limits (300 read requests per 15 minutes, 3,000 per day) still apply. An empty page is not a failed request: permissions, revocation, provider errors and throttling have separate outcomes.

## Login and removal

- The encrypted, HttpOnly authentication cookie is checked against a per-login server entry. The old `UserId` cookie is ignored. Tickets last seven days without sliding renewal. This is a **single-instance** deployment: a restart signs everyone out; do not scale it out without shared session invalidation, token-refresh coordination, rate-limit state, and an appropriate shared database.
- Sign out and Switch account retire only that browser login, including its other tabs. Neither action calls Strava or deletes anything. Strava controls its own account chooser. A full account change requires a fresh OAuth callback.
- Account → **Revoke access and delete my data** is a confirmed, antiforgery-protected POST. On successful provider revocation (or a definitively invalid refresh grant), it deletes that owner's SQLite account and dependent data. Other accounts and activities on Strava remain untouched. Provider/network errors do not silently count as successful revocation.
- If an athlete revokes access on strava.com, the app detects the invalid grant on its next attempted provider operation; there is no polling or Strava webhook subscription. A confirmed invalid grant clears stored credentials and retires all of that athlete's logins. It does **not** silently destroy the independent diary. A disconnected athlete can reconnect and explicitly request deletion, or contact the operator for verified removal.
- New and refreshed OAuth tokens use ASP.NET Core Data Protection. Protect the SQLite file, backups, and persistent Data Protection key ring; keep access restricted. Existing plaintext grants are rewritten at refresh/reconnect, not by a bulk startup operation.

## Upgrade and legacy cleanup

Old versions stored raw activities, activity-derived plans, workouts and AI descriptions. An upgrade **does not** retroactively erase those records. The compatibility column `TrainingPlans.ManualBaseline` defaults to `0`; only newly generated manual-baseline plans are eligible for the diary/coach. **Never bulk mark old rows as manual.** No cleanup from this guide runs automatically.

Before using an existing database, an authorized administrator must review retention obligations (including Strava's API terms and deletion requests), inventory the historic data, and schedule prompt removal. Do not copy raw activities, training descriptions or tokens into tickets, fixtures, logs, spreadsheets or AI tools.

1. Stop application writes and work under the site's access, backup and retention policies. If a rollback copy is necessary, keep it encrypted, restrict access, set an expiry and include backups/replicas in the deletion review.
2. Obtain counts without exporting content. After the compatibility columns exist, the following are **read-only**:

   ```sql
   SELECT UserId, COUNT(*) AS legacy_activities FROM Activities GROUP BY UserId;
   SELECT UserId, COUNT(*) AS legacy_plans
     FROM TrainingPlans WHERE ManualBaseline = 0 GROUP BY UserId;
   SELECT COUNT(*) AS inconsistent_plan_owners
     FROM TrainingPlans p LEFT JOIN Goals g ON g.Id = p.GoalId
     WHERE g.Id IS NULL OR g.UserId <> p.UserId;
   ```

3. If ownership is inconsistent, stop and resolve it separately. Confirm the athlete(s), specific legacy plans, affected workouts/completions, applicable deadlines, and authorization to remove them. Do not treat manual goals or newer plans as disposable.
4. With SQLite foreign keys enabled, use a reviewed transaction limited to the approved `Activities.UserId` and approved `TrainingPlans.Id`, `UserId` and `ManualBaseline = 0`. Deleting a plan also deletes its workouts. Keep its goals and unrelated plans. Compare affected counts before commit; roll back on any mismatch. Leave rows quarantined from the UI/coach pending a decision, not as an indefinite retention policy.
5. Verify the approved rows and dependent workouts are absent, other athletes and manual plans are unchanged, and `PRAGMA foreign_key_check` returns no violations. Follow the site's policy for SQLite free pages/WAL, backups and restoration (including reapplying deletions). Record counts and sign-off, not payloads. Do not run these operations against production from a development session.
