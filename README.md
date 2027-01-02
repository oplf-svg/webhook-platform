# webhook-platform

Part of the public portfolio of Luis Orozco. The other repositories stand at
[github.com/oplf-svg](https://github.com/oplf-svg).

Takes orders as signed webhooks and handles each one exactly once. The company behind it is made up: no shop, customer or
order in here is real. It also takes GitHub's news of the runs of its workflows, the same way, for a page that shows them
as they happen.

## The claim

> No event is lost or handled twice, and forged ones are refused. The last item sells exactly once, and who cannot have it is
> offered what is there. Where a receiver is named, it hears what was decided, at least once.

Every pull request has to show it again:

| | |
|---|---|
| [What it has to survive](docs/contract.md), [GitHub's deliveries](docs/contract-github.md), [the last item](docs/contract-stock.md) and [the telling](docs/contract-telling.md) | 18, 11, 19 and 17 things that can happen, and what must be true afterwards |
| [One at a time](crash/test_steps.py) | Each of them alone, most of them at a place that is known. A process is killed right after it stored an event, or stops in the middle of its transaction and goes on much later |
| [Everything at once](crash/test_storm.py) | Real processes are killed at every step and at any other moment, connections are cut and the database is killed, while events come twice, late, changed and forged, and while many want the same few pieces. Every run is different |
| [Counted from outside](crash/count.py) | A program in another language knows what it sent. It reads the tables itself, compares, and decides every order once more |
| [Tests that can fail](crash/wrong.py) | More than 300 mistakes that are easy to make, one at a time. The tests have to notice each of them. Each run names the tests that failed, of those that it ran: not always all that would |
| [A red that stays red](.github/scripts/test_red.py) | Every program that the scripts start is made to fail once, also with the other numbers that tests end with, and each time the whole has to be red. Only `sleep` and the last clean-up may fail. Nothing may give the tests a setting of its own |

The numbers of each run are on its summary page under [Actions](../../actions/workflows/ci.yml).

## How it works

```mermaid
flowchart LR
  feed[Feed] -- signed event --> api[API: check, store, then say yes]
  api --> inbox[(Inbox)]
  inbox -- claim --> worker[Worker]
  worker -- one transaction --> effect[(Mark, pieces, the order with its verdict, the total of what was accepted, and what is to be told)]
  effect -. signed, at least once .-> receiver[Receiver of the feed]
  worker -. cannot be understood or decided, or failed five times .-> person[Set aside, for a person]
```

- **Nothing is read before the signature is right.** The answer is the same for a wrong signature, a wrong time and a feed
  that does not exist. The shop comes from the secret that signed, never from the text.
- **Yes means stored.** The API answers only after the database has the event. If anything goes wrong in between, the feed
  sends it again, and the inbox knows it.
- **The mark and the effect are one transaction.** A crash repeats the work but never the effect.
- **One statement decides and takes.** Two who want the last piece meet at its row. The second waits, and then sees what is left. A
  yes to that is a new order, and nothing is held for it. Why it is built so stands in a [note](docs/decisions/0002-stock.md).
- **What is told is written with the verdict,** and sent afterwards, [signed, until the receiver says yes](docs/contract-telling.md).
  A receiver can hear it twice, and knows it by its id. A slow one holds up only itself.
- **A claim ends by itself.** A worker that comes back too late finds that its claim is gone, and changes nothing.
- **What fails does not block and does not disappear.** It is tried again, each time later, and is then set aside with its
  reason. Trouble with the database does not count against an event: it waits longer each time, for as long as it takes.
- **An event that kills its worker** is found out: what went down with it is taken up one at a time.

## What puts it right again

[The healer](src/Platform.Healer/Healer.cs) looks at a receiver every second. It is never told what was done to it. It can let it run again,
move the pointer back to the version that it saw working, and write a damaged record back from a second copy.
[Whole rounds](tests/Platform.Tests/ArenaTests.cs) try it: five attacks, each with the healer and without it. Three of them have to win
without it, or it would prove nothing. [Its form for AWS](src/Platform.HealerAws) comes in the image, but runs nowhere until there is a
copy of the platform that may be attacked.

## The image

From the first run of [image.yml](.github/workflows/image.yml) on, GitHub makes one image of each commit on `main`, from the very
files that the tests ran against, lists what is in it and signs both. [What the container promises](docs/container.md) is tried
in every pull request: on a disk that cannot be written to, without any right of the system, and without a shell inside.

Anybody can build the program files again and compare, for each image of a commit that has
[again.py](.github/scripts/again.py). `image.yml` does so itself, on a second machine and in another folder, and publishes and
signs nothing if one byte of `/app` differs. To do it yourself you need Linux, Docker, Python, and the SDK that
[global.json](global.json) names with no newer .NET 10 runtime beside it: the `.pdb` files name the runtime that the compiler
ran on. Clone from GitHub (not a ZIP), check out the commit that the image is tagged with, and run:

```bash
python3 .github/scripts/again.py
docker cp "$(docker create ghcr.io/oplf-svg/webhook-platform:$(git rev-parse HEAD))":/app theirs
diff -r theirs build/image
```

Each pull request tries the same comparison before anything is merged. GitHub compares two of its own machines in one run; a
build on other machines or on a later day has not been compared yet. A daily run of [watch.yml](.github/workflows/watch.yml)
turns red when this .NET is more than 14 days behind a security release.

## What it does not do yet

- Exactly once holds for what is in this database. A receiver that is told a verdict can hear it twice, and has to know it
  by its id.
- A receiver is told only where one is set, and that is nowhere yet. It has not run against one on the internet, and a person
  has no tool yet for what was set aside. Nothing fills the stock yet either: the tests put it there.
- Events are kept for ever, and a person has no tool yet to look at what was set aside.
- The shops' orders run nowhere but in tests. What runs is the receiver of GitHub's news, on AWS, Azure and Google Cloud, each
  with a store of its own. [cloud-labs](https://github.com/oplf-svg/cloud-labs) deploys it and says what it does there.

## Run the tests

They need the .NET SDK that [global.json](global.json) names, Python 3.12 or newer, Docker, and for the test of the scripts bash, jq and Ruby.

```bash
bash .github/scripts/tests.sh
```

## Who made this

Directed and approved by Luis Orozco. Code, tests and texts are written by Claude, an AI agent that proposes its changes under
an identity of its own. Since the end of December 2026 Claude also approves and merges them from the owner's account, on the
owner's instruction. Why the inbox is built as it is stands in a [note](docs/decisions/0001-inbox.md), drafted by Claude and
confirmed by the owner.

The licence is [Apache 2.0](LICENSE). Whoever passes it on keeps [NOTICE](NOTICE).
