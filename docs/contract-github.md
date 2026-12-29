# GitHub's deliveries, and the page "live"

The same claim as everywhere here: no delivery is lost or handled twice, and forged ones are refused. This page says what
that means for the runs of the workflows that GitHub tells about, and for what the site's page "live" gets. The rest of
[the contract](contract.md) holds for these events too.

## Receiving: `POST /hooks/github-{name}`

Only a feed whose name begins with `github-` is read GitHub's way, whatever headers come; every other name is read as
[the contract](contract.md) says, and GitHub's headers are not looked at there.

A feed whose name begins with `github-` is signed as GitHub signs, and no other feed is. In the file of the feeds it has
`"scheme": "github"` and GitHub's secret as text: 32 to 128 printable characters without spaces, which the owner makes and types
into GitHub and into the cloud's store of secrets. The worker knows a run from an order by the name of the feed, so a shop can
never make a run, and GitHub can never make an order.

| Header | What it must be |
|---|---|
| `X-GitHub-Delivery` | GitHub's id of the delivery: a GUID in lower case |
| `X-Hub-Signature-256` | `sha256=` and the HMAC-SHA256 of the body, 64 characters of lower-case hex |

The answers are those of [the contract](contract.md). A wrong signature, a shop's secret and a feed that does not exist look the
same. **There is no time to check: GitHub signs only the body, not the id and not a moment.** So a body that somebody recorded on
the way stays signed for ever, under any id that somebody gives it. That is why a delivery is kept under the SHA-256 of its body,
and GitHub's id decides nothing: the same body again is "already here", however often it comes and under whatever id. Two real
deliveries never have the same body, because each says another state or another moment.

## What a run is

Only these fields of GitHub's `workflow_run` event are read, each in a fixed form, and everything else in it is passed over:
the repository, the run's id and attempt, the workflow's name, the event that started it, its status and conclusion from fixed
lists, three moments in UTC, none more than an hour ahead, and whether a pull request from a fork started it. A name has 1 to 100
characters and may hold an emoji, but no control or format character, which could hide or turn text. A run that is over has a
conclusion, and one that is not has none. GitHub's `ping` is done and changes nothing. Anything else is set aside with a reason.

A run only moves forward: a later attempt, a later moment, or at the same moment the end after the start. Each different
delivery is counted in `seen` once, whether it moved the run or not, so that one handled twice would show, as a total does for
orders.

## Reading: `GET /live.json`

Only where `PLATFORM_LIVE_REPOSITORY` is set. The 50 newest runs that the repository started itself, newest first (a pull request
from a fork runs its own workflow files, with any name it likes, so its runs are kept and never shown):
`{"repository", "read_at", "runs": [{"run", "attempt", "workflow", "event", "status", "conclusion", "created_at",
"started_at", "updated_at"}]}`. The same answer for everybody, made at most once in five seconds whatever the number of
questions, `Cache-Control: public, max-age=5`. A browser may read it only on the origins of `PLATFORM_LIVE_ORIGINS`, which name the site
of this receiver's own cloud and no other, the front door `https://oplf.dev`, which sends a reader to whichever copy answers
and so reads that copy's receiver, and that copy's own name under it (`https://aws.oplf.dev`, `https://azure.oplf.dev`,
`https://gcp.oplf.dev`): nothing goes from one cloud to the other. Any other page gets the same answer without
that permission. Without the database: 503, `Retry-After: 10`, `Cache-Control: no-store`, and
nothing else; a failed reading is kept for three seconds too, so that a flood of questions does not become one of the database.

## What can happen, and what must be true afterwards

| | What happens | What must be true |
|---|---|---|
| 1 | A forged delivery: another secret, a shop's secret, or a changed body | Refused like a feed that does not exist. Nothing is stored |
| 2 | GitHub sends a delivery again ("Redeliver") | Already here. Counted as a delivery, no second effect |
| 3 | A recorded body comes again under any id, at once or much later | Already here. No second effect, and nothing more is kept |
| 4 | Deliveries come late, or in another order than they were made | The run shows the newest state that came |
| 5 | The worker is killed after the mark, after the effect, or after the commit | Each delivery counted once |
| 6 | Many forged, malformed and too large requests at once | Refused without the database. The real deliveries are stored as always |
| 7 | Many questions to `/live.json` at once | The database is asked at most once in five seconds |
| 8 | A shop's feed sends a run, or GitHub's feed sends an order | Both set aside with a reason. No run, no order |
| 9 | GitHub's ping | Done. Nothing else |
| 10 | A run of another repository, or of a pull request from a fork | Kept, never shown |
| 11 | The page asks while the database is away | Told to ask again in ten seconds, and nothing else |

## What it does not promise

- **That every delivery arrives.** GitHub does not send a failed delivery again by itself. A check in cloud-labs asks GitHub each
  morning which runs finished, and is red if one of them is not in the store. It sends nothing again: a person does, with
  GitHub's button "Redeliver", which is there for 3 days.
- That `/live.json` is cheap under any flood. It is cheap for the database. What a cloud charges for each request is held by a
  stop outside this program, which comes with the stack on the cloud.
- That the name of a workflow is harmless text. It is short and has no control characters, and a page must still set it as text.
- That `seen` counts GitHub's attempts. It counts the different deliveries: GitHub's "Redeliver" of the same body counts in the
  inbox's `deliveries`, not in `seen`.

## The same contract on AWS

The receiver on AWS (`src/Platform.Lambda`) holds to this page too, so that the two can be compared row by row. It is a function
on AWS Lambda's own .NET 10 behind a function URL, with one DynamoDB table and the secret in SSM Parameter Store, made by the
stack in `cloud-labs`. Its files come in the same signed image, under `/app/lambda/`. **Nothing goes from one cloud to the
other**: it reaches only DynamoDB and SSM of its own account and region, it uses only AWS's libraries for them, its secret is one
of its own, and `/live.json` may be read in a browser only on the CloudFront site, the front door and `aws.oplf.dev`
(`PLATFORM_LIVE_ORIGINS` refuses any other host, and those two in any form but exactly `https://oplf.dev` and
`https://aws.oplf.dev`). Tests say so: the receiver's code names nothing of Azure, of PostgreSQL or of an identity of Azure's, and refers to no
library but ours, .NET's and AWS's three (which bring two more: AWS's for numbers, and .NET's System.IO.Hashing).

There is no worker on AWS. A delivery is checked, kept and applied in the same request: under `d#` and the SHA-256 of its body,
put only if it is not there, in one transaction with its run under `r#`, which is changed only if what came is newer (the same
order as above, as one string). A delivery that says something older is still counted, in a second transaction. GitHub sends
the news of one run within moments, so two copies often write the same run at once; the one that DynamoDB cancels for the other
is tried again, up to five times. Deliveries are kept for good, as on Azure. The page reads
an index that only the repository's own runs are in.

| | On AWS |
|---|---|
| 1 | The same. A feed of another name than GitHub's has no address here: 404, with a body, as other addresses and 405 have here |
| 2, 3 | The same, but GitHub's "Redeliver" of the same body is not counted anywhere: there is no inbox with `deliveries` |
| 4 | The same |
| 5 | Nothing to kill between a mark and an effect: both are one transaction. If the function stops between the first transaction and the second, the delivery got no answer, and nothing of it is kept |
| 6 | The same. A body is at most 256 KiB, as on Azure |
| 7 | The store is asked at most once in five seconds **by each copy of the function**; how many copies there may be (five) is set by the stack |
| 8 | GitHub's feed only: a body that is no run is kept, with its reason, and makes nothing |
| 9, 10 | The same |
| 11 | The same, also while the function cannot read its settings or secret: then GitHub gets 503 "not stored" |

The store's rules are tested twice, with the same tests: against a store in memory, and against DynamoDB Local.

On AWS and on Google, what is refused is said at most once a minute for each feed and reason, by each copy, with how many there
were. There is no timer: what is left of a burst is said with the first request after that minute, whatever it asks, and on Cloud
Run also when the copy is told to stop. **It can still be lost**: with a copy that Lambda takes away before a request has come
after that minute, and with any copy that crashes or is killed. A late line has the time when it was said, not when the refusals came.

## The same contract on Google

The receiver on Google (`src/Platform.Google`) holds to this page too. It is a service on Cloud Run, started from the same signed
image as `/usr/bin/dotnet /app/google/Platform.Google.dll`, with Firestore's default database as its store and the secret in Secret
Manager, made by the stack in `cloud-labs`. It shares the receiver itself with AWS (`src/Platform.Receiving`): the same answers, the
same order of news, the same refusals. **Nothing goes from one cloud to the other**: it reaches only Firestore and Secret Manager
of its own project, signed in as the service account that Cloud Run gives it, by the metadata server on the same machine (no key
anywhere), and `/live.json` may be read in a browser only on the Firebase site, the front door and `gcp.oplf.dev` (`PLATFORM_LIVE_ORIGINS`
refuses any host but `*.web.app`, `*.firebaseapp.com` and exactly `https://oplf.dev` and `https://gcp.oplf.dev`). It speaks to Google over Google's REST interfaces with .NET's own HTTP client, so it brings
**no package at all**: tests say that its code refers to nothing but ours, .NET's and ASP.NET's, and names nothing of AWS, of
Azure or of PostgreSQL; the image's look refuses a `google/` that holds a package.

GitHub's signature is checked before Firestore is touched. A delivery is a document in `deliveries`, named by the SHA-256 of its
body and made only if it is not there. Its run is a document in `runs`, named by the SHA-256 of the repository and the run's number,
so that no name GitHub sends can reach another document. Both are written in one commit, which Firestore applies whole or not at
all, and the run's write holds only if the run is still as it was read; a run that is not newer only gets one more delivery counted.
When Firestore refuses the commit, the delivery is looked for: if it is there, the body was already here; otherwise the run changed
in the meantime, and it is read and tried again, up to five times. The page asks for the runs of the repository by one composite
index of `runs`, which the stack makes: `shown_repository` ascending, then `shown_key` descending. Only the repository's own runs
have those two fields.

| | On Google |
|---|---|
| 1 | The same as on AWS |
| 2, 3 | The same as on AWS |
| 4 | The same |
| 5 | Nothing to kill between a mark and an effect: both are one commit. If the answer of a commit is lost, GitHub's next try of the same body finds it there and gets 200 (a test loses it on purpose) |
| 6 | The same. A body is at most 256 KiB; of a longer one, no more than one byte more is read |
| 7 | Firestore is asked at most once in **ten** seconds by each copy, `Cache-Control: public, max-age=10`: each of its reads is paid, so a flood of questions must not become a flood of reads. The stack runs at most one copy |
| 8 | The same as on AWS |
| 9, 10 | The same |
| 11 | The same, also while it cannot read its secret: then GitHub gets 503 "not stored", and it tries again at most once in ten seconds. A wrong setting stops the start with exit code 2, so that the revision never takes a request |

The store's rules are tested with the same tests as on AWS: against Firestore's REST interface as a fake in memory keeps it, here
and in CI, and against Google's Firestore emulator in CI.
