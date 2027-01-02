# The last item

The claim is: **the last item sells exactly once, and who cannot have it is offered what is there.** It is about the same events
as [the first page](contract.md), and all of that still holds. This page says what it means, so that the tests, the code and the
SQL can each be checked against the same list. That everybody is also told what was decided stands on
[a page of its own](contract-telling.md).

## Words

- The **stock** of a shop has a number of **pieces** for each item (`sku`).
- A **verdict** is what is decided about an order. It never changes: `accepted`; `not_enough`, when there is less than was wanted;
  `sold_out`, when there is nothing.
- An **offer** is the number of pieces that were there when an order was refused as `not_enough`. Nothing is held for it.
- An **answer** to an offer is a new order. It names the refused one in `instead_of`: the number of an order on the same channel.
  It is decided like every other order.

## What a worker does with an order

In one transaction, always in this order, so that two workers never wait for each other in a circle: mark the event as done, look
up the offer if it answers one, reserve, write the order, add to the total of the shop if it is accepted, and write
[what is to be told](contract-telling.md) if anybody is. If any of it fails,
none of it has happened, and the pieces are back.

| File | Gets | Returns | Must hold, whoever else runs at the same moment |
|---|---|---|---|
| `reserve.sql` | `@shop` `@sku` `@quantity` | No row, or the verdict and the number that is offered (empty if there is no offer) | It takes all of the quantity or nothing, in one statement. `pieces` is never below 0, also without this statement (a check). Nobody who finds enough is refused, and nobody is accepted who does not. What it offers was there when it refused and is still there when the refusal is committed. It is less than was wanted and never 0 |
| `was_offered.sql` | `@shop` `@feed` `@instead_of` `@sku` | One row: yes or no | Yes only for an order of the same shop, feed and item that was refused with an offer. It changes nothing |
| `effect.sql` | What the event says, and `@shop` `@feed` `@event_id` `@instead_of` | One row changed | The accepted order, and the total of its shop |
| `refuse.sql` | The same, and `@verdict` `@offered` | One row changed | The refused order, and no total |

An item that is in no stock is not known: the event is set aside for a person, at once and with a reason, and nothing else happens.
The same for an answer that names no such order.

**Why it writes also when it refuses.** A statement in PostgreSQL's normal mode reads what was committed when it began. If it then
has to wait for a row, it looks at that row again, but a number that it read beside it stays old. So the number that is offered
has to come from the row that the refusal itself has written. That costs a write for each refusal, and those who ask for the same
item wait for each other, also when they are refused.

## What can happen, and what must be true afterwards

| | What happens | What must be true |
|---|---|---|
| 1 | 2, 10 and 50 buyers on two channels want the last piece at the same moment | One is accepted, all others are sold out, and 0 pieces are left |
| 2 | Seven pieces, and orders for 1 to 3 | Never more than seven. Nobody gets a part of what they wanted |
| 3 | The same event comes again, also after the item has run out | The same verdict, once. No second piece is taken |
| 4 | The same number on two channels of a shop | Two orders, two verdicts |
| 5 | An item that nobody knows | Set aside, not sold out. No piece is taken anywhere |
| 6 | The same item in another shop | Its pieces stay as they are |
| 7 | The worker is killed after the mark, the reservation, the order, or the commit | One verdict, and its pieces taken once or not at all |
| 8 | A worker comes back after its claim has ended | It changes nothing: it learns that at the mark, before it takes a piece |
| 9 | A stopped worker holds an item | The others wait, 2 seconds at a time, are not counted as failed, and then get their verdict. Orders for other items wait only while every loop waits at that row. If the worker had already written an accepted order (`effect.sql`), it holds the total of its shop too: then accepted orders of that shop for other items wait as well, and are not counted as failed. Other shops go on as long as a loop is free |
| 10 | The connection breaks after the commit and before anybody heard of it | Not sold a second time |
| 11 | The database is killed in the middle of the rush | The same sums afterwards |
| 12 | Somebody wants 3, and 2 are there | Refused, and 2 are offered. The 2 stay there |
| 13 | Somebody else takes some of them while the refusal waits | What is offered is what was left, not what was there when the statement began |
| 14 | Nothing is there, or nobody knows the item | No offer |
| 15 | Two are offered the same 2, and both say yes | One gets them, the other is sold out |
| 16 | Nobody answers an offer | Nothing happens. It never becomes an order by itself |
| 17 | An answer names an order of another shop or channel, one that was not refused with an offer, or is for another item | Set aside with a reason. Nothing is taken, and the named order stays as it was |
| 18 | Two answers to one offer | Two orders, each decided by itself. The refused one stays as it was |
| 19 | The event of a refused order comes again | The same offer, also when nothing is there any more |

Counted from outside, by a program in another language: the orders of an item wait for each other, so they can be decided once
more, one after the other, in the order in which the database committed them. Every verdict and every offer has to come out the
same. For each shop and item, the pieces at the start are the pieces of all accepted orders and the pieces that are left.

## What it does not promise

- Who comes first. The first is who was worked on first, not who clicked first.
- That nothing else waits for a held item. While every loop of the workers waits at its row, nothing else is worked on, 2
  seconds at a time. So one item that very many want at the same moment holds up the others too. And a worker that stops, or
  vanishes without the database hearing of it, after `effect.sql` holds up every accepted order of that shop until the database
  ends its transaction.
- That an order that was set aside comes back by itself. Sending the same event again is only counted: it stays set aside,
  also when its item is in the stock by then.
- That an offer is still there when it is answered. Nothing is held for a buyer: otherwise anybody could block the stock by asking
  for too many. If that ever comes, it needs a time limit.
- A cancelled order, or new stock. Nothing fills the stock yet.
- **That a shop's stock stays a secret from its buyers.** An offer tells how many pieces there are, so whoever may order can learn
  the stock of that shop, by asking for too many. Not the stock of another shop. Only the signature of the feed limits that now.
