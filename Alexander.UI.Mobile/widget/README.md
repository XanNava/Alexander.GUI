# Alexander widget (Android home screen)

A glance at Alexander from the home screen, without opening the phone app: is the PC there, what is running, what is waiting for you. Two sizes
(small 2x1, medium 4x2), a refresh button on each, and a tap anywhere else opens the phone app.

| | |
|---|---|
| Small | PC online / offline + when it was last seen, "2 running · 1 waiting", the refresh button |
| Medium | the same, plus the numbers (running / waiting / failed / workers) as tiles, the names of the workers waiting for an answer (or running), which relay answered and when |
| Tap | the widget (not the refresh button) opens the phone app: it opens the address of the relay that answered last (the relay serves the phone app at `/`), so the installed Alexander app opens if Android links that address to it, otherwise the browser does. Before the code is pasted, a tap opens the setup screen |
| Refresh | the round arrow: one request now (two taps within 10 s count as one). Otherwise the phone refreshes it every 15 minutes while a widget is on a screen |

It is a **native Android app** (`com.alexander.widget`, plain Java, no libraries, about 40 KB) rather than part of the phone PWA, because a PWA cannot draw a home-screen widget.
Samsung's launcher (One UI) uses the standard Android widget mechanism; nothing here is Samsung-specific.

## What it can and can't do

- It holds a **read-only key** (`read` scope only, label `<server> widget`). It can read `/v1/status` and `/v1/state/widget`. It can **not** send a command, run a worker, pull the PC's work,
  change state or read the server's log (the relay answers 403; `Smoke.ps1` and the agent harness check each of these). It does not hold the signing secret either, so even a leaked widget code cannot
  make the PC do anything.
- It is **not** "a phone looking": the relay lets the PC stay in its slow rhythm while only a widget reads (only a key with `command` counts as a phone), so the widget does not wake the PC up
  or use up the relay's free allowance. At 15-minute polls (two requests each: status, then the widget channel) it is about 200 requests a day on the relay that answers, plus a few more per tap.
- The key lives in the app's private storage, sealed with an Android Keystore key (AES-GCM, not exportable). The app has no backup (`allowBackup=false`), only the INTERNET permission, no
  log lines and no analytics. Its one window (the setup screen) can't be screenshotted and hides what is pasted. Connections are https only (a plain-http address is accepted only on loopback,
  for tests), redirects are not followed, answers are capped at 100 KB.

## Getting it onto the phone

1. **Build** (on the PC; needs the Android SDK build-tools + platform and a JDK, no Gradle, nothing is downloaded):

   ```powershell
   .\Alexander.UI.Mobile\widget\Build-Widget.ps1            # writes %AppData%\Alexander\Widget\Alexander-Widget.apk (signed with a key made once, kept there)
   .\Alexander.UI.Mobile\widget\Build-Widget.ps1 -Install   # the same, then `adb install -r` to a phone with USB debugging on
   ```

   The script prints the APK's SHA-256. Without `-Install`, copy the APK to the phone (USB cable, or a file share you trust) and open it; Android asks to allow installing from that app once.
   The signing key (`widget.keystore`, its password protected for your Windows user) stays on this PC: keep it, an update must be signed with the same one.
2. **Make the code on the PC**: Relay panel > *Copy widget code*, or `.\Tools\Relay.ps1 widget`. It is on the clipboard (`-Show` prints it). It starts `alxw1.` and holds only the read-only key(s).
3. **On the phone**: open the app "Alexander widget", *Paste*, *Save* (it clears the clipboard where Android allows). Then: touch and hold the home screen > Widgets > Alexander > pick a size.

To stop it: the app's *Forget the key* button, then remove the widget; to make the key useless everywhere: `.\Tools\Relay.ps1 revoke <widget key id>` (the id is in `targets.json`, `widgetKeyId`),
or `Deploy-Aws.ps1 -Go -Update -NewWidgetKey` which replaces it (the old one stops working) and hands the new one to Alexander's inbox.

## What it needs on the PC side

| Piece | Where | Why |
|---|---|---|
| A widget key in the relay's key list | `Deploy-Aws.ps1 -Go -Update` adds one (a new function gets one from the start; the other keys are untouched) | the relay only accepts keys whose hash it holds |
| The `widget` channel | the Relay agent pushes `GET /v1/widget` of the phone API every 30 s (240 s when nobody is looking): `{projects, workers, running, waiting, failed, runningNames[], waitingNames[]}`, names clipped to 5 x 60 characters | it is what the widget shows besides "PC online" (which the relay knows itself) |
| The key on this PC | `relay\targets.json` (`widgetKey`, DPAPI-protected), filled from `relay\inbox\<server>.widget.json` by the agent | so the panel / `Relay.ps1 widget` can make the code |

**Until all three are in place the widget shows "Key rejected" (the relay does not know the key), "No answer yet", or an empty / old summary.** It also needs the server to be reachable:
with the AWS login expired nothing can be deployed (the relay itself keeps running). The relay has used the shared DynamoDB store since 2026-12-09, so every Lambda instance answers from
the same data (with the old in-memory store the widget could have asked an instance the PC had never pushed to, and seen nothing).

## How it works

`Fetcher` asks the relays in the same order the phone app does (PC online +100 / −50, level `ok` +20, `near` −10, `over` −40, the last good one preferred, at most 4), probing
`GET /v1/status` (always allowed for any key) and then `GET /v1/state/widget`, and stops at the first relay that has the PC online and isn't over its limit. A relay that is down, over
its limit (429) or rejects the key is skipped; if none answers, the widget keeps the last good answer and says why it is old ("Relay unreachable - showing the answer from 12 min ago").
After 45 minutes without a fresh answer the dot turns amber and the text says "(old)".

`Refresher` runs the network work in a JobService (a one-off job for a tap / new widget / the system's own update, a 15-minute periodic one while a widget exists); `Render` draws both sizes
as RemoteViews from the stored `Summary`. The words are in `Text` (pure functions, tested), the code parser in `Pairing` (refuses `alxp1.` phone codes, never echoes a key), the JSON reading in `Json`.

## Files

| | |
|---|---|
| `AndroidManifest.xml`, `res\` | one activity (setup), two widget receivers, one job service; layouts for the two sizes |
| `src\com\alexander\widget\` | `Json`, `Pairing`, `Summary`, `Text`, `Transport`, `Fetcher` (pure: tested on a plain JDK) · `SecretBox`, `Store`, `Render`, `Refresher`, `RefreshJob`, `WidgetBase`, `Small/MediumWidget`, `SetupActivity` (Android) |
| `Build-Widget.ps1` | aapt2 / javac / d8 / zipalign / apksigner, no Gradle |
| `tests\Run-Tests.ps1` | compiles the pure classes + `WidgetTests.java` and runs them (fake relays and made-up keys only): `.\Alexander.UI.Mobile\widget\tests\Run-Tests.ps1` |

## Not verified

It has been built, signed and checked with `aapt2 dump badging` and `apksigner verify`, and its logic is tested (parsing, ranking, failover, wording, secret handling) on a plain JVM. It has **not**
been run on a phone or an emulator: the layouts, the sealed storage on a real Keystore, JobScheduler timing under Samsung's battery management and the look in One UI are untested. If the widget
stops updating on a Samsung phone, set the app's battery usage to "Unrestricted" (Settings > Apps > Alexander widget > Battery).
