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

The two duplicate-protection rules that Rewst has to implement (`requestId` dedupe and the LogMeIn duplicate check) are in `docs/rewst-workflows.md`, with a script, `docs/rewst-verify.sh`, to check a Rewst or mock endpoint.
