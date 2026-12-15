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
- **Lambda has no long polling here.** The relay runs with `MaxWaitSeconds=0`, so the first command after idle takes a minute or two.
- **Lambda runs more than one copy, so the relay keeps its state in a DynamoDB table.** Whenever two requests overlap (the phone's and the PC's, say) Lambda starts a second
  instance, and a relay that kept its state in each instance's memory lost the phone's commands and the PC's answers to each other (this happened on 2026-12-09: "the relay no longer knows that
  command"). Pinning the function to one instance is the other cure, but a new AWS account is refused that. So the default is `-Store dynamodb`: the script makes one table
  (`alexander-relay`, 10 read / 15 write units: inside DynamoDB's **always-free** allowance of 25 + 25, which is not part of the 6-month free plan) and lets the function's role use that table and
  nothing else in DynamoDB. `-Store memory` keeps the original one-instance-in-memory pipeline for an account that is allowed to pin it.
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
   It lets one login create, update and delete a Lambda function, its role and its DynamoDB table **whose names start with `alexander-`** (the script's defaults), and nothing else.
   **One thing to know:** the table needs `iam:PutRolePolicy` on those roles (to give the function's role the table), and a login that may write a role's policy can give that role - and so any
   function it creates - any right it likes. So this login is only "limited" in name: treat it as seriously as the root login (MFA, never saved in a file). Deploying with `aws login` as root, which
   is what has been done so far, has the same reach and nothing extra to look after.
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

Prints every command it would run and runs none. In short: publish the relay as a Lambda package (this needs the .NET SDK and the internet once, for two NuGet packages), make the role,
make the DynamoDB table and let the role use it, create the function (512 MB, 30 s, key **hashes** only), give it a Function URL, add the two permissions.

## 7. Do it

```powershell
.\Deploy-Aws.ps1 -Go
```

When the URL answers `/healthz`, the keys are protected for your Windows user and handed to Alexander's inbox, and the script prints the phone address. Then, in the Relay panel: **Turn on**,
**Copy pairing code**, and paste it into the phone app at that address.

`-Requests`, `-BytesOut`, `-CpuSeconds`, `-AwakeSeconds` set where the relay stops itself (the defaults are cautious guesses, not AWS's numbers). `-Peer <url>` links another relay.

### Already deployed the first way (state in one instance's memory)?

```powershell
.\Deploy-Aws.ps1 -Update          # dry run: shows the steps
.\Deploy-Aws.ps1 -Go -Update
```

`-Update` makes the table and the role's permission to use it, uploads the new code, then adds `Relay__Store=dynamodb` to the function's settings, and one more key: a **read-only key for the phone's
home-screen widget** (`Alexander.UI.Mobile\widget`), added to `Relay__KeysJson` as a hash (every other setting - the other keys, the limits - is kept as it is; `-NewWidgetKey` replaces that key). The key
itself goes only to Alexander's inbox on this PC (protected for your Windows user); the Relay panel's *Copy widget code* (or `Tools\Relay.ps1 widget`) makes the code for the widget app from it.
Nothing changes in Alexander or on the phone: same address, same keys, no new pairing. The only gap is the few seconds while the new code starts, and a command that is in flight then is lost
(the phone shows it and can send it again).

### What the table costs, and what is in it

DynamoDB's always-free allowance is 25 GB and 25 read + 25 write units a second, forever (not just for 6 months). The table uses 10 + 15 of the 25, and holds a few kilobytes: the latest state
of the PC (three channels), the commands of the last few minutes, who was seen, and the month's usage counts. DynamoDB encrypts it at rest. It is not a backup of Alexander: it only holds what
the phone shows, and the PC re-pushes all of it. Details of the rows: the relay's README, "Where the state lives".

## If something goes wrong

| What you see | Try |
|---|---|
| `AccessDenied` on a step | the policy in step 4 is missing an action. Send me the action name from the message and I will add it to `aws-deploy-policy.json` (untested against a real account) |
| `The AWS CLI has no working login` | `aws login` again (the session lasts up to 12 hours) |
| `InvalidParameterValueException ... runtime` | `dotnet10` is not offered in that region: try another with `-Region`, or use Azure or IBM |
| the address answers 403 | one of the two permissions is missing: re-run, or `aws lambda get-policy --function-name alexander-relay` |
| a step failed half way | `.\Deploy-Aws.ps1 -Go -Remove` takes down the function, its URL, the role and the table; then run `-Go` again (the script is not re-runnable over leftovers). A function that is already there: `-Update` |
| "The function ... is already in ..." | add `-Update` (keeps the keys), or `-Remove` first |
| "reserve concurrency" warning (only with `-Store memory`) | AWS would not reserve it for a new account; two instances could each hold half the state and a phone command can vanish. Use the default `-Store dynamodb` |
| the relay answers 500, the log says `AccessDeniedException` | the function's role can't use the table yet (it takes up to a minute to spread after the permission is made), or the table is named differently from `Relay__Table`. `aws logs tail /aws/lambda/alexander-relay` shows it |
| the relay answers 500, the log says `ProvisionedThroughputExceededException` | the table's 10 + 15 units were used up (a burst of large pushes). It retries by itself; raise the units in the console if it stays (the free allowance is 25 + 25 in all) |
| the log says `Relay__Store=dynamodb needs the build with the DynamoDB package` | the function was made from an older zip: run `-Update` |

To remove everything: `.\Deploy-Aws.ps1 -Go -Remove`, then press **Remove** on its card in the Relay panel.
