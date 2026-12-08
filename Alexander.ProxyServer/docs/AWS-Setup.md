# Putting the relay on AWS Lambda, step by step

From "no AWS account" to "the phone app answers from Lambda". You do the parts that need you (the account, the card, the sign-in);
`deploy\Deploy-Aws.ps1` does the rest. It never creates an account, never types a password or key, and does nothing until you add `-Go`.

What you end up with: one Lambda function with a public **Function URL** (no API Gateway). Alexander on your PC pushes its state to it and
your phone reads it and sends commands back. Your PC opens no port.

## What to know before you start

- **Plans (checked on AWS's Free Tier page, 2026-12-08).** The **Free plan** gives $100 in credits at once and up to $100 more for trying services, "over 6 months",
  with no surprise bills; the page says the account **closes on its own 6 months after you open it or when the credits run out**, whichever comes first. The **Paid
  plan** is pay-as-you-go, does not auto-close, and can bill you. Lambda is among the services AWS lists as "always free within monthly usage limits" on both plans;
  I did not get Lambda's exact numbers, so read them on the Lambda pricing page. A relay you want to keep needs the Paid plan before month 6.
- **The runtime.** AWS's runtime list has `dotnet10` (Amazon Linux 2023), which is what the script uses.
- **Lambda has no long polling here.** The relay runs with `MaxWaitSeconds=0`, so the first command after idle takes a minute or two, and its memory (state, usage
  counts) is whatever one warm instance holds; the PC re-pushes after a recycle. Concurrency is pinned to 1 (a new account may refuse: the script warns).
- **Function URLs now need two permissions** (AWS docs, "Control access to Lambda function URLs"): `lambda:InvokeFunctionUrl` and `lambda:InvokeFunction`. The script adds both.
  The URL is public by design: the relay checks its own access keys, and a wrong key gets 401 and nothing else.

## 1. Make the account (you, in a browser)

Sign up at <https://aws.amazon.com/free/>: root email, account name, a code mailed to you, a password, contact details, a card, a phone code, then the plan choice.
Keep the card number and password out of chat and out of files.

## 2. Secure the root login (you, in the console)

The root user can do anything and cannot be limited. After the first sign-in: turn on **multi-factor authentication** for it (account menu > *Security credentials* >
MFA > add a device: an authenticator app or a passkey), then do not use root for anything else.

## 3. A spending alert (you, in the console)

*Billing and Cost Management* > *Budgets* > *Create budget* > the **Zero spend budget** template, with your email: it mails you the moment anything costs more than a cent.

## 4. A login for the command line, with only the rights the script needs (you, in the console)

1. *IAM* > *Policies* > *Create policy* > the **JSON** tab. Paste the contents of [`aws-deploy-policy.json`](aws-deploy-policy.json) (next to this file), name it `alexander-relay-deploy`.
   It lets one login create, update and delete a Lambda function and a logs-only role **whose names start with `alexander-`** (the script's defaults), and nothing else.
2. *IAM* > *Users* > *Create user* (for example `alexander-deploy`), with console access (you choose its password on AWS's page). Attach two policies directly:
   `alexander-relay-deploy` and the AWS-managed **`SignInLocalDevelopmentAccess`** (what `aws login` needs).
3. Turn on MFA for that user too (its *Security credentials* tab).

(The quick alternative: `aws login` also accepts the root user with no extra policy. It works, but then the script runs with the power to do anything in the account.)

## 5. The AWS CLI, then `aws login`

```powershell
winget install Amazon.AWSCLI      # version 2.32 or newer is needed for "aws login"; winget has 2.43
```

Open a new PowerShell window, then:

```powershell
aws login
```

It opens your browser: sign in as the **IAM user** from step 4 (with its MFA) and choose that session. Region: `us-east-1` (the script's default). `aws login` keeps only short-lived
credentials and refreshes them for up to 12 hours; nothing long-lived is stored. Check:

```powershell
aws sts get-caller-identity
```

## 6. Look before you leap: the dry run

```powershell
cd 'C:\(Work)\(Sys0)\Alexander\Alexander.Prototype\(WORKING)\Alexander.GUI\Alexander.ProxyServer\deploy'
.\Deploy-Aws.ps1
```

Prints every command it would run and runs none. In short: publish the relay as a Lambda package (this needs the .NET SDK and the internet once, for one NuGet package), make the role,
create the function (256 MB, 30 s, key **hashes** only), reserve one instance, give it a Function URL, add the two permissions.

## 7. Do it

```powershell
.\Deploy-Aws.ps1 -Go
```

When the URL answers `/healthz`, the keys are protected for your Windows user and handed to Alexander's inbox, and the script prints the phone address. Then, in the Relay panel: **Turn on**,
**Copy pairing code**, and paste it into the phone app at that address.

`-Requests`, `-BytesOut`, `-CpuSeconds`, `-AwakeSeconds` set where the relay stops itself (the defaults are cautious guesses, not AWS's numbers). `-Peer <url>` links another relay.

## If something goes wrong

| What you see | Try |
|---|---|
| `AccessDenied` on a step | the policy in step 4 is missing an action. Send me the action name from the message and I will add it to `aws-deploy-policy.json` (untested against a real account) |
| `The AWS CLI has no working login` | `aws login` again (the session lasts up to 12 hours) |
| `InvalidParameterValueException ... runtime` | `dotnet10` is not offered in that region: try another with `-Region`, or use Azure or IBM |
| the address answers 403 | one of the two permissions is missing: re-run, or `aws lambda get-policy --function-name alexander-relay` |
| a step failed half way | `.\Deploy-Aws.ps1 -Go -Remove` takes down the function, its URL and the role; then run `-Go` again (the script is not re-runnable over leftovers) |
| "reserve concurrency" warning | fine: AWS would not reserve it for a new account yet; the relay works, but two instances could each hold half the state |

To remove everything: `.\Deploy-Aws.ps1 -Go -Remove`, then press **Remove** on its card in the Relay panel.
