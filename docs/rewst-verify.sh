#!/usr/bin/env bash
# Checks the session/start dedupe against a Rewst (or mock Rewst) base URL.
# Usage: TNSH_BASE_URL=https://... TNSH_TOKEN=... ./docs/rewst-verify.sh
# The token is read from the environment and is never printed.
set -euo pipefail

: "${TNSH_BASE_URL:?set TNSH_BASE_URL, for example http://127.0.0.1:8089}"
: "${TNSH_TOKEN:?set TNSH_TOKEN to a device token}"
base="${TNSH_BASE_URL%/}"
playbook="${TNSH_PLAYBOOK:-outlook.restart}"

fail=0
check() { # description, expected, actual
  if [ -z "$2" ] || [ -z "$3" ]; then echo "FAIL  $1 (a value is empty)"; fail=1
  elif [ "$2" = "$3" ]; then echo "PASS  $1"; else echo "FAIL  $1 (expected '$2', got '$3')"; fail=1; fi
}

# Prints "<http status> <body>" so a failed call shows what Rewst said, never the token.
# The header comes from a process substitution so the token is not on curl's command line,
# where other users could read it with ps (-H @file needs curl 7.55 or newer).
post() {
  curl -sS -m 30 -w ' %{http_code}' -X POST \
    -H @<(printf 'X-TNSH-Device: %s\n' "$TNSH_TOKEN") -H 'Content-Type: application/json' \
    -d "$2" "${base}$1"
}

field() { # json, name -> value
  printf '%s' "$1" | sed -n "s/.*\"$2\" *: *\"\{0,1\}\([^\",}]*\)\"\{0,1\}.*/\1/p"
}

body() { # request id, optional occurredAt line
  printf '{"playbookId":"%s","description":"rewst-verify run","user":{"name":"Verify Script","email":"verify@example.test","phone":"555-0100"},"hostname":"VERIFY-PC"%s,"requestId":"%s"}' \
    "$playbook" "${2:+,\"occurredAt\":\"$2\"}" "$1"
}

split() { status="${1##* }"; json="${1% *}"; }

id1="verify-$(date +%s)-$$-a"
id2="verify-$(date +%s)-$$-b"
past="$(date -u -d '-20 minutes' +%Y-%m-%dT%H:%M:%SZ)"

split "$(post /session/start "$(body "$id1")")"
check "first start returns 200" 200 "$status"
s1="$(field "$json" sessionId)"; t1="$(field "$json" ticketId)"

split "$(post /session/start "$(body "$id1")")"
check "same requestId returns 200" 200 "$status"
check "same requestId returns the same sessionId" "$s1" "$(field "$json" sessionId)"
check "same requestId returns the same ticketId" "$t1" "$(field "$json" ticketId)"

split "$(post /session/start "$(body "$id2" "$past")")"
check "replay with occurredAt returns 200" 200 "$status"
s2="$(field "$json" sessionId)"; t2="$(field "$json" ticketId)"
[ -n "$s2" ] && [ -n "$t2" ] && [ "$s2" != "$s1" ] && [ "$t2" != "$t1" ] && echo "PASS  a new requestId opens a new session and ticket" \
  || { echo "FAIL  a new requestId reused session or ticket"; fail=1; }

split "$(post /session/start "$(body "$id2" "$past")")"
check "repeating the replay returns the same sessionId" "$s2" "$(field "$json" sessionId)"
check "repeating the replay returns the same ticketId" "$t2" "$(field "$json" ticketId)"

[ "$fail" -eq 0 ] && echo "Created tickets ${t1} and ${t2}; close them in ConnectWise if this ran against real Rewst."
exit "$fail"
