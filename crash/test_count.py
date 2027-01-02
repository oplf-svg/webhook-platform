"""The counter itself: tables that are right, and tables that are wrong in one way each. It needs no database."""

import copy
import dataclasses
import json
import re

import pytest

import count
from feed import MARK, Event, Feed, Sent, order
from receiver import Heard

NOW = 1_790_000_000.0


class Tables:
    """Answers the questions of the counter from lists. The order of the orders is the one in which they were committed."""

    def __init__(self):
        web, app, south = Feed("north-web", "north"), Feed("north-app", "north"), Feed("south-web", "south")
        self.feeds = [web, app, south]
        self.stocked = {("north", "BOX"): 5, ("north", "BAG"): 9, ("south", "BOX"): 1}
        self.sent = Sent()
        self.events = [
            order(web, "N-1", id="e1", sku="BOX", quantity=3, cents=300), order(app, "N-1", id="e2", sku="BOX", quantity=3, cents=301),
            order(app, "N-2", id="e3", sku="BOX", quantity=2, cents=200, instead_of="N-1"), order(web, "N-3", id="e4", sku="BOX", quantity=1, cents=100),
            Event(web, "e5", b"{", "aside"), order(web, "N-4", id="e6", sku="HAT", ends="aside"), order(south, "N-1", id="e7", sku="BOX", quantity=1, cents=7),
        ]
        ends = {"e1": ("accepted", None), "e2": ("not_enough", 2), "e3": ("accepted", None), "e4": ("sold_out", None), "e7": ("accepted", None)}
        for event in self.events:
            self.sent.events[event.key] = event
            self.sent.tries[event.key], self.sent.taken[event.key] = 3, 2
            self.sent.first_try[event.key], self.sent.first_yes[event.key] = NOW, NOW + 1
        self.rows = {
            "inbox": [dict(feed=event.feed.name, event_id=event.id, shop=event.feed.shop, body=event.body, state=event.ends, attempts=1, deliveries=2, reason=None if event.ends == "done" else "a reason", received_at=NOW + 0.5) for event in self.events],
            "conflicts": [],
            "orders": [dict(shop=event.feed.shop, number=event.number, feed=event.feed.name, event_id=event.id, sku=event.sku, quantity=event.quantity, cents=event.cents, instead_of=event.instead_of,
                            verdict=ends[event.id][0], offered=ends[event.id][1], xmin=str(700 + at)) for at, event in enumerate(self.events) if event.id in ends],
            "totals": [dict(shop="north", orders=2, cents=500), dict(shop="south", orders=1, cents=7)],
            "stock": [dict(shop="north", sku="BOX", pieces=0), dict(shop="north", sku="BAG", pieces=9), dict(shop="south", sku="BOX", pieces=0)],
        }

    def ask(self, sql, *values):
        names, table = re.match(r"select (.+?) from (\w+)", sql).groups()
        names = [re.sub(r"::\w+$", "", name.strip()) for name in re.sub(r"date_part\('epoch', (\w+)\)", r"\1", names).split(",")]
        rows = self.rows[table]
        # The orders come in the order of their commits only when they are asked for so.
        if table == "orders" and "order by pg_xact_commit_timestamp(xmin)" not in sql:
            rows = rows[::-1]
        return [tuple(row[name] for name in names) for row in rows]

    def one(self, sql, *values):
        return sum(MARK.encode() in row["body"] for table in ("inbox", "conflicts") for row in self.rows[table]) + sum(MARK in row["number"] for row in self.rows["orders"])

    def row(self, table, **where):
        return next(row for row in self.rows[table] if all(row[name] == value for name, value in where.items()))

    def problems(self):
        return count.problems(self, self.sent)


@pytest.fixture
def tables():
    return Tables()


def test_right_tables_have_no_problem(tables):
    assert tables.problems() == []


def change(table, where, **values):
    def make(tables):
        tables.row(table, **where).update(values)
    return make


def drop(table, **where):
    def make(tables):
        tables.rows[table].remove(tables.row(table, **where))
    return make


def more(table, where, **values):
    def make(tables):
        tables.rows[table].append(copy.copy(tables.row(table, **where)) | values)
    return make


def both(*changes):
    def make(tables):
        for one in changes:
            one(tables)
    return make


def earlier(id):
    """This one was committed before all others."""
    def make(tables):
        tables.rows["orders"].insert(0, tables.rows["orders"].pop(next(at for at, row in enumerate(tables.rows["orders"]) if row["event_id"] == id)))
    return make


WEB, APP = dict(feed="north-web"), dict(feed="north-app")
NORTH_BOX = dict(shop="north", sku="BOX")

# What is wrong, what the counter has to say of it (its first words), and the change.
WRONG = [
    ("an event is lost", "lost", drop("inbox", event_id="e1")),
    ("an event that nobody sent", "made up", more("inbox", dict(event_id="e1"), event_id="e9")),
    ("another body", "changed", change("inbox", dict(event_id="e1"), body=b"{}")),
    ("another shop", "in the wrong place", change("inbox", dict(event_id="e1"), shop="south")),
    ("left waiting", "not settled", change("inbox", dict(event_id="e1"), state="waiting")),
    ("set aside without a reason", "silent", change("inbox", dict(event_id="e5"), reason=None)),
    ("no attempt", "not counted", change("inbox", dict(event_id="e1"), attempts=0)),
    ("a delivery that is not counted", "not counted", change("inbox", dict(event_id="e1"), deliveries=1)),
    ("a delivery too many", "not counted", change("inbox", dict(event_id="e1"), deliveries=4)),
    ("the moment of the last delivery instead of the first", "moved", change("inbox", dict(event_id="e1"), received_at=NOW + 60)),
    ("a moment before it was sent", "moved", change("inbox", dict(event_id="e1"), received_at=NOW - 60)),
    ("no moment", "moved", change("inbox", dict(event_id="e1"), received_at=None)),
    ("another body that nobody sent", "the other bodies", lambda tables: tables.rows["conflicts"].append(dict(feed="north-web", event_id="e1", body=b"{}"))),
    ("another body is not kept", "the other bodies", lambda tables: tables.sent.conflicts.update({("north-web", "e1"): {b"{}"}})),
    ("a forged body", "forged", lambda tables: tables.rows["conflicts"].append(dict(feed="north-web", event_id="e1", body=MARK.encode()))),
    ("a forged order", "forged", change("orders", dict(event_id="e1"), number=f"{MARK}-1")),
    ("an order is missing", "no effect", both(drop("orders", event_id="e7"), change("totals", dict(shop="south"), orders=0, cents=0), change("stock", dict(shop="south"), pieces=1))),
    ("a refused order is not kept", "no effect", drop("orders", event_id="e4")),
    ("an order twice", "twice", more("orders", dict(event_id="e1"))),
    ("an order of nobody", "wrong effect", more("orders", dict(event_id="e1"), event_id="e9")),
    ("an order of an item that nobody knows", "wrong effect", more("orders", dict(event_id="e4"), event_id="e6", number="N-4", sku="HAT")),
    ("another quantity", "wrong effect", change("orders", dict(event_id="e1"), quantity=2)),
    ("another price", "wrong effect", change("orders", dict(event_id="e1"), cents=1)),
    ("another item", "wrong effect", change("orders", dict(event_id="e1"), sku="BAG")),
    ("an answer that names nothing", "wrong effect", change("orders", dict(event_id="e3"), instead_of=None)),
    ("an answer that names another order", "wrong effect", change("orders", dict(event_id="e3"), instead_of="N-2")),
    ("an order that answers nothing names one", "wrong effect", change("orders", dict(event_id="e1"), instead_of="N-9")),
    ("a total that is too high", "the totals", change("totals", dict(shop="north"), cents=501)),
    ("a refused order is in the total", "the totals", change("totals", dict(shop="north"), orders=3, cents=801)),
    ("an accepted order is not in the total", "the totals", change("totals", dict(shop="south"), orders=0, cents=0)),
    ("a total of a shop that sold nothing", "the totals", more("totals", dict(shop="south"), shop="west")),
    ("sold although nothing is there", "wrong verdict", both(change("orders", dict(event_id="e4"), verdict="accepted"), change("totals", dict(shop="north"), orders=3, cents=600))),
    ("a part is sold", "wrong verdict", both(change("orders", dict(event_id="e2"), verdict="accepted", offered=None), change("totals", dict(shop="north"), orders=3, cents=801))),
    ("refused although enough is there", "wrong verdict", both(change("orders", dict(event_id="e7"), verdict="sold_out"), drop("totals", shop="south"), change("stock", dict(shop="south"), pieces=1))),
    ("sold out although something is there", "wrong verdict", change("orders", dict(event_id="e2"), verdict="sold_out", offered=None)),
    ("an offer although nothing is there", "wrong verdict", change("orders", dict(event_id="e4"), verdict="not_enough", offered=1)),
    ("an old number is offered", "wrong verdict", change("orders", dict(event_id="e2"), offered=5)),
    ("more is offered than is there", "wrong verdict", change("orders", dict(event_id="e2"), offered=3)),
    ("nothing is offered", "wrong verdict", change("orders", dict(event_id="e2"), offered=None)),
    ("an accepted order with an offer", "wrong verdict", change("orders", dict(event_id="e1"), offered=2)),
    ("no verdict", "wrong verdict", change("orders", dict(event_id="e1"), verdict=None)),
    ("whoever came last is served first", "wrong verdict", earlier("e4")),
    ("an order is changed by the transaction of another", "changed", change("orders", dict(event_id="e2"), xmin="702")),
    ("a piece is gone", "not what is left", change("stock", dict(shop="south"), pieces=-1)),
    ("a piece too many", "not what is left", change("stock", NORTH_BOX, pieces=1)),
    ("a piece of another item is gone", "not what is left", change("stock", dict(sku="BAG"), pieces=8)),
    ("the pieces of another shop are gone", "not what is left", both(change("stock", NORTH_BOX, pieces=1), change("stock", dict(shop="south"), pieces=-1))),
    ("an item is lost", "not what is left", drop("stock", sku="BAG")),
    ("an item is made up", "not what is left", more("stock", dict(sku="BAG"), sku="HAT")),
]


@pytest.mark.parametrize(("says", "make"), [row[1:] for row in WRONG], ids=[row[0] for row in WRONG])
def test_a_wrong_table_is_noticed(tables, says, make):
    make(tables)
    found = tables.problems()
    assert [line for line in found if line.startswith(says)], found


def test_a_problem_while_sending_is_one_at_the_end(tables):
    tables.sent.problem("a real event was answered with 500")
    assert tables.problems() == ["a real event was answered with 500"]


# What is told, counted from outside: tables that are right, and each way of being wrong.

class Told(Tables):
    """The same tables, with somebody who is told about every order of north-web, north-app and south-web."""

    def __init__(self):
        super().__init__()
        self.receiver = self
        self.secrets = {feed.name: b"" for feed in self.feeds}
        self.rows["outbox"], self.said = [], []
        for number, order in enumerate(self.rows["orders"]):
            says = {"type": "order.decided", "shop": order["shop"], "feed": order["feed"], "order": order["number"], "verdict": order["verdict"]}
            says |= ({} if order["offered"] is None else {"offered": order["offered"]}) | ({} if order["instead_of"] is None else {"instead_of": order["instead_of"]})
            body, id = json.dumps(says).encode(), f"t{number}"
            self.rows["outbox"].append(dict(feed=order["feed"], event_id=order["event_id"], id=id, body=body, state="told", reason=None))
            self.said.append(Heard(order["feed"], id, body, True, 0.1, "yes"))

    def all(self):
        return self.said


def heard(at, **values):
    def make(tables):
        tables.said[at] = dataclasses.replace(tables.said[at], **values)
    return make


def test_right_tellings_have_no_problem():
    assert Told().problems() == []


def test_heard_twice_is_allowed():
    tables = Told()
    tables.said.append(tables.said[0])
    assert tables.problems() == []


@pytest.mark.parametrize(("what", "make"), [
    ("not one telling", drop("outbox", event_id="e1")),
    ("another verdict", change("outbox", {"event_id": "e1"}, body=b'{"type":"order.decided","shop":"north","feed":"north-web","order":"N-1","verdict":"sold_out"}')),
    ("told of nothing", drop("orders", event_id="e7")),
    ("not told yet", change("outbox", {"event_id": "e1"}, state="waiting")),
    ("silent", change("outbox", {"event_id": "e1"}, state="aside")),
    ("not heard", heard(0, answer="no")),
    ("told otherwise", heard(0, body=b"{}")),
    ("told otherwise", heard(0, feed="north-app")),
    ("badly signed", heard(0, signed=False)),
    ("an old time", heard(0, old=400.0)),
    ("made up", heard(0, id="another")),
])
def test_wrong_tellings_are_seen(what, make):
    tables = Told()
    make(tables)
    assert any(problem.startswith(what) for problem in count.tellings(tables)), count.tellings(tables)

