"""Counts from outside: what the database holds at the end, against what was sent. It uses none of the platform's code."""

import collections
import json
import re

from feed import MARK


# How far apart the clock of the database and ours may be, in seconds. They are on one machine, or the database is in a small
# machine of its own on it (Docker on a Mac), whose clock can be off after a sleep: then a time is said to be moved that is not.
CLOCKS = 3


def problems(world, sent):
    """Every difference, in words. Nothing means that each event had its effect exactly once, and the right one."""
    return sent.problems + inbox(world, sent) + effects(world, sent) + stock(world) + tellings(world)


def inbox(world, sent):
    """What is kept of the events, and how they ended."""
    found = []
    events = sent.events
    rows = {(feed, id): row for feed, id, *row in world.ask("select feed, event_id, shop, body, state, attempts, deliveries, reason, date_part('epoch', received_at) from inbox")}

    found += [f"lost: {key} was sent and is not there" for key in events.keys() - rows.keys()]
    found += [f"made up: {key} is there and was never sent" for key in rows.keys() - events.keys()]
    for key in events.keys() & rows.keys():
        event, (shop, body, state, attempts, deliveries, reason, received) = events[key], rows[key]
        if bytes(body) != event.body:
            found.append(f"changed: {key} has another body")
        if shop != event.feed.shop:
            found.append(f"in the wrong place: {key} is with {shop}")
        if state != event.ends:
            found.append(f"not settled as it should be: {key} is {state}, {reason}")
        if state == "aside" and not reason:
            found.append(f"silent: {key} is aside without a reason")
        if attempts < 1:
            found.append(f"not counted: {key} has no attempt")
        # An answer can get lost after the event was stored, so there can be more deliveries than answers.
        if not sent.taken[key] <= deliveries <= sent.tries[key]:
            found.append(f"not counted: {key} was taken {sent.taken[key]} times, tried {sent.tries[key]} times and counted {deliveries} times")
        # The moment of the first delivery stays, however often it comes again.
        if received is None or not sent.first_try[key] - CLOCKS <= received <= sent.first_yes.get(key, received) + CLOCKS:
            found.append(f"moved: {key} was first sent at {sent.first_try[key]:.1f}, first taken at {sent.first_yes.get(key)} and says that it came at {received}")

    beside = collections.defaultdict(set)
    for feed, id, body in world.ask("select feed, event_id, body from conflicts"):
        beside[feed, id].add(bytes(body))
    for key in beside.keys() | sent.conflicts.keys():
        if beside.get(key) != sent.conflicts.get(key):
            found.append(f"the other bodies of {key} are not kept as they should be")

    marked = world.one(
        "select (select count(*) from inbox where position(%s::bytea in body) > 0) + (select count(*) from conflicts where position(%s::bytea in body) > 0)"
        " + (select count(*) from orders where position(%s::text in number) > 0)", MARK.encode(), MARK.encode(), MARK)
    if marked:
        found.append(f"forged: {marked} traces of a forged event are stored")
    return found


def effects(world, sent):
    """What the events have changed."""
    found = []
    events = sent.events
    made, accepted = collections.defaultdict(list), set()
    for feed, id, verdict, *order in world.ask("select feed, event_id, verdict, shop, number, sku, quantity, cents, instead_of from orders"):
        made[feed, id].append(tuple(order))
        if verdict == "accepted":
            accepted.add((feed, id))
    for key, orders in made.items():
        event = events.get(key)
        wanted = [(event.feed.shop, event.number, event.sku, event.quantity, event.cents, event.instead_of)] if event and event.ends == "done" else []
        if len(orders) > 1:
            found.append(f"twice: {key} had its effect {len(orders)} times")
        elif orders != wanted:
            found.append(f"wrong effect: {key} made {orders}")
    found += [f"no effect: {key}" for key, event in events.items() if event.ends == "done" and key not in made]

    # The totals are added up one by one, so they show what the orders cannot: an effect that was half made. What was refused
    # is in no total. Whether it was rightly refused is for stock() to say.
    wanted = collections.defaultdict(lambda: [0, 0])
    for key, event in events.items():
        if event.ends == "done" and key in accepted:
            wanted[event.feed.shop][0] += 1
            wanted[event.feed.shop][1] += event.cents
    totals = {shop: [orders, int(cents)] for shop, orders, cents in world.ask("select shop, orders, cents from totals")}
    if totals != dict(wanted):
        found.append(f"the totals are {totals} and should be {dict(wanted)}")
    return found


def stock(world):
    """Who got what. The orders of an item wait for each other, so they can be decided once more, one after the other, in the
    order in which the database committed them. Every verdict and every offer has to come out the same, and what is left too.

    Two orders of one item cannot be committed at the same moment: the second waits at the row until the first has committed. A
    clock of the database that goes back would put two of them the wrong way round, and that is said here as a wrong verdict.
    """
    found = []
    left = dict(world.stocked)
    orders = world.ask("select shop, sku, feed, event_id, quantity, verdict, offered, xmin::text from orders order by pg_xact_commit_timestamp(xmin)")
    # Each order is written by the transaction of its own event, and never changed afterwards. One that was changed by another
    # transaction would stand in the wrong place below, so that its verdict could look right.
    together = collections.Counter(xmin for *_, xmin in orders)
    found += [f"changed: {feed, id} was written or changed by the transaction of another order" for _, _, feed, id, *_, xmin in orders if together[xmin] > 1]
    for shop, sku, feed, id, quantity, *told, _ in orders:
        if (shop, sku) not in left:
            # Nobody knows this item. effects() says so.
            continue
        there = left[shop, sku]
        right = ["accepted", None] if quantity <= there else ["not_enough", there] if there else ["sold_out", None]
        if told != right:
            found.append(f"wrong verdict: {feed, id} wanted {quantity}, {there} were there, and it was told {told} instead of {right}")
        if right[0] == "accepted":
            left[shop, sku] -= quantity
    now = {(shop, sku): pieces for shop, sku, pieces in world.ask("select shop, sku, pieces from stock")}
    found += [f"not what is left: {key} has {now.get(key)} and should have {left.get(key)}" for key in sorted(now.keys() | left.keys()) if now.get(key) != left.get(key)]
    return found


def tellings(world):
    """Who heard what: each order of a feed with a receiver is told, with its own verdict, under one id and with one body. Twice
    is allowed, and another verdict is not. Nothing else is heard."""
    receiver = getattr(world, "receiver", None)
    if receiver is None:
        return []
    found = []
    orders = {(feed, id): rest for feed, id, *rest in world.ask("select feed, event_id, shop, number, verdict, offered, instead_of from orders")}
    rows = collections.defaultdict(list)
    for feed, id, telling, body, state, reason in world.ask("select feed, event_id, id::text, body, state, reason from outbox"):
        rows[feed, id].append((telling, bytes(body), state, reason))
    heard = collections.defaultdict(list)
    for one in receiver.all():
        heard[one.id].append(one)

    found += [f"told of nothing: {key} has a telling and no order" for key in sorted(rows.keys() - orders.keys())]
    for key, (shop, number, verdict, offered, instead_of) in orders.items():
        if len(rows.get(key, [])) != 1:
            found.append(f"not one telling: {key} has {len(rows.get(key, []))}")
            continue
        telling, body, state, reason = rows[key][0]
        says = {"type": "order.decided", "shop": shop, "feed": key[0], "order": number, "verdict": verdict}
        says |= ({} if offered is None else {"offered": offered}) | ({} if instead_of is None else {"instead_of": instead_of})
        if json.loads(body) != says:
            found.append(f"another verdict: {key} is to be told {body!r} and was decided {says}")
        all = heard.pop(telling, [])
        if key[0] not in receiver.secrets:
            if state != "aside" or all:
                found.append(f"nobody is named for {key}, and its telling is {state}, heard {len(all)} times")
            continue
        if state == "waiting":
            found.append(f"not told yet: {key}, {reason}")
        if state == "aside" and not reason:
            found.append(f"silent: the telling of {key} is aside without a reason")
        if state == "told" and not any(one.answer in ("yes", "endless") for one in all):
            found.append(f"not heard: {key} counts as told, and its receiver never took it")
        if any(one.body != body or one.feed != key[0] for one in all):
            found.append(f"told otherwise: {key} was heard with another body, or at another address")
        if not all_signed(all):
            found.append(f"badly signed: {key}")
        # As old as a careful receiver takes: a test can stop a sender for some seconds between signing and sending.
        if any(abs(one.old) > 300 for one in all):
            found.append(f"an old time: {key}")
    found += [f"made up: {len(all)} requests under {id}, which is no telling" for id, all in heard.items()]
    return found


def all_signed(heard):
    return all(one.signed for one in heard)


def secrets_in_logs(world, sent):
    """Logs get copied to many places, so nothing that could be used again may stand in them."""
    needles = {f"the secret of {feed.name}": feed.written()[6:].encode() for feed in world.feeds}
    needles |= {f"the secret of {feed.name}, as bytes": feed.secret for feed in world.feeds}
    receiver = getattr(world, "receiver", None)
    if receiver:
        needles |= {f"the secret of the receiver of {feed}": receiver.written(feed)[6:].encode() for feed in receiver.secrets}
        # An address can hold a key of the receiver's, so none may stand in a log.
        needles |= {"the address of a receiver": b"/told/"}
    needles |= {"the password of the database": world.password.encode(), "a forged event": MARK.encode(), "a body": b"placed_at", "a signature": b"v1,"}
    # The log is JSON, which writes some characters in another way.
    needles |= {f"{what}, as JSON": needle.replace(b"+", b"\\u002B") for what, needle in needles.items() if b"+" in needle}
    return [f"{what} stands in {name}" for name, text in world.logs().items() for what, needle in needles.items() if needle in text]


def not_said(world):
    """Everything that was set aside waits for a person, so a log has to say so."""
    logs = b"".join(world.logs().values())
    silent = [f"aside and nobody said so: {id}" for id, in world.ask("select event_id from inbox where state = 'aside'")
              if f"{id}: set aside after attempt".encode() not in logs and not re.search(rb"%s: attempt \d+ ended as aside" % re.escape(id.encode()), logs)]
    if getattr(world, "receiver", None):
        # A line for it, or, if whoever set it aside was killed before saying so, a line that counts those of its feed.
        silent += [f"a telling is aside and nobody said so: {id}" for feed, id in world.ask("select feed, event_id from outbox where state = 'aside'")
                   if f"{id}: the telling is set aside".encode() not in logs and not re.search(rb"%s: [1-9]\d* tellings are set aside" % re.escape(feed.encode()), logs)]
    return silent
