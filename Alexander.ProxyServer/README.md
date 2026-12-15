# Alexander.ProxyServer (the relay)

A small web service that sits between **Alexander on your PC** and **the phone app**, on a free cloud host (IBM Code Engine, Azure
Container Apps, AWS Lambda). It lets the phone see your projects, workers and usage, and send commands, **without opening any port
on the PC**: the PC only ever dials out.

```
 PC (Alexander, "agent")                  relay (this project, in the cloud)                 phone (Alexander.UI.Mobile)
   PUT  /v1/state/{channel}  --------->   keeps the latest state            <---------   GET  /v1/state/{channel}
   GET  /v1/agent/next  (waits) <-----    queue of commands                  <---------   POST /v1/commands  (signed)
   POST /v1/agent/result/{id}  -------->  the command's answer              --------->   GET  /v1/commands/{id}
```

- It holds **no truth of its own**: the PC is the source. The state and the command queue live in **memory** (one instance: IBM, Azure, a
  container) or, with `Relay__Store=dynamodb`, in a **DynamoDB table every instance shares** (AWS Lambda, which starts a second instance whenever two requests
  overlap). After a restart that lost the memory the PC pushes again by itself and gives back the usage it last read. See "Where the state lives".
- No NuGet packages in the default build (the ASP.NET Core framework only). `-p:CloudHost=lambda` adds the two AWS packages (Lambda hosting, DynamoDB);
  `-p:WithDynamo=true` adds the DynamoDB one to any other build.
- It also serves the phone app (`Alexander.UI.Mobile\web`) at `/`, so any relay can install it, and the phone keeps working when one of them
  is over its limit.
- It is **not** a security boundary for your data: the state passes through it in plaintext (HTTPS between you and the host, but the host can
  see it). What it cannot do is *act*: commands are signed on the phone with a secret the relay never has, and the PC checks the
  signature before doing anything.

## The pieces

| Where | What |
|---|---|
| `Program.cs`, `Relay.App.Routes.Commands.cs`, `Http.cs`, `RelayOptions.cs` | the service: gate (headers, limits, meter, log), the routes, options. The program is the class `RelayApp` in two files: `Program.cs` holds the setup, the gate, the page files, the friend page, access requests, status and the phone's state; `Relay.App.Routes.Commands.cs` holds commands, friends, the PC's routes, the admin routes and the helpers. What used to be locals of the top-level program are its fields |
| `Security\ApiKeys.cs`, `Security\Throttle.cs` | access keys (hashes only), per-key and per-address rate limits |
| `Metering\UsageMeter.cs` | counts requests, bytes out, CPU seconds, awake seconds; says ok / near / over |
| `Relay\` | the in-memory state channels, command queue and presence (who is looking, where the PC went, revoked keys) |
| `Storage\` | the interfaces the rest of the program uses (`Contracts.cs`), the **shared** versions of the three over a table (`Shared*.cs`), the table abstraction (`IRelayTable.cs`) and its DynamoDB adapter (`DynamoTable.cs`), the factory (`RelayStores.cs`) |
| `Logging\RequestLog.cs` | the request log (no bodies, no keys, no query strings, masked addresses) |
| `deploy\` | `Deploy-Ibm.ps1`, `Deploy-Azure.ps1`, `Deploy-Aws.ps1` and `Common.ps1` (keys, limits, inbox) |
| `docs\IBM-Setup.md`, `docs\AWS-Setup.md` | the account-to-running walkthroughs |
| `tests\` | `Smoke.ps1` (the relay alone), `store\` (the stores: in memory, over a fake table with several instances, and over a real DynamoDB test table), `harness\` (the PC agent against two real relays), `serve\` (a rig for testing the phone app in a browser), `agent-staging\` (a durable copy of the agent, see below) |
| `Dockerfile` | the container (IBM and Azure build it from the folder `Deploy-*.ps1` assembles) |

The PC side is not here: it is the **Relay** panel and agent in `Alexander.Gui.Panels\Relay\` (hot, reloads on save), started by
`Phone\PhoneApi.cs`. `tests\agent-staging\Relay\` is a durable copy of those files that `tests\harness` compiles (the panels project is hot and must
not be built by hand): when you change the panel's files, copy them over it so the harness tests what is installed.

## Where the state lives

Everything the relay remembers goes through three interfaces (`Storage\Contracts.cs`): `IStateChannels`, `ICommandQueue`, `IRelayState`. The routes, the PC's agent,
the Relay panel and the phone app only ever see the HTTP API, so none of them can tell which one is behind it, and none has any cloud-specific code. `Relay__Store` picks:

| `Store` | What | For |
|---|---|---|
| `memory` (default) | this process's memory | a host that runs exactly one instance: IBM Code Engine, Azure Container Apps, a container |
| `dynamodb` | one DynamoDB table (`Relay__Table`) that every instance shares | **AWS Lambda**: a second instance starts whenever two requests overlap, and each one's own memory lost the phone's commands and the PC's answers to the other |
| `file` | one instance, its table in a file under `Relay__DataDir` (`relay-table.json`) | **a relay run at home** (`deploy\Deploy-Local.ps1`): the people it knows, what they wrote, access requests and usage counts survive a restart; no cloud |

The table has a string key `pk` and `sk` and a time-to-live on `ttl`; provisioned at 10 read / 15 write units, inside DynamoDB's always-free 25 + 25. Rows (small on purpose: capacity is
charged by row size):

| `pk` / `sk` | What |
|---|---|
| `s/<channel>`, `d/<channel>` | a state channel: its version, hash and size (small, so "what changed?" is cheap) / the same version and the JSON |
| `c/<id>` | a command: its fields, its state (`pending`, `taken`, `done`) and the answer |
| `q/<ms>-<id>` | the line the PC reads: only commands that are waiting or just taken, oldest first |
| `n/<key>#<nonce>` | "this key already sent this nonce" - a retry returns the first command and doesn't run twice |
| `m/relay` | when the PC and a phone were last seen, where the PC said to go next, the revoked keys, and when the store began |
| `u/<period>` | the usage counts of the month: each instance adds its own with an atomic add, and takes the total back |

Each change of a command's state is a conditional write (`pending` to `taken`, `taken` to `done`), so a command is handed to the PC once even when two instances look in the same moment. A
command past its time reads as expired and the table drops the row a few minutes later. A push that is the same as what is stored writes nothing. Presence is written at most every 15 s
per instance and read at most every 3 s, which is fine for the windows it feeds (a minute and more). The relay's "uptime" for the PC is the store's age, so an instance that is recycled doesn't
look like a restart and the PC doesn't give counts back.

Not shared (per instance, on purpose): the rate limits (a few instances means a few times the limit, still small), and the request log (`/v1/logs` shows the instance that answers; every instance's
log is in the host's log service, CloudWatch on AWS).

## Access keys

`alxr_<id>_<256 random bits>`. The relay is given only their **SHA-256 hashes** (`Relay__KeysJson`, JSON or base64/base64url of it), made on
the PC by `deploy\Common.ps1`. Each key has scopes and an optional expiry:

| Scope | Can |
|---|---|
| `agent` | the PC: push state, fetch commands, post results, hand over a note, set the revoked list, seed usage |
| `read` | the phone: read state and command answers (a key with **only** `read` is the home-screen widget's: it can look, never send, and is not counted as "a phone looking") |
| `command` | the phone: queue a (signed) command |
| `admin` | the PC only: `/v1/logs`, `/v1/keys` |
| `guest` | **a friend** (another person the owner shared workers with; see *Friends* below): read their own channel `share-<id>`, `/v1/status` without the queue, `GET/PUT /v1/guest/me`, queue only `POST /v1/guest/...` and read only their own commands' answers. Never in `Relay__KeysJson`: the PC registers these keys (hashes only) with `PUT /v1/agent/guests` |

Each target gets four keys (agent, admin, phone, widget: `read` only; a server made before the widget has three until `Deploy-Aws.ps1 -Update` adds the fourth). The keys live in `%AppData%\Alexander\Gui\relay\targets.json`, protected with Windows DPAPI for
your user. A key that is revoked (panel, or `Tools\Relay.ps1 revoke KEYID`) stops working on **every** relay the next time the agent connects.

A wrong key gets `401` and nothing else; too many wrong keys from an address are throttled.

## Routes

| Route | Scope | |
|---|---|---|
| `GET /healthz` | none | the host's probe: no key, not metered, not logged |
| `GET /relay.json` | none | `{relay, name, version}`: how the phone app recognises a relay |
| `GET /v1/status` | any | usage, level, peers, whether the PC is connected, `idlePollS` |
| `GET /v1/state/{channel}` | read, agent, admin | `projects`, `runs`, `usage`, `widget` (the few numbers the home-screen widget shows) |
| `PUT /v1/state/{channel}` | agent | the PC pushes a channel (changed ones only) |
| `POST /v1/commands` | command | queue a signed command (id back) |
| `GET /v1/commands/{id}?wait=` | command, read, admin | its status and result (long poll) |
| `GET /v1/agent/next?wait=` | agent | the PC fetches commands (long poll) |
| `POST /v1/agent/result/{id}` | agent | the PC answers one |
| `PUT /v1/agent/handoff`, `PUT /v1/agent/revoked`, `POST /v1/agent/seed` | agent | a note for the next relay, the revoked key ids, restoring usage counts |
| `GET /v1/logs`, `GET /v1/keys` | admin | the request log; the key list (ids, labels, scopes, expiry: never hashes) |
| `GET /friend`, `GET /f/{token}` | none | the page a friend opens (`friend.html` from the web root; the link is `/f/<id>.<key secret>.<signing secret>` since 2026-12-12, and `/relay.json` lists `"links": ["p", "k"]` for a relay that reads it: the PC makes `/f/` links only then; `/friend?k=alxg1.<code>` (2026-12-11, `"link": "k"`) and `/friend#alxg1.<code>` still work). The token reaches the server in the request line and is never logged (pages are logged as `/static`) or cached (`no-store`, `X-Robots-Tag: noindex`; the page's files are addressed from the root, `/friend.js` (and `/friend.menu.actions.js`, `/friend.page.cards.js`), because the page policy allows no `<base>`) |
| `GET /v1/guest/me`, `PUT /v1/guest/me` | guest | who the friend is; set their name (control / format characters out, 24 characters, 5 changes an hour: 429 + `Retry-After`) |
| `PUT /v1/agent/guests` | agent | the PC's list of friend keys (id, label, hash, expiry, and the owner's pick of a look + when; replaces the list; hashes only) |
| `GET /v1/agent/guests` | agent | what the relay knows about each friend: name, first seen, last seen, visits, and their own pick of a look + when |
| `GET /v1/themes` | any key | the installed looks (`web/themes/<id>/theme.json`): id, name, description, files |
| `PUT /v1/guest/me` `{"theme": "<id>"}` | guest | the friend picks a look of their own (an id from `/v1/themes`, else 400; 20 changes an hour: 429). Same route as the name |
| `POST /v1/guest/requests` | guest | a friend writes to the owner: `{"type": "theme\|feature\|problem\|other", "text": "..."}` - 2000 characters (413), 3 an hour (429), at most 10 waiting (429), kept 30 days; 201 |
| `GET /v1/agent/guest-requests`, `POST /v1/agent/guest-requests/ack` `{"ids": [...]}` | agent | the PC fetches what friends wrote, keeps its own copy, then acks: the relay deletes them |
| `GET /v1/access/status` | none | `{"open": bool}`: is the "ask for access" form on (the owner switches it on) |
| `POST /v1/access/request` | none (public, guarded) | `{name, note, key, device, poll}`: a person asks for access. 403 `closed` while off (nothing stored), 413 over 1 KB, 400 junk, 409 one already waiting from that device, 429 (+ `Retry-After`) over 5 an hour per address / blocked device / 50 waiting; 201 `{id}` |
| `GET /v1/access/{id}` | none + header `X-Access-Poll` | `{state: pending\|approved\|declined, bundle?: {epk, n, ct}}`; 404 for anything else (a wrong id and a wrong secret look the same); 40 a minute |
| `DELETE /v1/access/{id}` | none + header `X-Access-Poll` | the person forgets the request (after taking the answer) |
| `GET /v1/agent/access`, `PUT /v1/agent/access/{id}` `{epk, n, ct}`, `POST /v1/agent/access/{id}/deny` `{"block": bool}` | agent | the PC fetches the waiting requests (name, note, public key), hands over the sealed link (ciphertext only; anything beyond epk / n / ct is dropped), or declines (block: that device is turned away for 7 days) |

## Commands are signed end to end

The phone signs each command (HMAC-SHA256 over `v1 / timestamp / nonce / method / path / query / hash of the body`) with the **signing secret**
that came to it in the pairing code. The relay passes it on without being able to make one. The PC (`RelayCommandGuard`) checks the signature,
that the clock is within 5 minutes, that the nonce was not used before, that the route is on its allow-list, and rate limits. A relay that is
taken over can read state and drop commands; it cannot run one. The phone keeps the secret as a non-extractable key in the browser.

## Friends (a token for another person)

The owner can give someone a link that opens a page of their own (`/f/<id>.<key secret>.<signing secret>`; links made before 2026-12-12 are `/friend?k=alxg1.<code>` and `/friend#alxg1.<code>` and still work) showing only the workers shared with them. It is a fifth kind of key, scope `guest`, and it is
built so that a friend's token can never be the owner's: the relay refuses (403) everything that isn't explicitly theirs.

- **Registered by the PC**, not by the deploy: the Relay panel makes the token (`alxr_<id>_<secret>`, the id is the label the owner sees), keeps only its hash, and the agent sends the hashes to every enabled relay
  with `PUT /v1/agent/guests` (and again after a relay restart; a friend's id also goes on the revoked list). The relay stores the list (shared store: row `g`/`keys`, profiles `p:<id>`) and every instance picks it up.
  Revoking a friend removes the key everywhere at once, and the PC overwrites their channel with `{"v":1,"revoked":true}`.
- **Addresses and blocking** (`GuestBook.SeenAsync(id, now, ip, device, visit)`, `SessionsAsync`, `IsBlocked`; `GuestRules.NormalizeIp`, `Device`): every request with a friend's key notes the address it came from (`Http.ClientIp`: the last `X-Forwarded-For` element when behind the cloud's front door) and a device summary from the User-Agent; the PC lists them (`GET /v1/agent/guests` → per friend `sessions:[{ip, device, firstSeen, lastSeen, hits}]`, newest 20) and sends per key `blocked:[...]` (20 at most) with `PUT /v1/agent/guests`. A blocked address gets `403 {"error":"blocked"}` from that friend's key on every route; the try is not a visit. In the table: rows `g`/`s:<id>|<ip>` with a 45-day TTL (writes at most every 30 s per row), removed with the friend; at most 12 new addresses an hour per friend. IPv6 is kept and blocked as its /64. An address is never in the request log.
- **What a friend's token can do**: read channel `share-<own id>` (the PC builds it per friend: only the workers shared with them, as the page needs them); `GET /v1/status` (their own channel only, no queue
  counts); `GET`/`PUT /v1/guest/me` (their name: a label for the owner's list, never authorization); `POST /v1/commands` only for `POST /v1/guest/...` (answers and "carry on", **signed with a secret of that
  friend**, which the relay never has) and `GET /v1/commands/{id}` only for their own commands. Everything else (the other channels, the command queue, the PC's work queue, logs, key list, other
  friends' channels, `PUT` anything) is 403, and `Smoke.ps1` checks each of them.
- **What the PC then does** is not the relay's business: `RelayCommandGuard` in friend mode accepts only those two routes, with stricter limits (30 answers and 6 runs an hour, 8000 characters) and the friend's own secret;
  `PhoneFriends` accepts only workers shared with that friend (by an id made just for them), only when the owner switched "may answer" on for them, never a worker that may change files outside its folders.
  See `ARCHITECTURE.md` section 7.6.
- **A look per friend** (`Storage\Themes.cs`, `web\themes\<id>\`): a theme is a **folder of static files we ship with the page** (`theme.json` manifest + optional `theme.css`, `theme.js`, `icon.html`), found by the relay itself
  (`ThemeRegistry`, re-read at most every 60 s, 24 at most, `default` always there); a friend never supplies one, they only pick an id from the list. The owner picks a friend's look in the Relay panel, the friend picks their
  own in their page's menu: **the newer pick wins** (`GuestRules.Effective`: the owner's `theme`/`themeAt` in the key list against the friend's profile `Theme`/`ThemeAt`, a tie goes to the friend), the page remembers it too
  (local storage fallback). An unknown id is never served: the page falls back to `default`. Nothing about a look can touch the pairing link `/f/<token>`.
- **What a friend can write** (`POST /v1/guest/requests`): the one thing a friend token may WRITE besides its name and look. Free text from a stranger: stored as plain text in a bounded box (10 waiting per friend, 3 an hour,
  2000 characters, TTL 30 days; table rows `q:<ms>-<id>` in a shared store), never rendered as markup, never in a path or command, never logged (only "request posted"). The PC pulls them (`RelayAgent`), keeps its own copy in
  `requests.json`, then acks. **Nothing in the relay or on the PC feeds a request to an AI or a worker.**
- **Asking for access** (`Storage\Access.cs`, `AccessBook`; table rows `a`/`cfg` and `a`/`r:<id>`, `ai`/`i:<hash of address>` and `ai`/`b:<device>`): a public page (`/access`, or `/friend` with no link) lets a person ask for access
  instead of being sent a link. **Off until the owner switches it on** (the PC says so in `PUT /v1/agent/guests` as `"access": true|false`; a list that doesn't say leaves it as it was). While off a request is `403 closed`
  and nothing is stored. A request holds the name (<= 40), the note (<= 300), the person's PUBLIC key, a hash of their poll secret and a hash of their address (never the address): 7 days; after a decision 24 hours; a
  decline is told once and deleted. The relay never holds anything that opens the link: the PC seals it (ECDH P-256 + HKDF-SHA256 + AES-256-GCM, request id as salt and extra data) to the person's key and the relay
  stores only `{epk, n, ct}`. Guards: 1 KB body, 5 a hour per address, 50 waiting, one per device, block per device, control characters out, nothing logged. These public calls count towards the meters.
  A relay deployed before this answers 404 to the new routes: the PC notes it once and looks again every 10 minutes. Needs `Deploy-Aws.ps1 -Go -Update`.
- **A relay deployed before friends existed** answers 404 to `PUT /v1/agent/guests`: the agent notes "doesn't know friends yet" and carries on (the Relay panel says to deploy it again). Friends need
  `Deploy-Aws.ps1 -Go -Update` (or the other deploy) with this code. Looks and requests need a deploy of this version too: a relay without them answers 404 to `/v1/themes` and `/v1/agent/guest-requests`; the agent then keeps the
  built-in list of looks (Default, Candy), notes "this relay has no box for friends' requests yet" once and looks again every 10 minutes.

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
| `DataDir` | (none) | a persistent folder for `usage.json`, if the host has one; with `Store=file` also where `relay-table.json` lives |
| `Store` | `memory` | `memory`, `dynamodb` or `file` (see "Where the state lives"; `dynamodb` needs the AWS build; `file` needs `DataDir`) |
| `Table`, `Region`, `DynamoEndpoint` | `alexander-relay`, (the host's), (AWS) | the DynamoDB table, its region, and an address for a local DynamoDB instead of AWS |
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
| **This PC** (for testing at home) | `.\Deploy-Local.ps1` (dry run), `-Go` (install + start: new keys, handed to Alexander as a target of kind `local`), `-Go -Update`, `-Start`, `-Stop`, `-Status`, `-Go -Remove [-Purge]`. Runs this same relay on `127.0.0.1:47940` with `Relay__Store=file`: no cloud, no login. Phones and friends need an https address in front of it: `tailscale serve --bg --https=8443 http://127.0.0.1:47940`, then `-Go -Update -PublicUrl https://<this-pc>.<tailnet>.ts.net:8443` (the script never runs tailscale). The table file holds hashes and public data only; a damaged one is set aside and the relay starts empty (the PC gives its list of friends back when it connects). `ARCHITECTURE.md` 7.9 |
| **IBM Code Engine** | the walkthrough: [`docs\IBM-Setup.md`](docs/IBM-Setup.md). Builds the image on IBM, min 0 / max 1 instance |
| **Azure Container Apps** | `az containerapp up --source` builds in a Container Registry it makes: that registry, the environment and the log workspace can cost money outside the free grant. `-Remove -DeleteGroup` removes them all |
| **AWS Lambda** | the walkthrough: [`docs\AWS-Setup.md`](docs/AWS-Setup.md). Zip package, a Function URL, no API Gateway, and (default `-Store dynamodb`) a DynamoDB table every instance shares. **No long polling** (`MaxWaitSeconds=0`): the first command after idle takes a minute or two. `-Update` upgrades a function that is already there and keeps its keys. `-Store memory` is the original pipeline (one instance's memory, concurrency pinned to 1 - a new account is refused that). Needs the `dotnet10` Lambda runtime: if AWS has none for you yet, use Azure or IBM |

## Testing it (nothing leaves the machine)

```powershell
# build to a scratch folder, never into the GUI's bin
dotnet build Alexander.GUI\Alexander.ProxyServer -c Release -p:OutDir=<scratch>\relay-out\
.\Alexander.GUI\Alexander.ProxyServer\tests\Smoke.ps1 -Out <scratch>\relay-out
```

`Smoke.ps1` runs the built relay on 127.0.0.1 with made-up keys and checks the routes, scopes, throttles, limits and headers. `tests\harness` runs the
PC agent against **two** real local relays (failover, handoff, restart recovery, revocation, inbox import, and that no secret reaches a log). Run no
cloud deploy to test: the scripts' dry run is the test.

`tests\store` tests the stores themselves (it compiles the relay's own source files): the in-memory ones; the shared ones over a fake table, as one instance and as **several at once** (a
command queued on one, handed over on another, answered on a third, read on a fourth; twelve commands taken by three instances at the same moment, each exactly once; sixteen
pushes to one channel at once; usage counts that add up; a table that is down). With `ALX_TEST_TABLE=<name>-test` set and the AWS CLI signed in, the same checks also run against a real
DynamoDB table (only a name ending in `-test`: the test empties it).

```powershell
dotnet build Alexander.GUI\Alexander.ProxyServer\tests\store -c Release -p:OutDir=<scratch>\store\
dotnet <scratch>\store\Store.dll
```

## Known limits (read before relying on it)

- `Deploy-Aws.ps1` was run for real once (2026-12-08, us-east-1) in the original `memory` form: the relay went live on a Lambda Function URL and served its routes and the phone app, but
  on a new AWS account the reserved-concurrency step is refused, so Lambda ran more than one instance and the phone's commands were lost between them (confirmed 2026-12-09 from the relay's
  own log). The DynamoDB store (`-Store dynamodb`, the default) is the fix: tested against a fake table with several instances, then deployed with `Deploy-Aws.ps1 -Go -Update` on 2026-12-09 and
  checked read-only afterwards: the table is active (10 / 15 units, time-to-live on), the function has `Relay__Store=dynamodb`, the PC agent reconnected and the relay wrote its first rows. **Not yet confirmed:
  a command sent from the real phone reaching the PC and its answer coming back** (the original bug), and the adapter's behaviour under real load.
  `Deploy-Ibm.ps1` and `Deploy-Azure.ps1` have never been run against a real account (IBM's card check refused the sign-up), and the IBM free-tier numbers were not confirmed.
- A command in flight when a relay goes over is lost (the phone sees a timeout and can send it again).
- State is plaintext to the host. Do not put anything on a channel you would not give the host.
- The pairing code travels by paste. It holds the phone key and the signing secret.
- With the default `memory` store, one instance only (state is in memory): two would each hold half of it. A host that can't be pinned to one needs the shared store (so far: DynamoDB, on AWS).
- A shared store makes each request cost a few reads and writes of the table. The table is sized inside DynamoDB's always-free allowance, but the relay's own usage meter doesn't count those units: watch
  the table's consumed capacity in the AWS console if you push the request limit up.
- Two instances pushing the **same channel** in the same instant (the PC pushes one channel at a time, so this should not happen) could briefly show one's content under the other's version; the next
  push puts it right.
