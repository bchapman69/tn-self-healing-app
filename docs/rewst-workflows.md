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

**Dev: Rewst's data storage.** Rewst has its own data storage and it can be used while in dev mode. Keep one record per `(deviceId, requestId)` with `sessionId`, `ticketId` and `createdAt`. If that storage cannot enforce a unique key on the pair, the fallback in "Two identical requests at the same time" applies: a rare duplicate ticket.

**Production: a table in the Rewst-Database.** When this goes live, everything is stored in the Rewst-Database, the Azure SQL database that Rewst uses. The primary key on `(DeviceId, RequestId)` is what makes the dedupe safe. Example schema (adjust types to the real id formats):

```sql
IF SCHEMA_ID(N'selfhealing') IS NULL EXEC (N'CREATE SCHEMA selfhealing');
GO

CREATE TABLE selfhealing.SessionRequest
(
    DeviceId  nvarchar(64) NOT NULL,   -- Ninja device id
    RequestId nvarchar(64) NOT NULL,   -- from the app
    SessionId nvarchar(64) NOT NULL,
    TicketId  bigint       NULL,       -- null while the ticket is being created
    CreatedAt datetime2(0) NOT NULL
        CONSTRAINT DF_SessionRequest_CreatedAt DEFAULT SYSUTCDATETIME(),   -- UTC
    CONSTRAINT PK_SessionRequest PRIMARY KEY (DeviceId, RequestId)
);

-- For the retention purge.
CREATE NONCLUSTERED INDEX IX_SessionRequest_CreatedAt ON selfhealing.SessionRequest (CreatedAt);
```

**Insert first.** Write the row before the ticket exists, with a null `TicketId`, and fill the ticket id in afterwards. The claim comes after the rate limit check, so a refused start leaves no row. Rewst makes the new `SessionId` first, so the row is complete apart from the ticket. These are separate statements; run each one only at the point named, never pasted together as one query.

*Claim: run once, after the lookup found nothing and the rate limit passed.* If the select returns no row, this run owns the request; if it returns a row, another run does, so handle it as step 3 and stop:

```sql
BEGIN TRY
    INSERT selfhealing.SessionRequest (DeviceId, RequestId, SessionId, TicketId)
    VALUES (@DeviceId, @RequestId, @SessionId, NULL);
END TRY
BEGIN CATCH
    IF ERROR_NUMBER() IN (2627, 2601)   -- unique key violation: another run has this request
        SELECT SessionId, TicketId
        FROM selfhealing.SessionRequest
        WHERE DeviceId = @DeviceId AND RequestId = @RequestId;
    ELSE
        THROW;
END CATCH;
```

*Set the ticket: run only by the run that won the claim, right after the ticket is created.* The `TicketId IS NULL` condition means it can never overwrite another run's ticket:

```sql
UPDATE selfhealing.SessionRequest
SET TicketId = @TicketId
WHERE DeviceId = @DeviceId AND RequestId = @RequestId AND TicketId IS NULL;
```

*Release on failure: run only by the run that won the claim, when the ticket cannot be created.* The app's retry can then start over instead of getting 503 until the claim goes stale:

```sql
DELETE FROM selfhealing.SessionRequest
WHERE DeviceId = @DeviceId AND RequestId = @RequestId AND TicketId IS NULL;
```

A row found with a `TicketId` is a repeat: return that pair with 200. A row found with a null `TicketId` means another run is still creating the ticket: return 503 (see the race section).

**Stale claims.** If a run dies after its claim (a timeout or a crash), or the ticket is created but the update fails, the row keeps a null `TicketId`. Treat a null-`TicketId` row older than **10 minutes** as abandoned. *Stale-claim delete: run at the lookup (step 2) when it finds a null-`TicketId` row,* then continue as "not found" (rate limit, claim, create):

```sql
DELETE FROM selfhealing.SessionRequest
WHERE DeviceId = @DeviceId AND RequestId = @RequestId
  AND TicketId IS NULL
  AND CreatedAt < DATEADD(minute, -10, SYSUTCDATETIME());
```

This matters because the app's replay stops at the first 503 and keeps the start for the next attempt (`OfflineQueue.ReplayAsync`), so without this rule one stuck claim would hold up every later queued session from that PC until the purge, up to 30 days. Ten minutes must be longer than the workflow can ever run, so set the workflow's own run time limit below it; a claim that is merely slow must not be deleted. If the claim was deleted while its ticket had in fact been created (the update failed), the retry creates a second ticket: a rare duplicate that a tech closes.

*Purge: run daily; see "How long to keep the records".*

**Fallback: store it on the ConnectWise ticket.** Use this only if neither store above is available. When the ticket is created, store these on it: `TNSH-Request: <requestId>`, `TNSH-Session: <sessionId>` and `TNSH-Device: <Ninja device id>`. Three custom fields are preferred because they can be searched exactly; otherwise three fixed lines at the top of the initial description. To look a request up, search tickets for the device's company whose request value equals the `requestId`, open or closed, created within the retention period below, and require the device value to equal the calling device's id. A ticket with the same request value but another device value is not a match. Return the ticket's id as `ticketId` and its stored session value as `sessionId`.

### Order of steps in the workflow

1. **Authenticate the token.** Unknown or disabled token: 401, stop.
2. **Look up the requestId** for this device.
3. **Found with a `ticketId`:** return the stored `sessionId` and `ticketId` with 200. **Found with a null `ticketId`:** another run is still creating the ticket, so return 503 (but see stale claims above: a null row older than 10 minutes is abandoned; delete it and treat the request as not found). Either way stop. Nothing is created and this call does not count toward the rate limit, even when the device is at its hourly limit.
4. **Not found:** check the rate limit (6 per device per hour, 20 per day; see section 4). Over the hourly limit: return 429 and stop. Reaching the daily cap: disable the token and return 401, as section 4 says. Otherwise claim the request (insert the record first, see above) and count the start toward the limit only once the claim succeeds, so the loser of a race is never counted. With the ConnectWise fallback there is no claim step: the stored record is the ticket itself, so the start is counted when the ticket is created. If the claim hits an existing row (a race), handle it as step 3: 200 with the pair if it has a `TicketId`, 503 if `TicketId` is still null. Else create the ticket, store its id on the record, and return the new `sessionId` and `ticketId`.

The lookup goes before the rate limit. That is what lets an app retry after a timeout without being refused.

### Two identical requests at the same time

The app sends one request at a time per session, so this is rare: it needs a retry that starts while the first call is still running inside Rewst.

- **With a unique key (the Rewst-Database table in production; Rewst's data storage in dev if it can enforce one):** two runs cannot both claim the request, because the second insert fails. The loser re-runs the lookup. The record it finds may have no `ticketId` yet, because the winner is still creating the ticket. Then return **503**. The app treats any 5xx on `session/start` as "Rewst unavailable": it queues the start with the same `requestId` and its `occurredAt`, runs the playbook, and replays the queue later, and a replay that gets another 5xx stops and is kept for the next attempt (`RewstClient`, `SessionEngine`, `OfflineQueue.ReplayAsync`). By then the winner has finished, so the retry gets the original pair. Do not answer with a 4xx: the app treats that as a rejection and drops the session. A duplicate ticket is then possible only through a stale claim (above), which is rare.
- **Without one (the ConnectWise fallback, or a dev data storage that cannot enforce a unique key):** two runs can both miss the lookup and both create a ticket. This is acceptable: the cost is one extra ticket that a tech closes, it only happens when a retry overlaps an in-flight call, and the app only follows the response it gets. Do not add locking to prevent it.

### How long to keep the records

The app's offline queue (`OfflineQueue.cs`) has **no age limit**: a queued start stays until Rewst accepts it or rejects it, and it keeps the same `requestId`. A PC that was offline for a month and then reconnects replays the original request. So no retention period fully closes the gap.

Use **30 days**. A device that is offline longer than that and then replays gets a normal new ticket, which is the right outcome for a call that old. If the record store is cheap to keep, longer is harmless. Do not go below 7 days.

In the Rewst-Database, purge once a day with a scheduled Rewst workflow (the index on `CreatedAt` keeps it cheap):

```sql
DELETE FROM selfhealing.SessionRequest
WHERE CreatedAt < DATEADD(day, -30, SYSUTCDATETIME());
```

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
| 19 | Production table: a row for requestId C with a null `TicketId`, created less than 10 minutes ago; then `session/start` with C | 503 | No ticket; the row is unchanged |
| 20 | Same, but the row was created more than 10 minutes ago | 200, a new session and ticket | The stale row is deleted, a new claim is made and its `TicketId` is set; one ticket |

Cases 19 and 20 apply to the Rewst-Database table and are run by hand with a test row. Cases 9-18 are each covered by a test in `tests/Core.Tests/LogMeInDuplicateCheckTests.cs`, which runs the same rules against the mock's `POST /_mock/logmein-session {company, email}`.

## 6. Verification script

`docs/rewst-verify.sh` runs cases 1, 2, 4 and 5 against a base URL. It needs `bash` and `curl`, reads `TNSH_BASE_URL` and `TNSH_TOKEN` from the environment, and never prints the token.

```sh
# against the mock
docker compose -p tn-self-healing up -d
TNSH_BASE_URL=http://127.0.0.1:8089 TNSH_TOKEN=dev-device-token ./docs/rewst-verify.sh

# against Rewst dev: use a test device token for a test company, then close the tickets it made
TNSH_BASE_URL=https://<your webhook base> TNSH_TOKEN=<token> ./docs/rewst-verify.sh
```

It prints one PASS or FAIL line per check and exits non-zero on any FAIL. It does not test the 30-minute LogMeIn check (cases 9-18); run those and cases 19-20 by hand.
