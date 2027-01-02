# What the container promises

The API, the worker and the migration are one image, `ghcr.io/oplf-svg/webhook-platform`. From the first run of
[image.yml](../.github/workflows/image.yml) on, GitHub makes it for each commit on `main` and signs it. It is started by its
fingerprint, never by a name that somebody could move.

[image_test.py](../.github/scripts/image_test.py) starts it as a cloud has to, and checks what stands here.
[image_look.py](../.github/scripts/image_look.py) looks at what is in it. Both run in every pull request.

## What can be started

`/app/lambda/` holds the receiver for AWS Lambda (see [the contract for GitHub](contract-github.md)). It is never started in this
image: the deploy on AWS takes the folder out of the signed image, zips it, and gives it to Lambda's own .NET 10 with the handler
`Platform.Lambda::Platform.Lambda.Entry::HandleAsync`. Its settings are `PLATFORM_LIVE_TABLE`, `PLATFORM_GITHUB_FEED`,
`PLATFORM_GITHUB_SECRET_PARAMETER`, `PLATFORM_LIVE_REPOSITORY` and `PLATFORM_LIVE_ORIGINS`, and Lambda's own `AWS_REGION`.
The folder holds `Amazon.Lambda.Core.dll`, named in its deps.json, although our code uses nothing of it: Lambda's own program
loads it from the function's folder before it calls the handler, and without it every start ends at once. The image's look
refuses an image whose `lambda/` lacks it.

`/app/healer/` holds the healer of the arena (see [the README](../README.md)). It goes to Lambda in the same way, with the handler
`Platform.HealerAws::Platform.HealerAws.Entry::HandleAsync`, and is called once a round with `{"round": "…"}` and nothing else. Its
settings are `ARENA_FUNCTION`, `ARENA_ALIAS` and `ARENA_ADDRESS` (what it looks at), `ARENA_RECORDS`, `ARENA_COPY` and
`ARENA_MOMENTS` (three DynamoDB tables: the records and their second copy with the key `pk`, and what it did with the keys `pk` and
`number`), `ARENA_COPIES` (how many copies of the
function may run), `ARENA_SECONDS` (how long a round is) and Lambda's own `AWS_REGION`. A function or table whose name does not
begin with `arena-` ends the start. Lambda has to give it at least 30 seconds more than `ARENA_SECONDS`, for its last look and
for what is still to be written, and has to call it once only: without a retry, or a second healer would write under the same round. The image's look refuses a `healer/` that holds anything of a receiver.

`/app/google/` holds the receiver for Google's Cloud Run (see [the contract for GitHub](contract-github.md)): started with
`/app/google/Platform.Google.dll` after the entry point, as Cloud Run starts it. It listens on Cloud Run's `PORT`, 8080 without
it. Its settings are `PLATFORM_GOOGLE_PROJECT`, `PLATFORM_GITHUB_FEED`, `PLATFORM_GITHUB_SECRET_NAME` (a secret in Secret Manager
of that project, whose newest version is read), `PLATFORM_LIVE_REPOSITORY` and `PLATFORM_LIVE_ORIGINS`. It reaches only Google's
own addresses for Firestore, Secret Manager and the metadata server: no setting can point it elsewhere, and the tests reach the
emulator without the program. A setting that is missing or wrong ends the start with 2 and its name, never its value. Its log is
one JSON object a line, `{"severity": …, "message": …}`, as Cloud Run reads it. Asked to stop, it answers what has begun, in at
most 8 seconds of Cloud Run's 10, and ends with 0. The folder holds ours alone: no package comes with it. Firestore needs one
composite index on the collection `runs`: `shown_repository` ascending, `shown_key` descending.

The entry point is always `/usr/bin/dotnet`. What comes after it says which program runs.

| | API | API with the worker inside | Worker | Migration | Roles (Azure only) |
|---|---|---|---|---|---|
| Words | `/app/api/Platform.Api.dll`, also when there are none | the same, with `PLATFORM_WORKER=inside` | `/app/worker/Platform.Worker.dll` | the same, and `migrate` | the same, and `roles` |
| Copies | as many as you like | as many as you like, also beside APIs and workers apart | as many as you like | one. A second one waits 2 seconds for the lock, fails and changes nothing | one at a time. Run it before the first migration and after each one that brings a table |
| Port | 8080, HTTP without TLS. Something has to stand in front of it | as the API | none | none | none |
| Alive | `GET /health/live` answers 200 and asks nobody | as the API | it runs | its exit code | its exit code |
| Ready | `GET /health/ready` answers 200, or 503 without the database, the tables or a right. 503 does not mean "start me again". All who ask at once make one question to the database, and its answer is kept: 200 for 5 seconds, 503 for 2. Who has waited 5 seconds gets a 503, and the question goes on; after 12 seconds it is cancelled, and no other is asked before it has ended | as the API | | | |
| Asked to stop (SIGTERM) | It takes nothing new and finishes what it has, in at most 25 seconds | First the API as on the left, then the worker finishes the events it holds and claims no other, both together in at most 25 seconds. What came in last may wait for the next copy | It finishes its events and takes no other one, in at most 15 seconds | It does not react and has to be killed. Everything is one transaction, so nothing is half done | It does not react. Started again, it does all again, and the app's rights are one transaction |
| Exit code 0 | It was asked to stop | It was asked to stop and both have finished | It was asked to stop and has finished | Done, or there was nothing to do | Done. Any other code: it broke |
| Exit code 1 | | One of the worker's loops broke, for example because there are no tables, and the API stopped with it; or the worker did not finish in time | One of its loops broke, for example because there are no tables, or it did not finish in time | | |
| Exit code 2 | | | It does not know the words | It does not know the words | It does not know the words |

`roles` is for Azure Database for PostgreSQL that takes Microsoft Entra tokens only. Two parts, each signed in with a token of its
own identity, as with `entra` below:

1. As the server's Entra administrator (`PLATFORM_ROLES_ADMIN`, its client id `PLATFORM_ROLES_ADMIN_IDENTITY`), in the database
   `postgres`: the roles of the migration (the `Username` of `PLATFORM_DATABASE`, its object id
   `PLATFORM_ROLES_MIGRATION_OBJECT_ID`) and of the app (`PLATFORM_ROLES_APP`, `PLATFORM_ROLES_APP_OBJECT_ID`) through Azure's
   `pgaadauth_create_principal_with_oid`, if they are not there; the database (the `Database` of `PLATFORM_DATABASE`), if it is
   not there; and in it, the right of the migration to make tables in `public`, so that they are its own, and of the app to
   look into it. The three names are small letters, digits, `-` and `_`, and none of PostgreSQL's or Azure's own.
2. As the migration (`PLATFORM_DATABASE_IDENTITY`), in that database: the app's rights on each table that exists (`Roles.OfTheApp`),
   after all of its rights on tables that the migration gave were taken back (rights that somebody else gave stay). Never
   delete, and not the migration's own `schema_files`. The right to look into `public` comes in the first part.

A third role only if both of its settings are there: the look's (`PLATFORM_ROLES_LOOK`, its object id
`PLATFORM_ROLES_LOOK_OBJECT_ID`), for the identity of the job `once` (below), which counts whether each delivery was worked on
once. The first part makes it like the others and lets it look into `public`; the second takes
back all of its rights on tables and gives it `select` on `Roles.OfTheLook` only: `inbox (feed, state, body)` and
`runs (repository, run_id, attempt, status, seen)`. No other column, no other table, never a write. Its name and identity have to differ from the
other three.

It changes no role's attributes, makes no password and says no token. The three names and the three identities have to differ.
The migration's name and identity are the same settings that `migrate` takes; the others are its own. Making the database may take
as long as it takes; every other statement has the platform's few seconds. When it breaks, it ends with any code but 0.

`once` (`/app/worker/Platform.Worker.dll once`) counts the claim `once` and only reads, as the look's role
(`PLATFORM_DATABASE` and `PLATFORM_DATABASE_IDENTITY`, as for `migrate`): for each run, its `seen` against the deliveries of the
feeds `github-…` that are done and are about it (`db/once.sql`, one statement, so one moment). It writes one line, `once: runs
checked N, seen==stored N, mismatches N`, and nothing of a run or a delivery. Exit code 0: at least one run was checked and there is no
mismatch. 1: a mismatch, which means that a delivery was worked on twice or lost, or there was no run to check, as in a new
database: a count that checked nothing is not a yes. One at a time is enough; it does not react to SIGTERM and changes nothing.

Any other code means that it broke. The same crash can have another number on another kind of machine, so do not compare it
with one.

`lost` (`/app/worker/Platform.Worker.dll lost`) looks for what `once` cannot see: a delivery that never got into the database. It
signs in as `once` does, asks GitHub without a token which runs of a repository finished, and looks for each in `runs`
(`db/lost.sql`). The rules are those of cloud-labs' `bootstrap/scripts/lost.py`: finished more than an hour and at most 30 days
ago, made not before the date in that repository's `accepted-losses.json`, here with the same attempt and as `completed`, or with
a newer attempt. It writes `lost: runs at GitHub N, stored N, missing N`, the numbers of the missing runs, or why nobody could
tell. Exit code 0: nothing is missing. 1: a run is missing, or GitHub or the database did not say. An image from before this word
ends with 2.

It needs the way out to `api.github.com` and `raw.githubusercontent.com`. Without a token GitHub answers 60 questions an hour for
one address, and other programs may leave a cloud by the same one. One look asks for each 100 runs of at most 95 days.

## Two versions and one database

`db/004_stock.sql` brings the stock: a table, and three columns of `orders`. It only adds. An image from before it runs on a
database that has it: its orders count as accepted, and it takes no piece from any stock. An image from after it takes GitHub's
events also on a database that does not have it yet, until the migration has been started. An order needs it: from then on an
order for an item that is in no stock is set aside, and nothing in the image fills the stock. After the migration, `roles` gives
the app its rights on the new table. Between the start of the new image and both of these, an order fails and is set aside after
5 tries. Sending it again does not bring it back.

`db/005_outbox.sql` brings a table for what is to be [told about a verdict](contract-telling.md). It only adds. An image from
before it runs on a database that has it, and writes nothing there. An image from after it needs it only when
`PLATFORM_RECEIVERS` is set: start the migration and then `roles` before you set it. Without them the worker takes no event, says why, and goes on when they are there.

`db/006_shops.sql` adds row-level security to the tables of the orders, the totals, the stock and the tellings: while a
transaction names a shop, it reaches that shop's rows only. While none is named, everything is there as before. No program names
a shop yet, so the shops are not yet kept apart by the database. An image from before it runs on a database that has it. Start
the migration; `roles` has nothing new to give.

## Settings

They come from the environment. (ASP.NET would also read an `appsettings.json` in `/app`. There is none, and nothing can be
put there.) A setting that is missing, or a number that is wrong, stops the start, and the log names it and not its value.
Anything else that is wrong stops the start too, with the message of what could not read it. No secret of a feed is in it.

| Name | Who | What |
|---|---|---|
| `PLATFORM_DATABASE` | all | How to reach the database, as [Npgsql](https://www.npgsql.org/doc/connection-string-parameters.html) writes it. `Maximum Pool Size` belongs into it: each process may open 100 connections if nothing is said, and a small database does not have that many |
| `PLATFORM_DATABASE_SIGN_IN` | all | `entra` (the same as not set) or `password`. An empty value is the same as not set. With `entra` the program signs in to Azure Database for PostgreSQL with a token of its identity in Microsoft Entra, fetched anew for each new connection (one from the pool is not signed in again): `PLATFORM_DATABASE` then has the identity's name as `Username`, one host ending in `.postgres.database.azure.com`, `SSL Mode=VerifyFull`, and no `Password`, `Passfile` or `Root Certificate`, or the start stops. Its `Timeout` becomes 10 seconds. `password` is for tests and for a server outside Azure: the password stands in `PLATFORM_DATABASE`, and the start stops if the host is in Azure or Container Apps gives the program an identity (`IDENTITY_ENDPOINT`, `CONTAINER_APP_NAME`). What holds in any case is the server's own setting: with Entra only, it takes no password |
| `PLATFORM_DATABASE_IDENTITY` | all, with `entra` | The client id (a GUID) of the identity whose token is fetched |
| `IDENTITY_ENDPOINT`, `IDENTITY_HEADER` | all, with `entra` | Set by Azure Container Apps: where on the same machine a token is fetched, and the header that proves the program may. The address has to be on this machine |
| `PLATFORM_LIVE_REPOSITORY` | `lost` | The repository whose finished runs are looked for, as `owner/name` |
| `PLATFORM_LOST_ACCEPTED` | `lost` | The address of its `accepted-losses.json`, beginning with `https://raw.githubusercontent.com/`. Its part `azure` is read |
| `PLATFORM_FEEDS` | API | The path of the file with the feeds. It is read once, so other feeds need a new start |
| `PLATFORM_RECEIVERS` | Worker, and the API with `PLATFORM_WORKER=inside` | The path of the file with the [receivers](contract-telling.md). It is read once. Not set or empty: nothing is told. The worker then needs a way out to them |
| `PLATFORM_TELL_TIMEOUT_MS`, `PLATFORM_TELL_ATTEMPTS`, `PLATFORM_TELL_FIRST_DELAY_MS`, `PLATFORM_TELL_LOOK_MS` | The same | Whole numbers above 0. Without them 10000, 8, 30000 and 300000. The first is at most 10000 |
| `PLATFORM_WORKER` | API | `inside`: the API also runs the worker, in the same process, with a pool of its own under the name `worker`. Not set or empty: the API alone. Any other word stops the start. The worker's pool then holds at most `PLATFORM_LOOPS` + 1 connections, and one more for each receiver, and `Maximum Pool Size` is the API's alone |
| `PLATFORM_LOOPS`, `PLATFORM_LEASE_MS`, `PLATFORM_PAUSE_MS`, `PLATFORM_MAX_ATTEMPTS`, `PLATFORM_FIRST_DELAY_MS`, `PLATFORM_TROUBLE_DELAY_MS` | Worker, and the API with `PLATFORM_WORKER=inside` | Whole numbers above 0. Without them 4, 30000, 250, 5, 1000 and 5000 |

## The box

- It runs as user and group 1654, with a disk that cannot be written to, without any right of the system. Nothing is written,
  not even to `/tmp`. Its own files belong to root, so it could not change them on another disk either.
- There is no shell in it, no package manager and no other tool.
- Of ours it holds the two programs, the licences, and Amazon's public roots for databases in London
  (`/app/certificates/aws-rds-eu-west-2.pem`), which are in no public list.
- It has no check of its own (`HEALTHCHECK`): whoever runs it asks over HTTP.

## Logs

Each line on the standard output is one JSON object with `LogLevel`, `Category`, `EventId`, `Message` and `State`, and with
`Exception` in the same line if there is one. It has no time of its own. A crash is plain text on the standard error. No body,
signature or secret of a feed is in any of them, no token, and no password, unless `PLATFORM_DATABASE` itself is not written as
it should be: then Npgsql's message can repeat a word of it.

An event whose work met trouble with the database waits between one and two times `PLATFORM_TROUBLE_DELAY_MS`, then twice as
long each time it meets trouble again, up to 8 times that (between 40 and 80 seconds as it is, so that several tries fit into the
ten minutes that a deploy's arrival test waits). The process counts this for itself: after a new start an event still waits
until the time that is stored for it, and only the count begins again, so the wait after that one is short. At the seventh time in a row one line says `trouble with the database 7 times
in a row`, with the feed and the event. Nothing sets such an event aside.

While tries at the database fail, each loop of the worker waits longer after each one: twice as long, up to the longer of
`PLATFORM_TROUBLE_DELAY_MS` and twice `PLATFORM_PAUSE_MS` (5 seconds as they are), and by chance anything down to half of that.
With a pause at or above the trouble delay, it so waits between one and two pauses. The first failure is said at once, and so
is each new kind of cause (exception and SQLSTATE); otherwise a line comes once a minute, with the cause as it is then, how
many loops fail, and how many tries failed since the last line. That the database answers again is said only when every loop
that failed has got through since: one loop that keeps failing alone is said as 1 of them until it gets through.

## How it is made

1. The tests run. The image is made of the very files that they ran against: they are copied, and nothing is run while it is
   built. The base is Microsoft's ASP.NET image without a shell, at a fingerprint.
2. Another machine looks into it: base, settings, layers, files, packages against the lock files, licences, the commit in each program of ours, and no code for tests. In what is ours, also where the compiler
   has packed it, it looks for the usual forms of a folder of a person, a mail address, a key, a password and the number of an
   account. A package's DLL that is called like the package, and its licence, are not searched. It also writes a list of what is in it. It is the last gate: whoever pushes an image of a public repository
   publishes it in the same second.
3. A third one puts exactly that file on GitHub's registry, if this commit has no image yet. A fourth one signs how it was
   built, and the list. These two run nothing of this repository.

Anybody can fetch an image, `docker pull ghcr.io/oplf-svg/webhook-platform@sha256:FINGERPRINT`, and check it, with its
fingerprint and its commit. The commit is its name on the registry. The name that begins with `sha256-` holds the signatures
and is no image.

```bash
gh attestation verify oci://ghcr.io/oplf-svg/webhook-platform@sha256:FINGERPRINT \
  --repo oplf-svg/webhook-platform --signer-workflow oplf-svg/webhook-platform/.github/workflows/image.yml \
  --source-ref refs/heads/main --source-digest COMMIT
```

`--repo` alone would not be enough, because any workflow of the repository could have signed. The list that is signed names the
image by the fingerprint of the file that was looked into; what ties it to the image is the signature.

## What it does not promise yet

- It is only for `linux/amd64`.
- Signing in with an identity works only with Azure Database for PostgreSQL, through Azure Container Apps' address for tokens.
- The API stops listening as soon as it is asked to stop. Whoever sends it requests has to know that first.
- If the database refuses the sign-in, the API answers 500 and the worker ends with 1. With `PLATFORM_WORKER=inside` the whole
  process ends with 1.
- A body has to come at 4 KB a second after its first 5 seconds, or the request is cut off.
- With `PLATFORM_WORKER=inside`, a worker that breaks takes the API with it. Until the platform has started it again, requests get
  no answer, and GitHub does not send a delivery again by itself. And the two share one processor: a flood of forged requests
  that takes all of it slows the worker too, and a transaction of the worker that then sits for more than 5 seconds counts as
  an attempt of its event. The stack's stop by alarm is what ends such a flood.
- A misspelt setting is passed over without a word, and the normal value counts.
- There are no numbers to read (`/metrics`).
- It has run nowhere but on GitHub's machines.
- The look for private text knows forms, not secrets. A name passes, and so does a secret that looks like nothing it knows.
