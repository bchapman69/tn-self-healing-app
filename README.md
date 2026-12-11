# TN Self Healing

A lightweight Windows desktop app (.NET 8, Avalonia) that tries a known fix for a common help desk issue before a technician is involved. Every run opens a ConnectWise ticket through Rewst, the app's only backend, and logs each step to it; a fix the user confirms closes the ticket, anything else hands off to a Tier I tech. See `docs/build-spec.md`.

## Development

Everything runs in the dev container; the .NET SDK is not needed on the host.

```sh
# Only if your host uid/gid is not 1000: export UID GID (bash does not export UID by default) before the next line.
docker compose -p tn-self-healing up -d --build

docker compose -p tn-self-healing exec dev dotnet restore
docker compose -p tn-self-healing exec dev dotnet build -c Release
docker compose -p tn-self-healing exec dev dotnet format --verify-no-changes
docker compose -p tn-self-healing exec dev dotnet test -c Release
```

The mock Rewst backend starts with the dev container. From the host it is `http://127.0.0.1:8089` (try `curl -s -X POST -H 'X-TNSH-Device: dev-device-token' http://127.0.0.1:8089/health`); from the dev container it is `http://mock-rewst:8080`. `GET /_mock/sessions` dumps what it has stored.

## Registry settings

The app reads these values, read-only, from `HKLM\SOFTWARE\ThrottleNet\SelfHealing` (64-bit view). The installer must write exactly these names (they live in `RegistryNames` in `src/TnSelfHealing.App/Services/DeviceSettings.cs`):

| Value | Type | Meaning |
| --- | --- | --- |
| `DeviceToken` | string | This install's token for Rewst. Required. |
| `RewstBaseUrl` | string | `https://…` base URL of the Rewst webhooks. Required. |
| `SupportPhone` | string | Number shown when the PC can't be helped online. Optional. |
| `LogMeInPath` | string | Full path of the LogMeIn calling card exe. Optional; without it the support phone is shown at handoff. |

Without a token and base URL the app shows "This PC isn't set up for self-healing".

Per-user files (manifest cache, offline queue, last contact, log) live in `%LOCALAPPDATA%\ThrottleNet\SelfHealing`. Scripts are read from `scripts` next to the exe.

## Signing certificate

Scripts run only when signed by a pinned certificate. Pin leaf thumbprints at build time, semicolon-separated:

```sh
dotnet publish src/TnSelfHealing.App -c Release -r win-x64 -p:TnshPinnedThumbprints="AABB…;CCDD…"
```

With none pinned (the default) every script fails its signature check, so every run escalates.

## Dev mode (Debug builds only)

Dev mode lets the whole flow run on Linux against the compose mock. It is compiled only into Debug builds (a test checks the Release assembly has none of it). Start the mock (`docker compose -p tn-self-healing up -d`), then, from a machine with the .NET 8 SDK and a display:

```sh
TNSH_DEV=1 TNSH_DEVICE_TOKEN=dev-device-token TNSH_REWST_BASE_URL=http://127.0.0.1:8089 \
  TNSH_SUPPORT_PHONE=555-0100 dotnet run --project src/TnSelfHealing.App
```

In dev mode every script is approved, scripts don't run (the runner prints the script name and exits 0, or 1 if the name contains "fail"), and LogMeIn is logged instead of launched. The dev container has no display and the host has no SDK, so the screens are verified through the view-model tests and a headless window test instead.

## CI

`.github/workflows/ci.yml` runs two parallel jobs for every pull request, push to `main` and manual dispatch. `linux` (`ubuntu-latest`) runs the same checks as the dev container: restore, build, `dotnet format --verify-no-changes` and the solution tests. `windows` (`windows-latest`) restores and builds, runs the Windows-only tests (`tests/Windows.Tests`, as admin) and the Pester tests for the playbook scripts, then does the native AOT `win-x64` publish and checks it against the footprint targets: installed size (MiB), warm start (cache primed), peak memory and no process left after close (`.github/scripts/Check-Footprint.ps1`). Each step's numbers go to the job summary, and the build is uploaded as the `tn-self-healing-win-x64` artifact (the exe, any native files beside it, and `scripts/`).

Signing runs only on a push to `main`, and only when the repository secrets `TNSH_SIGNING_PFX_BASE64` (base64 of the PFX) and `TNSH_SIGNING_PASSWORD` exist. The app is then built with that certificate's thumbprint pinned, and the exe and every script are signed and timestamped. Without them the build is unsigned and its scripts fail closed.
