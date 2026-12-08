# Alexander.ProxyServer (the relay)

A small web service that sits between **Alexander on your PC** and **the phone app**, on a free cloud host (IBM Code Engine, Azure
Container Apps, AWS Lambda). It lets the phone see your projects, workers and usage, and send commands, **without opening any port
on the PC**: the PC only ever dials out.

```
 PC (Alexander, "agent")                  relay (this project, in the cloud)                 phone (Alexander.UI.Mobile)
   PUT  /v1/state/{channel}  --------->   keeps the latest state in memory   <---------   GET  /v1/state/{channel}
   GET  /v1/agent/next  (waits) <-----    queue of commands                  <---------   POST /v1/commands  (signed)
   POST /v1/agent/result/{id}  -------->  the command's answer              --------->   GET  /v1/commands/{id}
```

- It holds **no truth of its own**: state and the command queue are in memory. After a restart (or when a host recycles it) the PC
  pushes again by itself and gives back the usage it last read.
- No NuGet packages (the ASP.NET Core framework only; `-p:CloudHost=lambda` adds one for AWS).
- It also serves the phone app (`Alexander.UI.Mobile\web`) at `/`, so any relay can install it, and the phone keeps working when one of them
  is over its limit.
- It is **not** a security boundary for your data: the state passes through it in plaintext (HTTPS between you and the host, but the host can
  see it). What it cannot do is *act*: commands are signed on the phone with a secret the relay never has, and the PC checks the
  signature before doing anything.

## The pieces

| Where | What |
|---|---|
| `Program.cs`, `Http.cs`, `RelayOptions.cs` | the service: gate (headers, limits, meter, log), the routes, options |
| `Security\ApiKeys.cs`, `Security\Throttle.cs` | access keys (hashes only), per-key and per-address rate limits |
| `Metering\UsageMeter.cs` | counts requests, bytes out, CPU seconds, awake seconds; says ok / near / over |
| `Relay\` | the state channels, the command queue, who is looking (phone / PC presence) |
| `Logging\RequestLog.cs` | the request log (no bodies, no keys, no query strings, masked addresses) |
| `deploy\` | `Deploy-Ibm.ps1`, `Deploy-Azure.ps1`, `Deploy-Aws.ps1` and `Common.ps1` (keys, limits, inbox) |
| `docs\IBM-Setup.md` | the account-to-running walkthrough for IBM |
| `tests\` | `Smoke.ps1` (the relay alone), `harness\` (the PC agent against two real relays), `serve\` (a rig for testing the phone app in a browser), `agent-staging\` (a durable copy of the agent, see below) |
| `Dockerfile` | the container (IBM and Azure build it from the folder `Deploy-*.ps1` assembles) |

The PC side is not here: it is the **Relay** panel and agent in `Alexander.Gui.Panels\Relay\` (hot, reloads on save), started by
`Phone\PhoneApi.cs`. `tests\agent-staging\Relay\` is a durable copy of those files that `tests\harness` compiles (the panels project is hot and must
not be built by hand): when you change the panel's files, copy them over it so the harness tests what is installed.

## Access keys

`alxr_<id>_<256 random bits>`. The relay is given only their **SHA-256 hashes** (`Relay__KeysJson`, JSON or base64/base64url of it), made on
the PC by `deploy\Common.ps1`. Each key has scopes and an optional expiry:

| Scope | Can |
|---|---|
| `agent` | the PC: push state, fetch commands, post results, hand over a note, set the revoked list, seed usage |
| `read` | the phone: read state and command answers |
| `command` | the phone: queue a (signed) command |
| `admin` | the PC only: `/v1/logs`, `/v1/keys` |

Each target gets three keys (agent, admin, phone). The keys live in `%AppData%\Alexander\Gui\relay\targets.json`, protected with Windows DPAPI for
your user. A key that is revoked (panel, or `Tools\Relay.ps1 revoke KEYID`) stops working on **every** relay the next time the agent connects.

A wrong key gets `401` and nothing else; too many wrong keys from an address are throttled.

## Routes

| Route | Scope | |
|---|---|---|
| `GET /healthz` | none | the host's probe: no key, not metered, not logged |
| `GET /relay.json` | none | `{relay, name, version}`: how the phone app recognises a relay |
| `GET /v1/status` | any | usage, level, peers, whether the PC is connected, `idlePollS` |
| `GET /v1/state/{channel}` | read, agent, admin | `projects`, `runs`, `usage` |
| `PUT /v1/state/{channel}` | agent | the PC pushes a channel (changed ones only) |
| `POST /v1/commands` | command | queue a signed command (id back) |
| `GET /v1/commands/{id}?wait=` | command, read, admin | its status and result (long poll) |
| `GET /v1/agent/next?wait=` | agent | the PC fetches commands (long poll) |
| `POST /v1/agent/result/{id}` | agent | the PC answers one |
| `PUT /v1/agent/handoff`, `PUT /v1/agent/revoked`, `POST /v1/agent/seed` | agent | a note for the next relay, the revoked key ids, restoring usage counts |
| `GET /v1/logs`, `GET /v1/keys` | admin | the request log; the key list (ids, labels, scopes, expiry: never hashes) |

## Commands are signed end to end

The phone signs each command (HMAC-SHA256 over `v1 / timestamp / nonce / method / path / query / hash of the body`) with the **signing secret**
that came to it in the pairing code. The relay passes it on without being able to make one. The PC (`RelayCommandGuard`) checks the signature,
that the clock is within 5 minutes, that the nonce was not used before, that the route is on its allow-list, and rate limits. A relay that is
taken over can read state and drop commands; it cannot run one. The phone keeps the secret as a non-extractable key in the browser.

## Limits, and moving to another relay

`Relay__Limits__RequestsPerPeriod`, `BytesOutPerPeriod`, `CpuSecondsPerPeriod`, `AwakeSecondsPerPeriod` (0 = not counted), over `Relay__Period`
(`day` or `month`, UTC). The relay says where it stands in headers on every answer: `X-Alexander-Limit` (`ok` below 80 %, `near`, `over` at 95 %),
`X-Alexander-Reset`, and `X-Alexander-Next` (the peers, once it is not `ok`).

- **near**: the PC and the phone *prefer* another relay if one is up and its meter is better.
- **over**: the relay answers `429` to everything except the cheap routes that let clients find the way on (`/relay.json`, `/v1/status`, handoff,
  seed, revoked, logs, keys). The PC writes a handoff note on the relay it leaves so a phone that arrives late is pointed at the new one.
- The phone's choice is a score: PC connected +100 (−50 if not), `ok` +20, `near` −10, the one you pinned +30, the current one +5.
- **The relay's meter is a guess made to trip first.** Set the limits *below* what your host really allows; the host's own meter is the real one.

### More than one relay

Deploy each with the others' addresses: `.\Deploy-Ibm.ps1 -Go -Peer https://the-azure-one`. Then re-run the first with `-Peer <the second>` once it exists.
`-Peer` sets `Relay__Peers` (where to send clients) and `Relay__AllowedOrigins` (so a phone that loaded its page from one relay may call the others).
The pairing code carries every enabled target, so one paste pairs the phone with all of them.

## Options (environment variables, `Relay__...`)

| Name | Default | |
|---|---|---|
| `Name` | `Alexander relay` | shown on the phone and in the panel |
| `KeysJson` | (none) | hashes, JSON or base64url of it |
| `Peers`, `AllowedOrigins` | | comma separated https origins |
| `TrustProxy` | `true` | believe the host's `X-Forwarded-*` |
| `MaxWaitSeconds` | `25` | longest long poll; `0` for a host that bills by the second (Lambda) |
| `IdlePollSeconds` | `120` | how often the PC asks while no phone is looking (this is the wait before the first command after idle) |
| `PresenceSeconds` | `90` | how long a phone counts as "looking" |
| `CommandTtlSeconds` | `300` | a queued command that nobody fetched is dropped |
| `Period`, `NearPercent`, `StopPercent`, `LingerSeconds` | `month`, `80`, `95`, `60` | the meter |
| `KeyPerMinute`, `BadKeysPer10Min` | `300`, `12` | throttles |
| `LogKeep`, `LogToConsole` | `2000`, `true` | the request log: in memory, and on the console for the host's log service |
| `DataDir` | (none) | a persistent folder for `usage.json`, if the host has one |
| `WebRoot` | (auto) | where the phone app is |

## Deploying

```powershell
cd Alexander.GUI\Alexander.ProxyServer\deploy
.\Deploy-Ibm.ps1       # dry run: prints every command, runs none
.\Deploy-Ibm.ps1 -Go   # does it
```

Same for `Deploy-Azure.ps1` and `Deploy-Aws.ps1`. All three: dry run by default; log in yourself first (they never see a password or a cloud key); make the keys
on this PC, give the cloud only the hashes; wait for `/healthz`; then protect the keys for your Windows user and drop them in Alexander's inbox
(`%AppData%\Alexander\Gui\relay\inbox`), where the agent picks them up. `-Remove` takes it down.

| | Notes |
|---|---|
| **IBM Code Engine** | the walkthrough: [`docs\IBM-Setup.md`](docs/IBM-Setup.md). Builds the image on IBM, min 0 / max 1 instance |
| **Azure Container Apps** | `az containerapp up --source` builds in a Container Registry it makes: that registry, the environment and the log workspace can cost money outside the free grant. `-Remove -DeleteGroup` removes them all |
| **AWS Lambda** | zip package, a Function URL, no API Gateway. **No long polling** (`MaxWaitSeconds=0`): the first command after idle takes a minute or two. Its memory is whatever the one warm instance holds, and concurrency is pinned to 1 (a new account may refuse: the script warns). Needs the `dotnet10` Lambda runtime: if AWS has none for you yet, use Azure or IBM |

## Testing it (nothing leaves the machine)

```powershell
# build to a scratch folder, never into the GUI's bin
dotnet build Alexander.GUI\Alexander.ProxyServer -c Release -p:OutDir=<scratch>\relay-out\
.\Alexander.GUI\Alexander.ProxyServer\tests\Smoke.ps1 -Out <scratch>\relay-out
```

`Smoke.ps1` runs the built relay on 127.0.0.1 with made-up keys and checks the routes, scopes, throttles, limits and headers. `tests\harness` runs the
PC agent against **two** real local relays (failover, handoff, restart recovery, revocation, inbox import, and that no secret reaches a log). Run no
cloud deploy to test: the scripts' dry run is the test.

## Known limits (read before relying on it)

- `Deploy-Aws.ps1` has been run for real once (2026-12-08, us-east-1): the relay is live on a Lambda Function URL and serves its routes and the phone app. `Deploy-Ibm.ps1` and
  `Deploy-Azure.ps1` have never been run against a real account (IBM's card check refused the sign-up), and the IBM free-tier numbers were not confirmed. On a new AWS account the
  reserved-concurrency step is refused, so the relay can run more than one instance. Walkthrough: [`docs\AWS-Setup.md`](docs/AWS-Setup.md).
- A command in flight when a relay goes over is lost (the phone sees a timeout and can send it again).
- State is plaintext to the host. Do not put anything on a channel you would not give the host.
- The pairing code travels by paste. It holds the phone key and the signing secret.
- One instance only on every host (state is in memory). Two would each hold half of it.
