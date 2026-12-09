# DashLane

GTA ride sharing for riders and drivers. ASP.NET Core 8 MVC, SQLite, and SignalR.

Verified members can request a ride, lock an upfront fare, match a nearby driver or a posted corridor, and message during the trip. Drivers register a vehicle, publish a route, go online, and dispatch riders. Checkout records **test** card and wallet transactions — no real money moves.

## Run locally

Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
cp .env.example .env   # optional; fill keys you need
dotnet run
```

The app listens at [http://localhost:5039](http://localhost:5039). Accounts, rides, and uploads are stored under `App_Data/` (SQLite file `dashlane.db`). That file is local to the machine; it is not shared when the repo is public.

```bash
dotnet build
python3 Tests/smoke.py
```

Smoke tests start an isolated process against a temporary database.

## What works

- **Accounts** — email/password, optional Google sign-in, French/English chrome, password reset when SMTP is set
- **Verification** — SMS codes (Twilio), government ID upload (ID Analyzer or staff review), driver licence upload
- **Request a ride** — address search, map pins, Standard / Comfort / XL / WAV, fare lock, posted-ride match or nearby driver
- **Post a ride** — vehicle, corridor and stops, seats, boarding notes, publish, live dispatch
- **Trip** — status, SignalR chat, cancellation window, reviews, incident and urgent safety reports
- **Operations** (`/Operations`) — identity and licence review, staff background-check flag, fares, promotions, safety queue

## Optional configuration

Copy `.env.example` to `.env` and restart after changes. Never commit `.env`.

| Setting | Purpose |
| --- | --- |
| `TWILIO_ACCOUNT_SID` / `TWILIO_AUTH_TOKEN` | SMS verification. Trial accounts only text numbers verified in the Twilio console. |
| `IdCheck__IdAnalyzerApiKey` | Automatic ID scans. PDFs always go to manual review. |
| `Authentication__Google__ClientId` / `ClientSecret` | Google sign-in. Redirect URI: `http://localhost:5039/signin-google`. |
| `Demo__Enabled=true` | Development only. Seeds sample rides and enables the dispatch simulator. Off by default. |
| `Operations__MemberIds__0` | Database member ID allowed to open `/Operations`. Extra staff use `__1`, `__2`, … |
| `Operations__SafetyEmail` | Staff inbox for urgent reports. |
| `Mail__Host` / `Mail__From` / `Site__PublicUrl` | Password reset and safety emails. `Site__PublicUrl` must be HTTPS. |
| `Site__SupportEmail` | Public contact on Help, Privacy, and related pages. |
| `Routing__BaseUrl` | Optional HTTPS OSRM-compatible router. Defaults to the public OSRM demo. |

Without Twilio, ID Analyzer, Google, or SMTP, those features stay off; the rest of the app still runs.

## Notes for a public deploy

- Checkout is simulated. SOS does not call 911; it queues a report (and emails if SMTP is configured).
- Background checks are a staff flag in Operations, not a vendor integration.
- Maps use Photon/Nominatim and OSRM. Estimates do not include live traffic.
- SQLite and local licence/ID files will not survive a typical host redeploy. Use a hosted Postgres instance (for example [Neon](https://neon.tech)) and blob storage before inviting real users.
- Older public licence download paths are blocked. Applicants should re-upload through the private form. Review leftover files under `wwwroot/uploads/licenses` before going live.
