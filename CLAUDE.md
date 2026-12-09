# TN Self Healing — rules for Claude Code

Full spec: `docs/build-spec.md`. These are its constraints in short form.

## Product constraints

- The app is unprivileged and holds no vendor credentials.
- It talks only to Rewst; never to ConnectWise, Ninja or Hudu directly.
- It never runs commands received from the server: only locally cached, signed scripts matched by playbook id.
- Before running a script, verify its Authenticode signature and the pinned publisher; never run an unsigned or altered script.
- No background process, service or tray icon.
- The window is never elevated.
- Scripts: Windows PowerShell 5.1, built-in modules only; exit 0 = success, anything else = failure and handoff.
- Script stdout is the ticket log: no secrets, tokens or file contents in it.
- Scripts take no user-input parameters (fixed arguments from the manifest only) and are idempotent.
- Never log tokens, passwords or file contents, locally or in ticket notes.

## Dev rules

- Run every command as `docker compose -p tn-self-healing exec dev <cmd>`; git runs on the host.
- Compose ports are published only as `127.0.0.1:<host>:<container>`; never `network_mode: host`.
- No secrets in git: `.env` is ignored, `.env.example` lists names only.
- Comments only for a non-obvious why; no "phase", "for now" or "yet" wording.
- Tests exercise the real call path.
- Before handoff, run these; all must pass with no warnings:
  - `docker compose -p tn-self-healing exec dev dotnet restore`
  - `docker compose -p tn-self-healing exec dev dotnet build -c Release`
  - `docker compose -p tn-self-healing exec dev dotnet format --verify-no-changes`
  - `docker compose -p tn-self-healing exec dev dotnet test -c Release`
