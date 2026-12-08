# Putting the relay on IBM Cloud, step by step

This walks you from "no IBM account" to "the phone app answers from IBM". You do the parts that need you (the account, the card,
the login); `deploy\Deploy-Ibm.ps1` does the rest. **Nothing in here is done for you**: the script never creates an account,
never types a password and never runs until you add `-Go`.

What you end up with: one small app on **IBM Cloud Code Engine** that scales to zero when nobody is using it. Alexander on your
PC pushes its state up to it, and your phone reads it from there and sends commands back. Your PC opens no port.

A word on numbers: IBM's public pages (checked 2026-12-08; the docs page "Pricing for Code Engine" is dated 2026-01-27) say Code Engine has a
**free tier** and a **Pay-as-you-go** plan, and that you are billed for vCPU and memory while the app runs, for incoming HTTP calls, **and for
build time** (the time to build or pull the image counts too). They do **not** print the free-tier amounts: those are on the pricing section of
the Code Engine page in your own console (<https://cloud.ibm.com/codeengine/overview#pricing>, after you log in). So none of the limits below
are confirmed. Read that section (step 1) before you rely on "free", and keep the spending notification of step 7 on.

## 1. Make the account (you, in a browser)

1. Open <https://cloud.ibm.com> and choose **Create an account**.
2. The sign-up page goes through five stages: **Account information** (email + password, or "Sign up with Google" / "Red Hat"), **Verify
   email** (IBM mails you a code to type in), **Personal information** (name, country), **Account notice** (terms), **Create account**.
   The password goes to IBM's page, not to Alexander or to me.
3. IBM asks for a **credit card**. The sign-up page says: "We ask for your credit card to verify your identity. You will not be charged for
   any usage within the free tier." It also advertises a **200 USD credit for 30 days** on any product. The card is also what pays for anything
   beyond the free allowance. If you would rather not give one, you can stop here: the relay then has to live on Azure or AWS instead (or on
   whichever host you do have an account with; the other two scripts work the same way).
4. Once you are in the console, look at what **Code Engine** says about its free usage (search "Code Engine" in the top bar, then
   its pricing / plan page). Write down the monthly allowance of requests, vCPU-seconds and GB-seconds. You will pass them to the
   script in step 5 if they differ from its defaults.
5. If the console says Code Engine needs a plan upgrade (for example "Pay-as-you-go"), that is the plan that bills you past the
   allowance. It is your call. Everything the relay does is built to stay far below it, and step 7 makes IBM tell you if it does not.

## 2. Install the command line tool (once)

The IBM Cloud CLI: <https://cloud.ibm.com/docs/cli?topic=cli-getting-started>. Pick the Windows installer, run it, and open a **new**
PowerShell window so `ibmcloud` is on the path. Check it:

```powershell
ibmcloud --version
```

You do not install the Code Engine plugin yourself: the script adds it the first time.

## 3. Log in (you, once per session)

```powershell
ibmcloud login --sso
```

It prints a link and asks for a one-time code: open the link in your browser, sign in there, copy the code back. That is the only
place a password is involved, and it is IBM's page. If your account has several IBM accounts, it asks which one.

## 4. Look before you leap: the dry run

```powershell
cd 'C:\(Work)\(Sys0)\Alexander\Alexander.Prototype\(WORKING)\Alexander.GUI\Alexander.ProxyServer\deploy'
.\Deploy-Ibm.ps1
```

With no `-Go` it prints every command it **would** run and runs none: no login, no cloud call, no cost. Read it. In short it will:

| Step | What happens on IBM |
|---|---|
| plugin | installs the `code-engine` plugin if it is missing |
| region | `ibmcloud target -r us-south -g Default` (change with `-Region`, `-ResourceGroup`) |
| project | selects the Code Engine project `alexander-relay`, or creates it |
| settings | stores the relay's settings (name, **key hashes**, limits) as a config map |
| app | builds the relay image **on IBM** from a temp copy of the source, then runs it: 0.25 vCPU, 0.5 GB, **at most one** instance, **zero** when idle |

The keys it makes are generated on your PC. IBM only ever gets their hashes (a hash cannot be turned back into a key); the keys
themselves go, protected for your Windows user, into Alexander's relay folder (`%AppData%\Alexander\Gui\relay`).

## 5. Do it

```powershell
.\Deploy-Ibm.ps1 -Go
```

The first build takes a few minutes. When the app answers `/healthz` the script writes the keys to Alexander's inbox and prints the
address, something like `https://alexander-relay.xxxxxxxxxxx.us-south.codeengine.appdomain.cloud/`.

Useful options:

| Option | Meaning |
|---|---|
| `-Name`, `-Project` | the app and its project (lower case, digits, dashes) |
| `-Requests`, `-BytesOut`, `-CpuSeconds`, `-AwakeSeconds` | where the relay **stops itself** per month. The defaults (60 000 requests, 4 GB out, 50 000 CPU s, 250 000 awake s) are cautious guesses, not IBM's numbers: replace them with ones from step 1. A 0 means "do not count that one" |
| `-Peer https://other-relay...` | another relay of yours, so a phone is sent there when this one is near its limit (see "More than one relay" in the README) |
| `-Remove` | takes the app down (add `-DeleteProject` to remove the project too) |

## 6. Connect Alexander and the phone

1. Alexander notices the new server by itself (it reads the inbox every few seconds). Open the **Relay** panel (System group).
   The target is listed there. The relay is **off** until you press **Turn on**: nothing is sent to the cloud before that.
2. Press **Copy pairing code**. It holds the phone's key and the secret that signs its commands, so paste it only into the phone app.
3. On the phone, open the address the script printed (in Chrome, then menu > *Add to Home screen*). Paste the code. Clear the clipboard.
4. Your projects and workers should appear. The first command you send after the PC has been idle can take up to two minutes (the PC
   asks for commands only every 120 s while no phone is looking, to spare the allowance); once the phone is open it is a few seconds.

`.\Tools\Relay.ps1 status` shows the same as the panel from a terminal.

## 7. Keep an eye on the bill

- In the IBM console: **Manage > Billing and usage > Spending notifications**. Make one, at an amount you would not mind. IBM's meter is
  the real one; the relay's own meter only tries to stay below it.
- The Relay panel shows each server's meters (requests, bytes, CPU, awake time) against the limits you set. At 80 % the phone and the PC
  start moving to the next relay you linked; at 95 % the relay stops answering until the period resets.
- Only the PC can read the relay's log: `.\Tools\Relay.ps1 log`, or the *Server log* button on its card.

## 8. Taking it down

```powershell
.\Deploy-Ibm.ps1 -Go -Remove
```

then press **Remove** on its card in the Relay panel. To delete everything including the project: add `-DeleteProject`.

## If something goes wrong

| What you see | Try |
|---|---|
| `'ibmcloud' is not installed` | step 2, and open a new PowerShell window |
| `Not logged in to IBM Cloud` | step 3 again (the login expires) |
| a step fails with a quota or "plan" message | the account may not have Code Engine yet: step 1.5. Nothing is left half-made except possibly the project: `-Remove -DeleteProject` clears it |
| the build fails | `ibmcloud ce buildrun list` then `ibmcloud ce buildrun logs --name <the newest>` |
| `did not answer /healthz in four minutes` | `ibmcloud ce application get --name alexander-relay` and `ibmcloud ce application logs --name alexander-relay`. The keys were **not** saved (they were only in memory), so run the script again |
| the phone says every relay rejected its key | the phone was paired before keys were replaced: **Copy pairing code** again and paste it |
