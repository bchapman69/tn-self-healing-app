# Rewst workflows: duplicate protection

Build guide for the Rewst admin. It covers the two rules in `docs/build-spec.md` that live in Rewst, not in this repo:

1. `session/start` is idempotent on `requestId` per device.
2. The existing "ticket from a LogMeIn session" workflow checks for a recent Self Healing ticket first.

`mock-rewst/` implements both so you can see the expected behaviour: `docker compose -p tn-self-healing up -d`, then the base URL is `http://127.0.0.1:8089` and the dev token is `dev-device-token`.

## 1. `session/start` dedupe

### What the app sends

Every `session/start` carries a `requestId` the app picked once for that session. A retry, or a replay from the offline queue, sends the same `requestId`. A replayed call also carries `occurredAt`, the time the user actually started the session.

### Where to keep the requestId record

The record is `(deviceId, requestId) → (sessionId, ticketId)`, where `deviceId` is the Ninja device id that Rewst stores with each token (spec, Security). Key on the device id, not the token: a token can be rotated, and the rule is per device, so a second device at the same company that sends a requestId it has seen must get a new session, never the first device's.

**Rewst feature check.** Rewst's documentation (docs.rewst.help) describes org variables as configuration, not as keyed state that persists from run to run, and no other Rewst store was confirmed for this. Before building, confirm with Rewst that a table or data store exists that (a) survives between workflow runs, (b) can be queried by a key and (c) can reject a duplicate key. If it has all three, use it: one row per requestId, with columns `deviceId`, `requestId`, `sessionId`, `ticketId` and `createdAt`, and a unique key on `deviceId + requestId`. If it does not, use the fallback below.

**Fallback: store it on the ConnectWise ticket.** When the ticket is created, store three values on it:

- `TNSH-Request: <requestId>`
- `TNSH-Session: <sessionId>`
- `TNSH-Device: <Ninja device id>`

Use three custom fields (preferred, because they can be searched exactly), or three fixed lines at the top of the initial description. To look a request up, search tickets for the device's company whose request value equals the `requestId`, open or closed, created within the retention period below, and require the ticket's device value to equal the calling device's id. A ticket with the same request value but another device value is not a match. Return the ticket's id as `ticketId` and its stored session value as `sessionId`. A repeat therefore returns exactly the original pair. The key is the device id plus the requestId.

### Order of steps in the workflow

1. **Authenticate the token.** Unknown or disabled token: 401, stop.
2. **Look up the requestId** for this device.
3. **Found:** return the stored `sessionId` and `ticketId` with 200. Stop. Nothing is created and this call does not count toward the rate limit, even when the device is at its hourly limit.
4. **Not found:** run the rate limit (6 per device per hour, 20 per day; see section 3), create the ticket, store the requestId record, return the new `sessionId` and `ticketId`.

The lookup goes before the rate limit. That is what lets an app retry after a timeout without being refused.

### Two identical requests at the same time

The app sends one request at a time per session, so this is rare: it needs a retry that starts while the first call is still running inside Rewst. Two runs can both miss the lookup and both create a ticket.

- If your store supports a unique key, write the record first and let the loser of the race fail and re-run the lookup. The record the loser finds may have no `ticketId` yet, because the winner is still creating the ticket. Then return **503**. The app treats any 5xx on `session/start` as "Rewst unavailable": it queues the start with the same `requestId` and its `occurredAt`, runs the playbook, and replays the queue later, and a replay that gets another 5xx stops and is kept for the next attempt (`RewstClient`, `SessionEngine`, `OfflineQueue.ReplayAsync`). By then the winner has finished, so the retry gets the original pair. Do not answer with a 4xx: the app treats that as a rejection and drops the session.
- If it does not (the ConnectWise fallback), the race can leave one duplicate ticket. This is acceptable: the cost is one extra ticket that a tech closes, it only happens when a retry overlaps an in-flight call, and the app only follows the response it gets. Do not add locking to prevent it.

### How long to keep the records

The app's offline queue (`OfflineQueue.cs`) has **no age limit**: a queued start stays until Rewst accepts it or rejects it, and it keeps the same `requestId`. A PC that was offline for a month and then reconnects replays the original request. So no retention period fully closes the gap.

Use **30 days**. A device that is offline longer than that and then replays gets a normal new ticket, which is the right outcome for a call that old. If the record store is cheap to keep, longer is harmless. Do not go below 7 days.

## 2. `occurredAt`

`occurredAt` is only set on calls that were queued offline. Live calls omit it.

### On the ticket

- **Initial description.** When `session/start` has `occurredAt`, add a fixed line at the top: `Occurred at: 2026-12-08 09:30 UTC (queued offline, ticket created 2026-12-08 11:02 UTC)`. Use UTC and an unambiguous format.
- **Custom field (optional).** If the board has a date/time custom field "Self Healing occurred at", fill it too, so reports can use it.
- Without `occurredAt`, leave both blank.

### On notes

- **Step notes:** when the call has `occurredAt`, start the note with its time in the same format, then the step text: `09:30:05 UTC  Closing Outlook - started`. Without `occurredAt`, use the time the note is written, as today.
- **Action notes:** same rule for the time written on the action's note.
- **Close note:** the resolution note says the outcome and, when `occurredAt` is on the `session/close` call, the time it happened.

The point is that a tech reading a ticket created at replay can see when it really happened.

### Feeding the LogMeIn duplicate check

The ticket's age for that check is its `occurredAt` when it has one, else its created time. Store the start's `occurredAt` where the check can read it: the custom field above, or parse the `Occurred at:` line if you do not add the field.

## 3. LogMeIn workflow: the new first step

Add this as the first step of the existing "ticket from a LogMeIn session" workflow.

1. Take the **company** and the **contact email** of the LogMeIn session.
2. Search ConnectWise tickets that match all of:
   - company is the same;
   - contact email equals the session's email, **ignoring case**;
   - status is open (not in the board's closed status);
   - source is "User - Self Healing" (the new source from the spec).
3. For each match, its **effective time** is the Self Healing `occurredAt` if the ticket has one, else the ticket's created time.
4. Keep the matches whose effective time is within the **last 30 minutes**. If several, take the one with the latest effective time.
5. **Match found:** attach the session. That means add an internal note to that ticket with the LogMeIn session details (session id, tech name, start time, the join link if the workflow has one). Then end this workflow without creating a ticket.
6. **No match:** continue with the existing workflow unchanged.

Notes:

- A ticket the app escalated or abandoned is still open. That is the case this step is for. Only a "fixed" session closes its ticket, and a closed ticket never matches.
- **Missing email.** If the LogMeIn session has no contact email, skip the check and create the ticket as today. Never match on company alone: two different users at one company would be merged.

## 4. Rate limit and replays

A replayed start counts at the time it **arrives** (`now`), not at `occurredAt`.

Reason: the token can be read by the user (spec, Security), so `occurredAt` is a value the device chooses. If the limit counted at `occurredAt`, a device could send old times and never reach the limit. Counting on arrival also protects Rewst from a burst of replays, which is what the limit is for. The cost is that a device with a long offline queue can hit 6 per hour while replaying; the app already stops the replay on 429 and resumes later (`OfflineQueue.ReplayAsync`), so nothing is lost.

The daily cap works the same way: replays count toward the 20 per day, so a queue of more than 20 starts replayed in one day disables the token until it is reviewed. This is unlikely, because offline runs are limited to the network playbook. If it happens, the device's calls start returning 401 (the token is disabled), and the app tells the user to call support and creates no ticket. The admin reviews the device, then re-enables the token.

A repeated `requestId` still counts nothing (section 1). The mock does the same: `MockEndpoints.StartSession` counts each accepted start at the mock clock's `now`.

## 5. Test cases

Use a test device token for a test company. `$B` is the base URL. All calls are `POST`, JSON, header `X-TNSH-Device: <token>`. Close the test tickets afterwards.

| # | Request | Expected response | Expected ticket state |
| --- | --- | --- | --- |
| 1 | `session/start`, `requestId` A | 200, a `sessionId` S1 and `ticketId` T1 | One ticket T1, no occurredAt line |
| 2 | `session/start`, `requestId` A again | 200, the same S1 and T1 | Still one ticket |
| 3 | Send case 2 seven times while the device is at 6 starts in the hour | 200 each, the same S1 and T1 | No new ticket; not counted |
| 4 | `session/start`, `requestId` B, `occurredAt` 20 minutes ago | 200, new S2 and T2 | T2 shows "Occurred at" 20 minutes ago in the description |
| 5 | Case 4 again | 200, the same S2 and T2 | Still one ticket T2 |
| 6 | After 6 accepted new starts within the hour: a 7th new `requestId`, `occurredAt` 3 hours ago | 429 | No ticket |
| 7 | Unknown token | 401 | None |
| 8 | `session/step` on S2 with `occurredAt` | 200 `ok` | Note on T2 shows the `occurredAt` time |
| 9 | LogMeIn session, same company and email as T1, 10 minutes after T1 | Workflow ends | Session details noted on T1; no new ticket |
| 10 | Same, email in a different case | Same as 9 | Same as 9 |
| 11 | Same company, different email | Continues | A new ticket is created |
| 12 | Same email, different company | Continues | A new ticket is created |
| 13 | T1 is 31 minutes old (no occurredAt) | Continues | A new ticket is created |
| 14 | T2 created 1 minute ago with `occurredAt` 45 minutes ago | Continues | A new ticket is created |
| 15 | T2 created 9 minutes ago, with `occurredAt` 20 minutes before its creation (29 minutes ago) | Workflow ends | Session noted on T2 |
| 16 | T1's session closed as fixed; the ticket is closed | Continues | A new ticket is created |
| 17 | T1's session closed as escalated; the ticket stays open | Workflow ends | Session noted on T1 |
| 18 | LogMeIn session with no email | Continues | A new ticket is created |

Cases 9-18 are each covered by a test in `tests/Core.Tests/LogMeInDuplicateCheckTests.cs`, which runs the same rules against the mock's `POST /_mock/logmein-session {company, email}`.

## 6. Verification script

`docs/rewst-verify.sh` runs cases 1, 2, 4 and 5 against a base URL. It needs `bash` and `curl`, reads `TNSH_BASE_URL` and `TNSH_TOKEN` from the environment, and never prints the token.

```sh
# against the mock
docker compose -p tn-self-healing up -d
TNSH_BASE_URL=http://127.0.0.1:8089 TNSH_TOKEN=dev-device-token ./docs/rewst-verify.sh

# against Rewst dev: use a test device token for a test company, then close the tickets it made
TNSH_BASE_URL=https://<your webhook base> TNSH_TOKEN=<token> ./docs/rewst-verify.sh
```

It prints one PASS or FAIL line per check and exits non-zero on any FAIL. It does not test the 30-minute LogMeIn check (cases 9-18); run those by hand.
