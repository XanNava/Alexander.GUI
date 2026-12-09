# Alexander.UI.Mobile (the phone app)

Alexander's projects and workers on an Android phone: see them, run, resume, continue, stop, answer a worker's questions, and get a push when one
ends. A **PWA**: plain HTML / CSS / JavaScript, no build step, no framework, no inline script or style (strict CSP). It lives in `web\` and is
installed from the browser (Chrome, menu > *Add to Home screen*).

It was `Alexander.GUI\Phone\web` until 2026-12-08. The code is unchanged by the move; the GUI's gateway and the relay both look for `Alexander.UI.Mobile\web` first.

## Two ways it reaches the PC

| | Direct (Tailscale) | Through a relay (cloud) |
|---|---|---|
| Served by | the GUI's phone gateway on the PC (`tailscale serve`) | any relay (`Alexander.ProxyServer` serves these same files at `/`) |
| Needs | the PC on, the phone on the tailnet | the relay up; the PC may be anywhere it can reach the internet |
| Login | owner account (password) + session cookie | a pairing code: the phone's access key + the signing secret |
| Files | `index.html`, `app.js`, `style.css`, `sw.js` ... | the same, plus `relay.js` and `relay-ui.js` |

The app decides which by asking the server it was loaded from: a server that answers `/relay.json` is a relay (relay mode), anything else is the PC's gateway.
Relay mode puts `Relay.api(...)` under the same `api()` the rest of the app calls, so the project / worker screens are the same in both.

## Files

| File | |
|---|---|
| `index.html`, `manifest.webmanifest`, `icon*.png|svg` | the shell and the install bits |
| `app.js` | the app: routes (`#/` projects, `#/p/<id>` a project's workers, `#/w/<id>` a worker, `#/s` security, `#/r` relay servers), the screens, polling (`every()`), the API calls |
| `relay.js` | relay mode: the pairing code, the signing key (a non-extractable CryptoKey in IndexedDB), the pool of relays and failover, the cached reads, signed commands |
| `relay-ui.js` | the two relay screens: pairing, and "servers" (status, per-relay meters, pin one) |
| `share-ui.js` | the owner's drop-down menu (top right, next to the gear): **Share workers...** (tick workers, then choose who sees them), **Friends** (`#/f`: the list of people with a link) |
| `friend.html`, `friend.js` | the page a friend opens (`/friend#alxg1.<code>`): what was shared with them, their name (in the page's drop-down menu), and, only if the owner allowed it, answering. Its own file: it loads none of the owner's scripts |
| `style.css` | all styling (dark) |
| `sw.js` | the service worker: caches the shell so the app opens offline, shows the last state, never caches the API |

## How relay mode works (`relay.js`)

- **Reads** go to `GET /v1/state/{projects,runs,usage}` and are cached 6 s (a full re-read every 60 s); when every relay is unreachable the last state is shown, marked stale.
- **Everything else** (run, stop, answer, edit ...) is a **signed command**: `POST /v1/commands`, then it waits on `GET /v1/commands/{id}?wait=` for the PC's answer. The first
  command after the PC has been idle can take up to the relay's `idlePollS` (120 s by default) because the PC is only checking that often; the screen says so and its deadline stretches to match.
  If no relay has the PC connected, it refuses at once instead of queueing.
- **Failover**: it probes every 20 s (all relays when in trouble). A relay is classed *down*, *over* (429 or `X-Alexander-Limit: over`), or *rejected* (the key is not accepted) and the next best one takes over.
  The ranking: PC connected +100 (−50 if not), level `ok` +20, `near` −10, pinned +30, current +5. A handoff note from the PC (it moved relays) is followed.
  If every relay rejects the key, the app goes back to the pairing screen instead of showing an error with no way out.
- Calls between relays need each relay to list the others in `Relay__Peers` and `Relay__AllowedOrigins` (the deploy scripts' `-Peer`).
- The **pairing code** `alxp1.<base64url JSON>` carries `{targets: [{name, url, key}], sign}`. It comes from the Relay panel (*Copy pairing code*) or `Tools\Relay.ps1 pair`. Paste it once; clear the clipboard.

## Sharing with friends (`share-ui.js`, `friend.js`)

- **The owner's side**: the menu button (three dots) next to the gear. *Share workers...* turns the workers lists into tick lists (the bar at the bottom counts them; they stay ticked while you move between
  projects); *Share...* shows who has a link (name, label, last used, "may answer") and either shares or stops sharing the ticked workers with the ones you choose (`POST /v1/shares`, a signed command). *Friends*
  lists them. Links are made, switched to "may answer" and revoked in the Relay panel on the PC, not here (a token made over the relay would pass through the relay).
- **A friend's side** (`friend.html` + `friend.js`, served by the relay at `/friend`): the link's code is in the `#fragment`, taken out of the address bar at once and kept in this browser (token in local
  storage, signing secret as a non-extractable key in IndexedDB). The page reads one channel (`GET /v1/state/share-<id>`, long poll), shows each shared worker (name, state, TL;DR if one exists, the end of its last
  output, its questions) and a menu with a **name field** (`PUT /v1/guest/me`: a label for the owner, not a password). If the owner allowed it, each worker with open questions gets answer boxes and
  *Send* / *Send & carry on*: signed `POST /v1/guest/answers` and `/v1/guest/continue`, carried by the relay like the owner's commands. It fails over between the relays in the link like the owner's app.
- Everything from the PC or from a person is drawn with `textContent`, nothing is inline (the CSP), and the friend page never loads `app.js` / `relay.js`.

## The home-screen widget

`widget\` is a small **native Android app** (not part of this PWA: a PWA can't draw a home-screen widget) with two widgets, small and medium: PC online / offline and last seen, how many workers are
running / waiting for an answer / failed, and which relay answered. It holds a separate **read-only** key, so it can look but never send a command. Build, install, pairing and limits:
`widget\README.md`.

## Run it by hand

The relay serves the folder as it is (`Alexander.ProxyServer`'s build copies `web\` beside the program). For a quick look without a cloud: build the relay to a scratch folder
and run it with a made-up key, or use the rig in `Alexander.ProxyServer\tests\serve`: it starts two real local relays (the first serves these files) and the real PC agent over
a fake phone API, and writes what a browser needs (addresses, a pairing code) to a file. Nothing in it touches a cloud or a real worker.

## Known gaps

- The service worker could not be registered in the in-app browser used for testing (it reported an unknown error fetching the script): it is untested on a real phone.
- Android Chrome is the only target considered; iOS is not tried.
