# Who ordered hears what was decided

Whoever sent an order learns the verdict: accepted, an offer, or sold out. It is sent at least once, so a receiver can hear it
twice, and it then has to know it again. This page says what that means, so that the tests, the code and the SQL can each be
checked against the same list. Everything on [the first page](contract.md) and on [the last item](contract-stock.md) still
holds.

## Words

- A **telling** is what is to be said about one verdict. It is one row of `outbox`.
- A **receiver** is an address and its secrets, for one feed. It stands in a file of the platform's own.
- A **try** is one request to a receiver.

## Who is told

The setting `PLATFORM_RECEIVERS` names a file, for the worker, and for the API with `PLATFORM_WORKER=inside`:

```json
{"receivers": [{"feed": "north-web", "url": "https://shop.example/told", "secrets": ["whsec_…"]}]}
```

An address begins with `https://`, has no user and no fragment, and is not this machine's or one of a network of one's own. A
secret is written as the feeds' are, there may be three, and each receiver should have one of its own. A feed of GitHub has no
receiver. A file that is wrong stops the start, and what is said names the feed and never the address. Every worker needs the
same file: a worker without it decides orders and writes no telling.

Without the setting no row is written, no request is made, and no table is needed. The worker says at its start that nobody is
told. Where the table is there, it still looks at it now and then, for what is left from when there were receivers.

## What a receiver gets

A `POST` as [Standard Webhooks](https://www.standardwebhooks.com/) says, signed as the platform expects its own events:

| Header | What it is |
|---|---|
| `webhook-id` | The id of the telling. The same at each try: a receiver drops what it has had |
| `webhook-timestamp` | The time of this try, so that a receiver can refuse an old one |
| `webhook-signature` | `v1,` and the HMAC-SHA256 of `id.time.body` as base64, one for each secret |

The body is made once, when the order is decided, and is the same at each try:

```json
{"type": "order.decided", "shop": "north", "feed": "north-web", "order": "N-3", "verdict": "not_enough", "offered": 2}
```

`offered` is there only for `not_enough`, and `instead_of` only for an answer to an offer.

**A yes is a status from 200 to 299.** Nothing else of the answer is read. Anything else is a no: also a redirect, which is
not followed.

## The statements

| File | Gets | Returns | Must hold, whoever else runs at the same moment |
|---|---|---|---|
| `tell.sql` | `@feed` `@shop` `@event_id` `@number` `@body` | One row written | In the transaction of the verdict. Always as waiting: the app may write it in no other way |
| `take_telling.sql` | `@feed` `@token` `@lease` `@max_attempts` | No row, or `id, event_id, body, attempts` | Only of that feed, only what is due and has a try left. The try is counted before anything is sent. One telling is never with two senders, until `@lease` is over |
| `told.sql` | `@id` `@token` | How many rows it changed: 1 or 0 | Only for the token that holds it |
| `tell_again.sql` | `@id` `@token` `@reason` `@delay` `@max_attempts` | No row, or the new `state` | Only for the token that holds it. It waits for `@delay`, or goes `aside` when its tries are used up |
| `tell_aside.sql` | `@feed` `@max_attempts` | `event_id, attempts, reason` of each that it set aside | What is due, has no try left and was never given back |
| `tell_ready.sql` | | Nothing | Changes nothing. Fails if the table, a column or a right of the app is missing |
| `tell_there.sql` | | Yes or no | Whether there is a table of tellings that can be read |
| `telling_counts.sql` | `@known` | `feed, state, count` | Per feed, what waits and has no receiver in this program, and what is set aside. Told rows are not read |
| `tell_orphans.sql` | `@known` `@patience` `@reason` | `feed, event_id, attempts, reason` of each that it set aside | Only of feeds outside `@known`, only what has been due for `@patience`, and nothing of a feed of which a try is in hand or waits |

## How often, and how long

- Each receiver has a loop of its own in each worker, and sends one telling at a time.
- A try may take 10 seconds (`PLATFORM_TELL_TIMEOUT_MS`, at most 10000), from looking up the name to the status.
- A telling stays with its sender for three times that.
- After a no it waits 30 seconds (`PLATFORM_TELL_FIRST_DELAY_MS`), then four times as long each time, up to six hours.
- After 8 tries (`PLATFORM_TELL_ATTEMPTS`) it is set aside, and a line in the log says so. As the numbers are, that is almost
  15 hours after the first try.
- A name can have several addresses. At most four are tried, one after the other, each with its share of the time, so that a
  dead one does not take the whole try. All of them have to be public ones.

## What waits or lies in silence

Each worker looks at its start and then every 5 minutes (`PLATFORM_TELL_LOOK_MS`), and writes one line per feed:

- how many tellings wait for a feed that it has no receiver for: one that was removed or renamed, never named, or all of them
  when the setting is not there;
- how many are set aside and wait for a person. This line comes back until none is left, so a worker that was killed between
  setting one aside and saying so leaves nothing in silence.

What has no receiver here is set aside when it has been due for as long as all the tries of another take, almost 15 hours, and never
less than a sender may keep one and a worker takes to look again. Not at the start, and not while a try of that feed is in hand or waits: during a deploy one worker has the old file and one the
new one, and the old one must leave what the new one can send.

## When tellings cannot be written

With receivers, a worker first asks the database whether the table, its columns and the app's rights are there. While they are
not, it takes **no event at all**, also none from GitHub, counts no try, says why, and asks again after a while. The API goes
on receiving. Nothing has to be restarted when the migration and `roles` have run. A yes is asked again every 5 minutes, and at once after an error that says something is
missing, so a right that is taken back later costs no order a try either.

## What can happen, and what must be true afterwards

| | What happens | What must be true |
|---|---|---|
| 1 | An order is accepted, refused with an offer, or sold out | Its telling is written by the same transaction, and its receiver hears that verdict and no other |
| 2 | A verdict is taken back, or its telling cannot be written | Neither is there. Nothing is told of it |
| 3 | The receiver says no, hangs, or sends a redirect | Tried again later. Other receivers are told in time. No redirect is followed |
| 4 | The receiver answers without end, or with headers without end | The text is not read. Too many headers are a no |
| 5 | The receiver is never there | Set aside after the last try, and said in the log. The order stays as it was decided |
| 6 | The worker is killed before the telling is written, before the commit, or after it | The verdict and its telling, or neither |
| 7 | The file names an address that may not be told, or is wrong in another way | The start stops. Only the file names addresses, never an event |
| 8 | A name in the file says a private address when it is looked up | Not connected to. It counts as a try |
| 9 | A try is sent | Signed with the receiver's secrets, with the time of this try |
| 10 | The sender is killed before or after it sends, or stops for longer than it may | Told at least once, always with the same id and body. Who comes back too late changes nothing |
| 11 | Senders die at every try | Set aside with a reason, not tried for ever |
| 12 | A feed has no receiver: never named, removed, renamed, or the setting is gone | Its tellings wait, are counted in the log, and are set aside after the time all tries take. Nothing is set aside that another worker is sending |
| 13 | No receivers are set | No row is written and nothing is sent, also on a database without the table. Said once at the start |
| 14 | Receivers are set, and the table, a column or a right is missing | No event is taken and no try counted. Said, and asked again. It goes on when they are there |
| 15 | The database is killed while tellings wait | They are told afterwards |
| 16 | A worker is killed after a telling is set aside and before it says so | The next look says how many are set aside |
| 17 | The first address of a name is dead | The next one is tried within the time of the try |

Counted from outside, by a program in another language that stands in for the receivers: each order has one telling, and what
its receiver heard is that verdict, under one id, with the same bytes, rightly signed.

## Looking after what was set aside

There is no tool for it. A person reads `select id, feed, event_id, reason, aside_at from outbox where state = 'aside'`, and sends
one again with this one statement, also one that counts as told:

```sql
update outbox set state = 'waiting', attempts = 0, due_at = now(), token = null, reason = null, told_at = null, aside_at = null where id = '…' and state <> 'waiting';
```

It goes with the same id and body. A statement that leaves one of the two moments behind is refused by the table.

## What it does not promise

- **Only once.** A receiver can hear the same telling again, and has to know it by its id. A sender that stops for longer than
  it may, and then goes on, sends it a second time with the same id.
- **A telling for every order that was sent.** An order that could not be decided gets none, and so does a duplicate: one
  number sent again under another event id. Who sent it hears nothing.
- **An order of arrival.** A telling that waits is passed by later ones, also the offer of an order by the answer to it.
- **That it arrives.** After the last try a person has to look.
- **What was decided before.** Nothing is told of an order that was decided by an image without telling, or by a worker without
  receivers.
- That a slow receiver is never slow for itself: its own tellings wait one behind the other.
- Tellings are kept for ever. Nothing cleans up, and the app may not delete them.
- Nothing of it runs on the receivers of GitHub's news on AWS and Google Cloud: they decide no order.
- It has not run against a receiver on the internet. The tests have their receivers on the same machine, and the plain
  `http://` that they use is taken by test builds only.
