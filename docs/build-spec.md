# TN Self Healing — Build Spec

Dec 9, 2026 · Blake

## Summary and scope

TN Self Healing is a lightweight Windows desktop app that attempts a known fix for a common help desk issue before a technician is involved. Every run opens a ConnectWise ticket on Support Center Tier I and logs each step to it. A fix the user confirms closes the ticket. Anything else starts a LogMeIn session so a Tier I tech takes over with the ticket and diagnostics already in place.

The flow and elevation path are drawn on the [planning whiteboard](https://claude.ai/artifact/D8Pi8Eca9S4vadoX4iR8Jo).

Scope is set by the last 90 days of closed tickets on Support Center Tier I: 3,621 came from LogMeIn sessions across 166 companies.

| Category | LogMeIn tickets (90 days) | v1 treatment |
| --- | --- | --- |
| Outlook, Teams, OneDrive | ~170 | In scope, first playbooks |
| Mapped drives | 49 | In scope |
| Printers | ~300 | In scope, via Rewst → Ninja |
| Network basics | not separately counted | In scope, the only offline playbook |
| VPN | ~80 | Diagnose and hand off |
| Passwords, lockouts, Microsoft 365 sign-in | ~290 | Out of scope: straight to a tech, who verifies with CyberQP |
| Global Shop sessions | 188 | Out of scope: covered by existing tech-run automations |

Also out of scope for v1: macOS (about 10% of endpoints), and LLM classification of free-text descriptions. Free text is captured and written to the ticket, but issue selection is by button.

## Architecture

The app is unprivileged and holds no vendor credentials. Rewst is the only backend it talks to, and there are three places a fix can run.

| Where | Runs as | Used for | Needs internet |
| --- | --- | --- | --- |
| In the app | The logged-in user | Restarting Outlook or Teams, clearing caches, remapping drives, DNS flush, diagnostics | No |
| Local scheduled task | SYSTEM | Offline network reset only: adapter reset, DHCP renew, Winsock reset | No |
| Rewst → Ninja | SYSTEM, through the Ninja agent | Every other admin fix: spooler, printer re-add, driver installs, server-side scripts | Yes |

Rules that hold everywhere:

- The app never calls ConnectWise, Ninja or Hudu directly. Rewst does, with its existing integrations.
- The app never receives commands from the server. It receives playbook IDs and runs locally cached, signed scripts that match them.
- On launch the app checks that it can reach Rewst, not just that there is internet. If it cannot, only the network playbook is offered and the ticket is queued until the connection returns.
- Nothing runs in the background. There is no service, tray icon or agent.

## Client app

The app is built in .NET 8 with Avalonia, compiled ahead-of-time and trimmed into a single self-contained `win-x64` exe. It does not embed the PowerShell engine. Each playbook script runs as a child process in the Windows PowerShell 5.1 already on the machine (`powershell.exe -NoProfile -NonInteractive -File <script>`).

Footprint targets, enforced as acceptance tests:

| Measure | Target |
| --- | --- |
| Installed size (exe plus scripts) | 30 MB or less |
| Memory while open | 100 MB or less |
| Cold start to first screen | 2 seconds or less |
| Background processes when closed | None |

User flow:

1. **Launch.** The app reads its device token and calls `health` on Rewst with a 3-second timeout.
2. **Pick the issue.** Buttons come from the cached manifest. A free-text box captures the user's own description for the ticket.
3. **Confirm contact.** Name, email and phone, prefilled from the last run or the Windows account.
4. **Open the ticket.** `session/start` returns the ticket number, which the app shows to the user.
5. **Run the playbook.** Each step shows plain-language progress and is posted to the ticket.
6. **Ask "Did that fix it?"** Yes closes the ticket. No starts the LogMeIn handoff.
7. **Time limit.** If the playbook has not finished within 120 seconds, or any step fails, the app stops and hands off.

Offline branch: only the network playbook is offered. The session is written to a local queue file and sent when Rewst is reachable. If the PC is still offline after the playbook, the app shows the support phone number, because LogMeIn cannot start either.

## Rewst webhook contracts

Each endpoint is a Rewst workflow behind a webhook trigger that returns its result in the HTTP response. All calls are HTTPS POST with a JSON body and an `X-TNSH-Device` header carrying the device token. Rewst rejects unknown or disabled tokens with 401.

| Endpoint | Request | Response | What Rewst does |
| --- | --- | --- | --- |
| `health` | none | `ok` | Nothing. Proves reachability. |
| `manifest` | `clientVersion` | `version`, `minClientVersion`, `playbooks[]` | Returns the playbooks enabled for this device's company. |
| `session/start` | `playbookId`, `description`, `user {name, email, phone}`, `hostname`, `requestId` | `sessionId`, `ticketId` | Resolves company and contact, creates the ticket. |
| `session/step` | `sessionId`, `step`, `status`, `output` | `ok` | Adds an internal note to the ticket. Output is truncated to 4,000 characters. |
| `session/action` | `sessionId`, `action`, `params` | `runId` | Checks the action against an allowlist, validates params, runs the mapped Ninja script on this device. |
| `session/action/status` | `runId` | `state` (pending, success, failed), `output` | Reports the Ninja script result. The app polls every 3 seconds. |
| `session/close` | `sessionId`, `outcome` (fixed, escalated, abandoned), `durationSec` | `ok` | Writes the resolution note and closes or leaves the ticket open. |

Example `session/start` exchange:

```json
// request
{
  "playbookId": "outlook.restart",
  "description": "Outlook stuck on loading profile",
  "user": { "name": "Pat Lee", "email": "pat@client.com", "phone": "555-0100" },
  "hostname": "CLIENT-PC-014",
  "requestId": "6f0c1d9e2b7a4c58a3d1e5f7b9c2a410"
}
// response
{ "sessionId": "b1f6c2", "ticketId": 2356999 }
```

`session/start` is idempotent on `requestId` per device: a repeat returns the original `sessionId` and `ticketId`, creates nothing and does not count toward the rate limit.

Queued offline sessions are replayed through the same endpoints in order, with an added `occurredAt` timestamp on each call.

## Playbook format

A playbook is a manifest entry plus one or more signed PowerShell scripts. Scripts ship with the installer and are cached on disk. The manifest from Rewst decides which ones a given client sees, so playbooks are enabled, disabled or relabelled per client without redeploying the app.

```json
{
  "id": "outlook.restart",
  "label": "Outlook won't open or is frozen",
  "category": "Email and Office",
  "offline": false,
  "timeoutSec": 90,
  "cw": { "type": "Break-Fix", "subType": "Software - MS Office", "item": "Outlook - Other" },
  "steps": [
    { "say": "Closing Outlook", "run": "local", "script": "outlook-close.ps1" },
    { "say": "Clearing the temporary cache", "run": "local", "script": "outlook-cache.ps1" },
    { "say": "Reopening Outlook", "run": "local", "script": "outlook-open.ps1" }
  ]
}
```

`run` is one of `local` (in the app, as the user), `task` (the SYSTEM network reset task) or `rewst` (a named action sent to `session/action`).

Script rules:

- Windows PowerShell 5.1 compatible, no modules that are not built into Windows.
- Exit code 0 means the step succeeded. Anything else is a failure and triggers the handoff.
- Standard output is the step log that goes to the ticket. Never print passwords, tokens or file contents.
- No parameters from user input. Scripts take fixed arguments from the manifest only.
- Every script is safe to run twice.

v1 playbooks:

| ID | Button label | Runs | What it does |
| --- | --- | --- | --- |
| `outlook.restart` | Outlook won't open or is frozen | local | Ends Outlook, clears the temporary cache, reopens it |
| `outlook.newcache` | New Outlook won't send or load | local | Ends Outlook, renames the `Olk` data folder, reopens it |
| `teams.cache` | Teams won't load or sign in | local | Quits Teams, clears its cache, reopens it |
| `onedrive.reset` | OneDrive isn't syncing | local | Runs the built-in OneDrive reset and restarts it |
| `drives.remap` | A network drive is missing | local | Refreshes user group policy, reconnects mapped drives, reports any that fail |
| `printer.queue` | Nothing is printing | rewst | Clears stuck jobs and restarts the print spooler |
| `printer.readd` | A printer is missing or offline | rewst | Removes and re-adds the printer from the client's Hudu printer record |
| `network.basic` | No internet or network | local, task | Flushes DNS, reconnects Wi-Fi, then resets the adapter, renews DHCP and resets Winsock |
| `vpn.diagnose` | VPN won't connect | local | Collects client version, adapter state and reachability, then hands off |

## Ticket lifecycle and LogMeIn handoff

Every session has exactly one ticket on Support Center Tier I, from the moment the playbook starts.

| Field | Value |
| --- | --- |
| Board | Support Center Tier I |
| Source | User - Self Healing (new source to add in ConnectWise) |
| Company | Resolved from the device token: Ninja organization → ConnectWise company |
| Contact | Matched by email within the company, otherwise the company's default contact with the entered details in the description |
| Summary | "Self Healing: " plus the playbook's button label |
| Type, subtype, item | From the playbook's `cw` block, so Tier 0 tickets are categorized consistently |
| Initial description | The user's free text, hostname, and playbook ID |

During the run, each step is added as an internal note. At close, Rewst writes one resolution note in the same step-per-line style the Tier I techs use, so the history reads the same whether a person or Tier 0 did the work.

Outcomes:

- **Fixed.** The user answers yes. The ticket moves to the board's closed status with the resolution note. No time entry is added.
- **Escalated.** The user answers no, a step fails, or the time limit is reached. The ticket stays open with a note listing what Tier 0 tried and the diagnostics collected. The app then launches the LogMeIn calling card.
- **Abandoned.** The user closes the app mid-run. The ticket stays open with a note saying so, and normal triage picks it up.

To avoid duplicate tickets, the existing Rewst workflow that creates a ticket from a LogMeIn session gets one new step at its start: look for an open User - Self Healing ticket for the same company and contact email created in the last 30 minutes. If one exists, attach the session to that ticket and skip creation. This works without passing a ticket number through the calling card. The check uses the ticket's `occurredAt` when present, because a ticket from an offline run is created when the queue is replayed.

## Security

The design assumes any user on a client PC may try to misuse the app, and that the device token can be read by that user.

- **Device identity.** Each install has a unique random token, issued by Rewst at deployment and stored with the Ninja device ID and ConnectWise company. The token only identifies the device. It grants nothing except the endpoints in this spec, for that device's own company.
- **Rate limits.** Rewst refuses more than 6 sessions per device per hour and disables a token that exceeds 20 per day until someone reviews it.
- **No credentials on endpoints.** ConnectWise, Ninja and Hudu keys stay in Rewst.
- **Server-side allowlist.** `session/action` accepts only named actions that map to specific Ninja script IDs. Parameters are validated in Rewst against the client's Hudu records, for example a printer must exist in that client's documentation.
- **Code signing.** The exe and every script are signed with ThrottleNet's code-signing certificate. Before running any script the app verifies its Authenticode signature and that the signer matches the pinned publisher. An unsigned or altered script is never run.
- **File permissions.** Everything installs under Program Files, writable only by administrators and SYSTEM.
- **The SYSTEM task.** It runs one fixed script with no arguments. Standard users can start it but cannot edit it or the script. It reads nothing from user-writable locations.
- **The app window never runs elevated.**
- **Logging.** The local log and ticket notes never contain passwords, tokens or document contents.

## Install and deployment

Deployment is a Rewst workflow that runs a Ninja install script on each target device as SYSTEM, passing that device's token as a script parameter. Rewst records the token against the Ninja device and its ConnectWise company before the script runs.

The install script:

1. Copies the exe and scripts to `C:\Program Files\ThrottleNet\SelfHealing` and sets the folder permissions.
2. Writes the device token and Rewst base URL to `HKLM\SOFTWARE\ThrottleNet\SelfHealing`, readable by users and writable only by administrators.
3. Registers the scheduled task `TN Self Healing Network Reset` to run as SYSTEM on demand, with run permission for standard users.
4. Adds a "TN Self Healing" shortcut to the public desktop.
5. Reports the installed version back to Rewst.

The existing LogMeIn icon stays on the desktop during the pilot. Replacing it with the Self Healing shortcut as the single entry point is a decision for after the pilot.

Updates are the same script with a newer package. The manifest carries `minClientVersion`, and an app older than that shows "an update is on its way" and goes straight to the LogMeIn handoff. An uninstall script removes the folder, registry key, task and shortcut, and disables the token in Rewst.

## Repo layout and dev environment

```
tn-self-healing/
  CLAUDE.md                 rules for Claude Code: this spec's constraints in short form
  src/
    TnSelfHealing.App/      Avalonia UI, view models
    TnSelfHealing.Core/     manifest, session state, offline queue, signature check, script runner
    TnSelfHealing.Api/      Rewst client, request and response types
  playbooks/
    manifest.sample.json
    scripts/                one .ps1 per step
  installer/
    Install-TnSelfHealing.ps1
    Uninstall-TnSelfHealing.ps1
    NetworkReset.ps1        the fixed script the SYSTEM task runs
  mock-rewst/               Docker container that implements the webhook contracts
  tests/
    Core.Tests/             unit tests, run on Linux
    Playbooks.Tests/        Pester tests, run on Windows
  .github/workflows/        build, test, sign, package
```

Day-to-day development happens on the Ubuntu workstation. Avalonia runs natively on Linux, so the UI, the session logic and the offline queue are built and tested there against the `mock-rewst` container.

Two things need Windows:

- **The release build.** Ahead-of-time compilation for Windows has to run on Windows. A GitHub Actions `windows-latest` job builds, signs and packages the exe.
- **Playbook and installer tests.** The scripts act on Outlook, the spooler and network adapters, so they are tested on a Windows 11 VM enrolled in Ninja under a test organization.

Rewst workflows are built in the Rewst dev environment against the same contracts the mock implements, so the app can switch between them by changing the base URL.

## Phases and acceptance tests

Each phase is done when every test under it passes on the Windows test VM.

### Phase 1: Skeleton

The app, device identity, ticket lifecycle and LogMeIn handoff, with one trivial playbook that only collects diagnostics. Piloted on ThrottleNet's own PCs.

- [ ] The install script, run as SYSTEM from Ninja, leaves a working shortcut, registry key and scheduled task with the permissions in this spec.
- [ ] Installed size is 30 MB or less, memory while open is 100 MB or less, cold start is 2 seconds or less.
- [ ] No process from the app remains after the window is closed.
- [ ] A run creates one ticket on Support Center Tier I with the User - Self Healing source, the right company and contact, and one note per step.
- [ ] Answering yes closes the ticket with a resolution note.
- [ ] Answering no leaves the ticket open, launches LogMeIn, and the session attaches to the same ticket with no duplicate.
- [ ] A call with an unknown token is rejected and creates nothing.
- [ ] A script whose signature is missing or broken is not run, and the session escalates.

### Phase 2: Online playbooks

Outlook, Teams and OneDrive first, then mapped drives, then the two printer playbooks through Rewst → Ninja.

- [ ] Each playbook fixes its reproduced fault on the test VM and reports failure when the fault is one it cannot fix.
- [ ] Each playbook finishes or escalates within its `timeoutSec`.
- [ ] Running any playbook twice in a row causes no harm.
- [ ] `session/action` refuses an action name that is not on the allowlist and a printer that is not in the client's Hudu records.
- [ ] Disabling a playbook in the manifest removes its button on the next launch without reinstalling.

### Phase 3: Offline network fixes

The connectivity check, the SYSTEM network reset task and the offline queue.

- [ ] With the network adapter disabled or DNS broken, the app offers only the network playbook.
- [ ] A standard user can trigger the reset task but cannot edit the task or its script.
- [ ] A session run offline appears as a ticket, with correct timestamps, within one minute of the connection returning.
- [ ] If the PC is still offline after the playbook, the support phone number is shown.

### Phase 4: Per-client rollout

Manifests per client, printer and share details pulled from Hudu, and a reporting view of fixed versus escalated by playbook. First external pilot client, then wider rollout. macOS follows as its own project.

- [ ] Two clients with different manifests see different buttons.
- [ ] A report from the ticket data shows, per playbook, runs, fixed rate and median time to outcome.
- [ ] Any playbook with a fixed rate under 50% after 50 runs is flagged for review.

## Open questions and assumptions

The spec assumes each of these. Any that turns out wrong changes the section named.

- **Rewst webhooks can return a workflow's result in the HTTP response, quickly enough for an interactive app.** If responses are too slow or cannot be synchronous, a small Azure Function sits in front of Rewst and the contracts stay the same. Affects: Rewst webhook contracts.
- **ThrottleNet has, or will buy, a code-signing certificate.** Without one, the security agents on client PCs are likely to block the app. Affects: Security, Phase 1.
- **A Windows 11 test VM can be enrolled in Ninja under a test organization.** Affects: Repo layout and dev environment.
- **The LogMeIn calling card can be launched from another program.** The duplicate-ticket design does not need to pass it a ticket number. Affects: Ticket lifecycle and LogMeIn handoff.
- **The 120-second limit and the rate limits are starting values**, to be tuned from pilot data.
- **Footprint figures are targets, not measurements.** Phase 1 measures them. If the trimmed build cannot reach 30 MB, the fallback is a framework-dependent build with the .NET runtime deployed once through Ninja.
