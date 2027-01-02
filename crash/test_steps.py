"""One thing goes wrong at a time, mostly at a place that is known. The numbers are those of the table in docs/contract.md."""

import collections
import concurrent.futures
import json
import re
import shutil
import threading
import time
import urllib.request
import uuid

import pytest

import count
from feed import FORGERIES, Courier, Event, Feed, Sender, github_feed, github_signed, order, run_body
from world import BUILD, ROOT, Line, Slot, free_port, wait_until

POISON = "worker.read.POISON:kill:1"


def check(world, sent):
    """Everything is settled, every event had its effect exactly once, and the logs say neither too much nor too little."""
    world.settle()
    assert count.problems(world, sent) == []
    assert count.secrets_in_logs(world, sent) == []
    said(world)


def said(world):
    """Whatever was set aside is said in a log, a moment later."""
    wait_until("what was set aside is said", lambda: not count.not_said(world), 5)


def some(feeds, many, start=0):
    return [order(feeds[number % len(feeds)], f"N-{number}", cents=100 + number) for number in range(start, start + many)]


def test_with_nothing_wrong(world, sent, make_sender, feeds):
    world.api()
    world.worker()
    sender = make_sender(world)
    assert [sender.deliver(event) for event in some(feeds, 40)] == [202] * 40
    check(world, sent)


@pytest.mark.parametrize("how", FORGERIES)
def test_1_forged(world, sent, make_sender, feeds, how):
    api = world.api()
    world.worker()
    sender = make_sender(world)
    for number in range(5):
        sender.forge(how, feeds[0], feeds[2], f"forged-{number}")
    sender.deliver(order(feeds[0], "N-1"))
    assert sum(sent.forged.values()) == 5
    # One line about all five, because a feed that is refused must not go unnoticed and must not fill the log.
    assert sum(b": refused " in line for line in api.log.read_bytes().splitlines()) == 1
    check(world, sent)


@pytest.mark.parametrize("how", FORGERIES)
def test_2_a_forged_one_comes_first_with_the_id_of_a_real_one(world, sent, make_sender, feeds, how):
    world.api()
    world.worker()
    sender = make_sender(world)
    sender.forge(how, feeds[0], feeds[2], "evt_N-1")
    assert sender.deliver(order(feeds[0], "N-1", id="evt_N-1")) == 202
    check(world, sent)


def test_3_sent_again_at_once_and_later(world, sent, make_sender, feeds):
    world.api()
    world.worker()
    sender = make_sender(world)
    for event in some(feeds, 10):
        sender.replay(event)
    world.settle()
    for event in some(feeds, 10):
        assert sender.deliver(event) == 200
    check(world, sent)


def test_4_the_same_event_to_several_copies_at_once(world, sent, make_sender, feeds):
    world.api("api-a")
    world.api("api-b")
    world.worker("worker-a")
    world.worker("worker-b")
    sender = make_sender(world)
    with concurrent.futures.ThreadPoolExecutor(16) as pool:
        for event in some(feeds, 40):
            answers = list(pool.map(sender.deliver, [event] * 16))
            assert sorted(answers) == [200] * 15 + [202]
    check(world, sent)


def test_5_another_body_under_a_used_id(world, sent, make_sender, feeds):
    world.api()
    world.worker()
    sender = make_sender(world)
    for event in some(feeds, 10):
        sender.contradict(event)
    world.settle()
    for event in some(feeds, 10):
        sender.contradict(event)
    assert sorted(map(len, sent.conflicts.values())) == [2] * 10
    check(world, sent)


@pytest.mark.parametrize(("point", "answer"), [("api.after_verify", 202), ("api.after_store", 200)])
def test_6_the_api_is_killed(world, sent, make_sender, feeds, point, answer):
    port = free_port()
    doomed = world.api("doomed", [f"{point}:kill:1"], port)
    world.worker()
    sender = make_sender(world)
    answers = []
    feed = threading.Thread(target=lambda: answers.append(sender.deliver(order(feeds[0], "N-1"))))
    feed.start()
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    world.api("next", port=port)
    feed.join(30)
    # Killed before it was stored, it is new the second time. Killed after that, it is already there.
    assert answers == [answer]
    check(world, sent)


@pytest.mark.parametrize("point", ["worker.after_claim", "worker.after_mark", "worker.after_reserve", "worker.after_effect", "worker.after_commit"])
def test_7_the_worker_is_killed(world, sent, make_sender, feeds, point):
    world.api()
    doomed = world.worker("doomed", [f"{point}:kill:3"])
    sender = make_sender(world)
    for event in some(feeds, 12):
        sender.deliver(event)
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    assert world.unsettled()
    world.worker("next")
    check(world, sent)


# One process that takes the events and makes their effect (PLATFORM_WORKER=inside), as on Azure. A kill ends both at once.
@pytest.mark.parametrize("point", ["api.after_store", "worker.after_claim", "worker.after_mark", "worker.after_effect", "worker.after_commit"])
def test_7_one_process_is_killed(world, sent, make_sender, feeds, point):
    port = free_port()
    doomed = world.api("doomed", [f"{point}:kill:3"], port, inside=True)
    sender = make_sender(world)
    feed = threading.Thread(target=lambda: [sender.deliver(event) for event in some(feeds, 12)])
    feed.start()
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    if point != "api.after_store" and point != "worker.after_commit":
        # What the killed one held is left behind, and the next one has to take it up. (After the commit, or with the API's
        # kill, every event that was stored may already be done.)
        assert world.unsettled()
    world.api("next", port=port, inside=True)
    feed.join(60)
    assert not feed.is_alive()
    check(world, sent)


def test_7_one_process_is_asked_to_stop_while_events_come(world, sent, make_sender, feeds):
    port = free_port()
    first = world.api("first", port=port, inside=True)
    sender = make_sender(world)
    feed = threading.Thread(target=lambda: [sender.deliver(event) for event in some(feeds, 40)])
    feed.start()
    wait_until("some events are in", lambda: world.one("select count(*) from inbox") >= 5)
    first.ask_to_stop()
    # The server ends first and takes nothing new, then the worker finishes what it holds: 0, within the 25 seconds.
    assert first.wait(30) == 0, first.log.read_text(encoding="utf-8")
    world.api("second", port=port, inside=True)
    feed.join(60)
    assert not feed.is_alive()
    check(world, sent)


def test_8_a_worker_stops_for_longer_than_its_claim(world, sent, make_sender, feeds):
    world.api()
    slow = world.worker("slow", ["worker.after_claim:stop:1"])
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-1", cents=700))
    world.wait_for_stop("worker.after_claim")
    world.worker("fast")
    world.settle()
    assert count.problems(world, sent) == []
    slow.go_on()
    wait_until("the slow one notices that it lost its claim", lambda: b"lost its claim" in slow.log.read_bytes())
    check(world, sent)


@pytest.mark.parametrize("point", ["worker.after_mark", "worker.after_reserve", "worker.after_effect"])
def test_9_a_worker_stops_in_its_transaction(world, sent, make_sender, feeds, point):
    world.api()
    slow = world.worker("slow", [f"{point}:stop:1"])
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-first", cents=700))
    world.wait_for_stop(point)
    world.worker("fast")
    for event in some(feeds, 20):
        sender.deliver(event)
    # It still holds the rows, and it will not let go of them by itself.
    world.settle(25)
    slow.go_on()
    wait_until("the slow one notices that it was ended", lambda: b"attempt 1 failed" in slow.log.read_bytes())
    for event in some(feeds, 20, start=20):
        sender.deliver(event)
    check(world, sent)


def test_10_connections_break_at_any_moment(world, sent, make_sender, feeds):
    world.api()
    world.worker("worker-a")
    world.worker("worker-b")
    sender = make_sender(world)
    cut = 0
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        deliveries = [pool.submit(sender.deliver, event) for event in some(feeds, 1500)]
        while not all(delivery.done() for delivery in deliveries) or world.unsettled():
            cut += world.cut_connections(3)
            time.sleep(0.03)
    assert cut >= 60
    check(world, sent)


def test_10_the_answer_to_a_commit_is_lost(world, sent, make_sender, feeds):
    line = Line(world.postgres, re.compile(rb"COMMIT(?!TED)"), every=3)
    world.api()
    worker = world.worker(line=line)
    sender = make_sender(world)
    for event in some(feeds, 60):
        sender.deliver(event)
    check(world, sent)
    line.end()
    assert line.cut >= 15
    # Each time the worker did not know, gave it back, and heard that there was nothing to give back.
    assert sum(b"no longer ours" in entry for entry in worker.log.read_bytes().splitlines()) == line.cut


def test_10_the_answer_to_storing_is_lost(world, sent, make_sender, feeds):
    line = Line(world.postgres, re.compile(rb"event_id"), every=3)
    world.api(line=line)
    world.worker()
    sender = make_sender(world)
    answers = [sender.deliver(event) for event in some(feeds, 30)]
    line.end()
    # Nobody heard that it was stored. The feed sent it again, and then it was already there.
    assert line.cut >= 10
    assert answers.count(200) == sent.answers[503] == line.cut
    world.api("another")
    check(world, sent)


def test_11_the_database_is_killed(world, sent, make_sender, feeds):
    world.api()
    world.worker()
    sender = make_sender(world)
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        deliveries = []
        for round in range(3):
            deliveries += [pool.submit(sender.deliver, event) for event in some(feeds, 400, start=400 * round)]
            wait_until("it is in the middle of it", lambda: sum(sent.taken.values()) > 400 * round + 100)
            world.postgres.kill()
            world.postgres.start_again()
        concurrent.futures.wait(deliveries)
    check(world, sent)


def test_11_the_database_hangs(world, sent, make_sender, feeds):
    world.api()
    world.worker()
    sender = make_sender(world)
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        deliveries = [pool.submit(sender.deliver, event) for event in some(feeds, 600)]
        wait_until("it is in the middle of it", lambda: sum(sent.taken.values()) > 100)
        world.postgres.hang()
        time.sleep(10)
        world.postgres.go_on()
        concurrent.futures.wait(deliveries)
    # Nobody waited for an answer until it came. The feeds were told that it was not stored.
    assert sent.answers[503] > 0
    check(world, sent)


def test_11_the_database_hangs_on_an_open_connection(world, sent, feeds, seed):
    """A new connection ends by itself when nobody answers. One that was open before has to be given up by us."""
    world.api()
    # It waits longer than the platform may, so that an answer can only come from the platform.
    sender = Sender(Courier(world.ports, seed, timeout=60), sent, seed)
    before, during = some(feeds, 2)
    assert sender.deliver(before) == 202
    with concurrent.futures.ThreadPoolExecutor(1) as pool:
        world.postgres.hang()
        try:
            pool.submit(sender.deliver, during)
            wait_until("the feed was told that it was not stored", lambda: sent.answers[503], 20)
        finally:
            world.postgres.go_on()
    world.worker()
    check(world, sent)


@pytest.mark.parametrize("pause", [0, 1.2])
@pytest.mark.parametrize("innocent", [3, 60])
def test_12_an_event_kills_every_worker_that_touches_it(world, sent, make_sender, feeds, innocent, pause):
    """Also with a pause that is longer than any claim, so that all that went down together comes back together."""
    world.settings["PLATFORM_LEASE_MS"] = "500"
    world.api()
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-poison", sku="POISON", ends="aside"))
    for event in some(feeds, innocent):
        sender.deliver(event)
    slots = [Slot(world, "worker", f"worker-{letter}", lambda: [POISON], pause) for letter in "ab"[: 1 if pause else 2]]
    for slot in slots:
        slot.start()
    try:
        world.settle()
        said(world)
    finally:
        for slot in slots:
            slot.finish()
    # Five times, seen from outside, and then nobody touched it any more.
    assert [rest for _, *rest in world.reached()] == [["worker.read.POISON", "kill"]] * 5
    assert world.one("select attempts from inbox where event_id = 'evt_N-poison'") == 5
    # Whatever else was with the worker went down with it once at the most, and is done.
    assert world.one("select count(*) from inbox where event_id <> 'evt_N-poison' and (state <> 'done' or attempts > 2)") == 0
    check(world, sent)


def order_twice():
    """A whole order, but one name in it stands twice, and it is not clear which one counts."""
    return b'{"type":"order.placed","order":"N-1","sku":"BOX-S","quantity":1,"cents":1,"cents":2,"placed_at":"2026-11-24T10:00:00Z"}'


UNREADABLE = [b"", b"{", b"[]", b"\xff\xfe", b"\x00", b'{"type":"order.eaten"}', b'{"type":"order.placed"}', order_twice(), b"[" * 5000]


def test_13_an_event_cannot_be_understood(world, sent, make_sender, feeds):
    world.api()
    world.worker()
    sender = make_sender(world)
    for number, body in enumerate(UNREADABLE):
        sender.deliver(Event(feeds[0], f"evt_bad-{number}", body, "aside"))
        sender.deliver(order(feeds[0], f"N-{number}"))
    check(world, sent)
    # At once, and not after five times.
    assert world.one("select max(attempts) from inbox where state = 'aside'") == 1


def test_14_somebody_holds_what_an_event_needs(world, sent, make_sender, feeds):
    """For longer than five attempts take. That is not the fault of the event."""
    world.api()
    world.worker()
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-first"))
    world.settle()
    with world.postgres.connect(world.database) as connection, connection.transaction():
        connection.execute("select 1 from totals where shop = 'north' for update")
        sender.deliver(order(feeds[0], "N-waits"))
        sender.deliver(order(feeds[2], "N-elsewhere"))
        wait_until("it is tried again", lambda: world.one("select reason from inbox where event_id = 'evt_N-waits'"))
        # The other shop does not wait for it.
        wait_until("the other shop's order is done", lambda: world.one("select state from inbox where event_id = 'evt_N-elsewhere'") == "done")
        # Long enough for five attempts, also with the waits growing.
        time.sleep(17)
    check(world, sent)


def test_15_a_worker_is_asked_to_stop(world, sent, make_sender, feeds):
    world.api()
    sender = make_sender(world)
    for event in some(feeds, 400):
        sender.deliver(event)
    worker = world.worker()
    wait_until("it is busy", lambda: world.one("select count(*) from inbox where state = 'done'") > 10, pause=0.005)
    worker.ask_to_stop()
    assert worker.wait() == 0
    # It left nothing half done, and it did not simply work through all of it.
    assert world.one("select count(*) from inbox where state = 'working'") == 0
    assert world.one("select count(*) from inbox where state = 'waiting'") > 0
    world.worker("next")
    check(world, sent)


def test_16_the_standby_does_not_answer(world, sent, make_sender, feeds):
    """A commit then waits for it. Whoever gives up waiting must not take that for a yes."""
    world.api()
    world.worker()
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-before"))
    world.settle()
    answers, seen = [], []
    with world.postgres.without_its_standby():
        start = time.monotonic()
        feed = threading.Thread(target=lambda: answers.append(sender.deliver(order(feeds[0], "N-waits"))))
        feed.start()

        def look():
            if not seen or seen[-1][1] != sent.answers:
                seen.append((round(time.monotonic() - start, 1), dict(sent.answers)))
            return answers or sent.answers[503] + sent.answers[None] >= 2

        # A yes ends it at once, so that it is seen as a yes and not as a wait that took too long.
        wait_until("somebody gave up waiting, or said yes", look, 40, saw=lambda: seen)
        assert not answers, seen
    feed.join(60)
    # It was there all the time, but only now it is certain.
    assert answers == [200]
    check(world, sent)


@pytest.mark.parametrize(("what", "code"), [("drop table conflicts, inbox", b"42P01"), ("revoke all on inbox from {user}", b"42501")])
def test_17_a_table_or_a_right_is_missing(world, what, code):
    api = world.api()
    world.ask(what.format(user=world.user))
    worker = world.worker()
    # Not an outage, so nobody waits for the end of it.
    assert worker.wait(20) == 1
    assert code in worker.log.read_bytes()
    # A yes is kept for a moment, so the no comes within a few seconds.
    wait_until("the API is not ready", lambda: not world.is_ready(world.ports[0]), 20)
    assert api.alive


def test_18_two_channels_use_the_same_number(make_world, sent, make_sender, feeds):
    """Each channel counts its own orders. With the safety net, because it is the one that could mix them up."""
    world = make_world(net=True)
    world.api()
    world.worker()
    sender = make_sender(world)
    web, app, south = feeds[:3]
    for feed, cents in ((web, 700), (app, 50), (south, 3)):
        sender.deliver(order(feed, "N-1", id=f"evt_{feed.name}", cents=cents))
    world.settle()
    # An id of its own does not make another order of it.
    sender.deliver(order(web, "N-1", id="evt_again", cents=9, ends="aside"))
    check(world, sent)


# What happens when it runs out. The numbers are those of the table in docs/contract-stock.md.

def verdicts(world, sku):
    return dict(world.ask("select verdict, count(*) from orders where sku = %s group by verdict", sku))


@pytest.mark.parametrize("buyers", [2, 10, 50])
def test_stock_1_many_want_the_last_piece(make_world, sent, make_sender, feeds, buyers):
    world = make_world(stock={("north", "LAST"): 1}, PLATFORM_LOOPS="8")
    world.api()
    sender = make_sender(world)
    # On two channels, and all of them are there before anybody works on them.
    for number in range(buyers):
        sender.deliver(order(feeds[number % 2], f"N-{number}", sku="LAST"))
    world.worker("worker-a")
    world.worker("worker-b")
    check(world, sent)
    assert verdicts(world, "LAST") == {"accepted": 1, "sold_out": buyers - 1}


def test_stock_2_nobody_gets_a_part(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "FEW"): 7, ("north", "PAIRS"): 7}, PLATFORM_LOOPS="8")
    world.api()
    sender = make_sender(world)
    for number in range(30):
        sender.deliver(order(feeds[number % 2], f"N-{number}", sku="FEW", quantity=number % 3 + 1))
    # Orders of 1 to 3 can fill seven exactly, and then a program that sells a part does what the right one does. Pairs cannot.
    for number in range(30, 38):
        sender.deliver(order(feeds[number % 2], f"N-{number}", sku="PAIRS", quantity=2))
    world.worker("worker-a")
    world.worker("worker-b")
    check(world, sent)
    # Ten of them want one piece, so all seven are sold.
    assert world.one("select sum(quantity) from orders where sku = 'FEW' and verdict = 'accepted'") == 7
    # In whatever order they are worked on: three pairs, and one piece that nobody gets, because everybody wants two.
    assert verdicts(world, "PAIRS") == {"accepted": 3, "not_enough": 5}
    assert world.one("select pieces from stock where shop = 'north' and sku = 'PAIRS'") == 1


def test_stock_3_sent_again_after_it_has_run_out(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "FEW"): 2})
    world.api()
    world.worker()
    sender = make_sender(world)
    events = [order(feeds[number % 2], f"N-{number}", sku="FEW", quantity=quantity) for number, quantity in enumerate([3, 2, 1])]
    for event in events:
        sender.deliver(event)
        world.settle()
    decided = world.ask("select event_id, verdict, offered from orders order by event_id")
    assert decided == [("evt_N-0", "not_enough", 2), ("evt_N-1", "accepted", None), ("evt_N-2", "sold_out", None)]
    assert [sender.deliver(event) for event in events] == [200] * 3
    check(world, sent)
    assert world.ask("select event_id, verdict, offered from orders order by event_id") == decided


def test_stock_5_an_item_that_nobody_knows(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "ONLY-HERE"): 5})
    world.api()
    world.worker()
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-1", sku="NOWHERE", ends="aside"))
    sender.deliver(order(feeds[2], "N-1", sku="ONLY-HERE", ends="aside"))
    sender.deliver(order(feeds[0], "N-2", sku="ONLY-HERE"))
    check(world, sent)
    # At once, and not after five times.
    assert world.ask("select distinct attempts, reason from inbox where state = 'aside'") == [(1, "nobody knows the item")]


@pytest.mark.parametrize("point", ["worker.after_mark", "worker.after_reserve", "worker.after_effect", "worker.after_commit"])
def test_stock_7_the_worker_is_killed(make_world, sent, make_sender, feeds, point):
    world = make_world(stock={("north", "FEW"): 7})
    world.api()
    doomed = world.worker("doomed", [f"{point}:kill:3"])
    sender = make_sender(world)
    for number in range(12):
        sender.deliver(order(feeds[number % 2], f"N-{number}", sku="FEW", quantity=number % 3 + 1))
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    world.worker("next")
    check(world, sent)


def test_stock_8_a_worker_comes_back_too_late(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "LAST"): 1})
    world.api()
    slow = world.worker("slow", ["worker.after_claim:stop:1"])
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-1", sku="LAST"))
    world.wait_for_stop("worker.after_claim")
    world.worker("fast")
    world.settle()
    sender.deliver(order(feeds[1], "N-2", sku="LAST"))
    world.settle()
    slow.go_on()
    wait_until("the slow one notices that it lost its claim", lambda: b"lost its claim" in slow.log.read_bytes())
    check(world, sent)
    assert verdicts(world, "LAST") == {"accepted": 1, "sold_out": 1}


def test_stock_9_a_worker_stops_while_it_holds_an_item(make_world, sent, make_sender, feeds):
    # A claim of these tests (1.5 seconds) ends while its worker waits for a row (2 seconds), and then another one could take the
    # event again as a second attempt that nobody failed. The worker's own claim lasts 30 seconds.
    world = make_world(stock={("north", "LAST"): 1}, PLATFORM_LEASE_MS="5000")
    world.api()
    slow = world.worker("slow", ["worker.after_reserve:stop:1"])
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-first", sku="LAST"))
    world.wait_for_stop("worker.after_reserve")
    start = time.monotonic()
    world.worker("fast")
    for number in range(4):
        sender.deliver(order(feeds[number % 2], f"N-{number}", sku="LAST"))
    sender.deliver(order(feeds[0], "N-other", sku="BAG"))
    # Who wants something else waits only while every loop waits at the row: one wait of 2 seconds here, as four loops are busy.
    wait_until("the order for another item is done", lambda: world.one("select state from inbox where event_id = 'evt_N-other'") == "done", 4)
    assert world.one("select count(*) from orders where sku = 'LAST'") == 0 and time.monotonic() - start < 5
    world.settle(25)
    slow.go_on()
    wait_until("the slow one notices that it was ended", lambda: b"attempt 1 failed" in slow.log.read_bytes())
    check(world, sent)
    assert verdicts(world, "LAST") == {"accepted": 1, "sold_out": 4}
    # They had to wait, and that was not their fault.
    assert world.one("select max(attempts) from inbox where event_id <> 'evt_N-first'") == 1


def test_stock_9_after_the_order_is_written_the_total_is_held_too(make_world, sent, make_sender, feeds):
    """Then the other items of the shop wait as well, if they are accepted. Another shop has a total of its own."""
    world = make_world(PLATFORM_LEASE_MS="5000")
    world.api()
    slow = world.worker("slow", ["worker.after_effect:stop:1"])
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-first"))
    world.wait_for_stop("worker.after_effect")
    world.worker("fast")
    sender.deliver(order(feeds[0], "N-other", sku="BAG"))
    sender.deliver(order(feeds[2], "N-elsewhere", sku="BAG"))
    wait_until("the other shop's order is done", lambda: world.one("select state from inbox where event_id = 'evt_N-elsewhere'") == "done", 4)
    # It gave up waiting at the total, which the stopped one holds until the database ends its transaction.
    wait_until("the other item of the shop waits", lambda: "55P03" in (world.one("select reason from inbox where event_id = 'evt_N-other'") or ""), 4)
    world.settle(25)
    slow.go_on()
    wait_until("the slow one notices that it was ended", lambda: b"attempt 1 failed" in slow.log.read_bytes())
    check(world, sent)
    # Waiting was not their fault.
    assert world.one("select max(attempts) from inbox where event_id <> 'evt_N-first'") == 1


def test_stock_10_the_answer_to_a_commit_is_lost(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "FEW"): 60})
    line = Line(world.postgres, re.compile(rb"COMMIT(?!TED)"), every=3)
    world.api()
    worker = world.worker(line=line)
    sender = make_sender(world)
    for number in range(60):
        sender.deliver(order(feeds[number % 2], f"N-{number}", sku="FEW", quantity=number % 3 + 1))
    check(world, sent)
    line.end()
    assert line.cut >= 15
    assert sum(b"no longer ours" in entry for entry in worker.log.read_bytes().splitlines()) == line.cut


def test_stock_11_the_database_is_killed_in_the_rush(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "RUSH"): 500}, PLATFORM_LOOPS="8")
    world.api()
    world.worker("worker-a")
    world.worker("worker-b")
    sender = make_sender(world)
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        deliveries = [pool.submit(sender.deliver, order(feeds[number % 2], f"N-{number}", sku="RUSH", quantity=number % 3 + 1)) for number in range(400)]
        for many in (80, 200):
            wait_until("it is in the middle of it", lambda: sum(sent.taken.values()) > many)
            world.postgres.kill()
            world.postgres.start_again()
        concurrent.futures.wait(deliveries)
    check(world, sent)
    assert verdicts(world, "RUSH").keys() >= {"accepted", "sold_out"}


def test_stock_15_two_say_yes_to_the_same_pieces(make_world, sent, make_sender, feeds):
    """And nobody is asked: an offer that nobody answers stays what it is."""
    world = make_world(stock={("north", "FEW"): 2})
    world.api()
    world.worker()
    sender = make_sender(world)
    web, app = feeds[:2]
    for feed in (web, app):
        sender.deliver(order(feed, "N-1", id=f"evt_{feed.name}", sku="FEW", quantity=3))
    world.settle()
    assert world.ask("select verdict, offered from orders") == [("not_enough", 2)] * 2
    for feed in (web, app):
        sender.deliver(order(feed, "N-2", id=f"yes_{feed.name}", sku="FEW", quantity=2, instead_of="N-1"))
    check(world, sent)
    assert verdicts(world, "FEW") == {"not_enough": 2, "accepted": 1, "sold_out": 1}


def test_stock_17_an_answer_that_names_no_offer(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "FEW"): 2, ("north", "NONE"): 0, ("south", "FEW"): 9})
    world.api()
    world.worker()
    sender = make_sender(world)
    web, app, south = feeds[:3]
    # Refused with an offer, accepted, and sold out.
    sender.deliver(order(web, "N-1", sku="FEW", quantity=3))
    sender.deliver(order(web, "N-2", sku="BAG"))
    sender.deliver(order(web, "N-3", sku="NONE"))
    world.settle()
    before = world.ask("select orders::text from orders order by number")
    wrong = [(web, "N-9", "FEW"), (web, "N-2", "BAG"), (web, "N-3", "NONE"), (web, "N-1", "BAG"), (app, "N-1", "FEW"), (south, "N-1", "FEW")]
    for number, (feed, instead_of, sku) in enumerate(wrong):
        sender.deliver(order(feed, f"W-{number}", sku=sku, instead_of=instead_of, ends="aside"))
    check(world, sent)
    assert world.ask("select distinct attempts, reason from inbox where state = 'aside'") == [(1, "it answers an offer that was not made")]
    assert world.ask("select orders::text from orders order by number") == before
    # And this one is right.
    sender.deliver(order(web, "N-4", sku="FEW", quantity=2, instead_of="N-1"))
    check(world, sent)


def test_stock_18_two_answers_to_one_offer(make_world, sent, make_sender, feeds):
    world = make_world(stock={("north", "FEW"): 2})
    world.api()
    world.worker()
    sender = make_sender(world)
    for number, (quantity, instead_of) in enumerate([(3, None), (1, "N-0"), (2, "N-0"), (1, "N-2"), (1, "N-2")]):
        sender.deliver(order(feeds[0], f"N-{number}", sku="FEW", quantity=quantity, instead_of=instead_of))
        world.settle()
    check(world, sent)
    assert world.ask("select number, verdict, offered, instead_of from orders order by number") == [
        ("N-0", "not_enough", 2, None), ("N-1", "accepted", None, "N-0"), ("N-2", "not_enough", 1, "N-0"), ("N-3", "accepted", None, "N-2"), ("N-4", "sold_out", None, "N-2"),
    ]


def test_a_worker_that_breaks_says_so(make_world, tmp_path, monkeypatch):
    """One of its loops meets what should never happen. The others must not go on as if all was well."""
    folder = tmp_path / "sql"
    shutil.copytree(ROOT / "db", folder)
    (folder / "claim.sql").write_text("with once as (select nextval('once') as call where @max_attempts > 0 and not @only_waiting is null) select 'a', 'b', 'c', ''::bytea, 1 from once, generate_series(1, 2) where call = 3", encoding="utf-8")
    monkeypatch.setenv("PLATFORM_SQL", str(folder))
    world = make_world()
    world.ask("create sequence once")
    world.ask(f"grant usage on sequence once to {world.user}")
    worker = world.worker()
    assert worker.wait(20) == 1
    assert b"more than one row" in worker.log.read_bytes()


def test_the_safety_net_alone(make_world, sent, make_sender, feeds, tmp_path, monkeypatch):
    """With an inbox that decides nothing at all, an order still counts once."""
    folder = tmp_path / "sql"
    shutil.copytree(ROOT / "db", folder)
    (folder / "claim.sql").write_text("select feed, event_id, shop, body, 1 from inbox where state <> 'done' or random() < 0.5 order by random() limit 1", encoding="utf-8")
    (folder / "finish.sql").write_text("update inbox set state = 'done' where feed = @feed and event_id = @event_id", encoding="utf-8")
    (folder / "give_back.sql").write_text("select 'waiting' where false", encoding="utf-8")
    (folder / "set_aside.sql").write_text("select 'a', 'b', 1, 'c' where false", encoding="utf-8")
    monkeypatch.setenv("PLATFORM_SQL", str(folder))
    world = make_world(net=True)
    world.api()
    sender = make_sender(world)
    for event in some(feeds, 60):
        sender.deliver(event)
    workers = [world.worker("worker-a"), world.worker("worker-b")]
    wait_until("each order is there", lambda: world.one("select count(*) from orders") == 60)
    caught = wait_until("the net had something to catch", lambda: sum(worker.log.read_bytes().count(b"the order is already there") for worker in workers) > 100)
    assert caught
    assert count.effects(world, sent) == []
    # What it caught took no second piece either.
    assert count.stock(world) == []


def test_the_build_for_production_has_no_faults(make_world, sent, make_sender, feeds):
    """The same settings that kill a test build do nothing to the one that is meant to be used."""
    # The worker's loop is in Platform.Data, which the worker and the API (for PLATFORM_WORKER=inside) both bring.
    for dll, point in (("api/Platform.Api.dll", "api.after_store"), ("worker/Platform.Data.dll", "worker.after_claim"), ("api/Platform.Data.dll", "worker.after_claim"), ("worker/Platform.Data.dll", "teller.after_send"), ("worker/Platform.Data.dll", "teller.after_again")):
        assert point.encode("utf-16-le") in (BUILD / "faults" / dll).read_bytes()
        assert point.encode("utf-16-le") not in (BUILD / "release" / dll).read_bytes()
    world = make_world("release")
    api = world.api("api", ["api.after_verify:kill:1", "api.after_store:kill:1"])
    worker = world.worker("worker", [f"worker.after_{step}:kill:1" for step in ("claim", "mark", "reserve", "effect", "commit")] + [POISON])
    both = world.api("both", [f"worker.after_{step}:kill:1" for step in ("claim", "mark", "reserve", "effect", "commit")] + [POISON, "api.after_store:kill:1"], inside=True)
    sender = make_sender(world)
    for event in some(feeds, 5) + [order(feeds[0], "N-poison", sku="POISON")]:
        assert sender.deliver(event) == 202
    check(world, sent)
    assert world.reached() == []
    assert api.alive and worker.alive and both.alive


# What is told. The numbers are those of the table in docs/contract-telling.md.

def telling_world(make_world, receiver, **settings):
    """One piece of one item, three of another, and somebody who hears what is decided."""
    return make_world(receiver=receiver, stock={("north", "LAST"): 1, ("north", "FEW"): 3}, **settings)


def every_verdict(sender, feeds):
    """The last piece and one who comes too late for it, one who is offered what is there, and one of another shop."""
    for event in (order(feeds[0], "N-1", sku="LAST"), order(feeds[1], "N-2", sku="LAST"), order(feeds[0], "N-3", sku="FEW", quantity=5),
                  order(feeds[2], "N-5")):
        assert sender.deliver(event) == 202


def states(world):
    return dict(world.ask("select state, count(*) from outbox group by state"))


@pytest.mark.parametrize("inside", [False, True], ids=["apart", "inside"])
def test_telling_1_each_verdict_is_told(make_world, sent, make_sender, feeds, receiver, inside):
    world = telling_world(make_world, receiver)
    world.api(inside=inside)
    if not inside:
        world.worker()
    sender = make_sender(world)
    every_verdict(sender, feeds)
    world.settle()
    # And the answer to the offer.
    sender.deliver(order(feeds[0], "N-4", sku="FEW", quantity=3, instead_of="N-3"))
    check(world, sent)
    assert states(world) == {"told": 5}
    assert len(receiver.all()) == 5


@pytest.mark.parametrize("how", ["no", "hang", "redirect"])
def test_telling_3_a_receiver_that_does_not_take_it(make_world, sent, make_sender, feeds, receiver, how):
    """Only one feed's receiver is like that. The others hear theirs while it is still tried."""
    receiver.answers["north-web"] = how
    world = telling_world(make_world, receiver, PLATFORM_TELL_FIRST_DELAY_MS="200")
    world.api()
    world.worker()
    sender = make_sender(world)
    for number in range(6):
        sender.deliver(order(feeds[0], f"N-slow-{number}"))
    wait_until("the receiver was asked", lambda: any(one.feed == "north-web" for one in receiver.all()))
    for number in range(6):
        sender.deliver(order(feeds[2], f"N-{number}"))
    wait_until("the other feed has heard all of its own", lambda: sum(one.feed == "south-web" for one in receiver.all()) == 6, 3)
    assert world.one("select count(*) from outbox where feed = 'north-web' and state = 'told'") == 0
    receiver.answers["north-web"] = "yes"
    check(world, sent)
    assert states(world) == {"told": 12}
    assert not [one for one in receiver.all() if one.feed == "elsewhere"]


def test_telling_4_an_answer_without_end_is_not_read(make_world, sent, make_sender, feeds, receiver):
    receiver.answers["north-web"] = "endless"
    world = telling_world(make_world, receiver)
    world.api()
    world.worker()
    sender = make_sender(world)
    for number in range(5):
        sender.deliver(order(feeds[0], f"N-{number}"))
    wait_until("all are told", lambda: states(world) == {"told": 5}, 4)
    check(world, sent)


@pytest.mark.parametrize("point", ["teller.after_take", "teller.after_send", "teller.after_mark"])
def test_telling_10_the_sender_is_killed(make_world, sent, make_sender, feeds, receiver, point):
    world = telling_world(make_world, receiver)
    world.api()
    doomed = world.worker("doomed", [f"{point}:kill:2"])
    every_verdict(make_sender(world), feeds)
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    world.worker("next")
    check(world, sent)
    assert states(world) == {"told": 4}


def test_telling_10_a_sender_stops_for_longer_than_it_may(make_world, sent, make_sender, feeds, receiver):
    world = telling_world(make_world, receiver)
    world.api()
    slow = world.worker("slow", ["teller.after_send:stop:1"])
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-1"))
    world.wait_for_stop("teller.after_send")
    world.worker("fast")
    world.settle()
    slow.go_on()
    wait_until("the slow one notices that it was no longer its own", lambda: b"was no longer ours" in slow.log.read_bytes())
    check(world, sent)
    # Heard twice, which is allowed, and both times the same.
    assert len(receiver.all()) == 2 and len({(one.id, one.body) for one in receiver.all()}) == 1


def test_telling_5_a_receiver_that_is_never_there(make_world, sent, make_sender, feeds, receiver):
    receiver.answers["north-web"] = "no"
    world = telling_world(make_world, receiver, PLATFORM_TELL_ATTEMPTS="3")
    world.api()
    world.worker()
    sender = make_sender(world)
    sender.deliver(order(feeds[0], "N-1"))
    sender.deliver(order(feeds[2], "N-2"))
    check(world, sent)
    assert states(world) == {"aside": 1, "told": 1}
    assert world.ask("select attempts, reason from outbox where state = 'aside'") == [(3, "answered 500")]
    assert sum(one.feed == "north-web" for one in receiver.all()) == 3


@pytest.mark.parametrize("point", ["worker.after_effect", "worker.after_tell", "worker.after_commit"])
def test_telling_6_the_worker_is_killed(make_world, sent, make_sender, feeds, receiver, point):
    world = telling_world(make_world, receiver)
    world.api()
    doomed = world.worker("doomed", [f"{point}:kill:2"])
    sender = make_sender(world)
    every_verdict(sender, feeds)
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    world.worker("next")
    check(world, sent)
    assert states(world) == {"told": 4}


def test_telling_12_a_feed_without_a_receiver(make_world, sent, make_sender, feeds, receiver):
    """It is not set aside at once: another copy, with another file, could send it. After the time of all tries it is."""
    del receiver.secrets["south-web"]
    world = telling_world(make_world, receiver, PLATFORM_TELL_ATTEMPTS="2", PLATFORM_TELL_LOOK_MS="200")
    world.api()
    world.worker()
    every_verdict(make_sender(world), feeds)
    check(world, sent)
    assert states(world) == {"told": 3, "aside": 1}
    assert world.ask("select feed, attempts, reason from outbox where state = 'aside'") == [("south-web", 0, "no receiver is named for this feed")]
    wait_until("it is counted", lambda: any(b"south-web: 1 tellings are set aside" in text for text in world.logs().values()))


def test_telling_14_the_table_is_missing(make_world, sent, make_sender, feeds, receiver):
    world = telling_world(make_world, receiver)
    world.ask("alter table outbox rename to kept")
    world.api()
    worker = world.worker()
    every_verdict(make_sender(world), feeds)
    wait_until("the worker says why it takes nothing", lambda: b"tellings cannot be written (42P01)" in worker.log.read_bytes())
    time.sleep(1)
    assert worker.alive
    assert world.ask("select state, attempts from inbox group by state, attempts") == [("waiting", 0)]
    world.ask("alter table kept rename to outbox")
    check(world, sent)
    assert states(world) == {"told": 4}


def test_telling_16_killed_between_setting_aside_and_saying_so(make_world, sent, make_sender, feeds, receiver):
    receiver.answers["north-web"] = "no"
    world = telling_world(make_world, receiver, PLATFORM_TELL_ATTEMPTS="1")
    world.api()
    doomed = world.worker("doomed", ["teller.after_again:kill:1"])
    make_sender(world).deliver(order(feeds[0], "N-1"))
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, "teller.after_again", "kill")]
    assert states(world) == {"aside": 1}
    world.worker("next")
    # The line for it was never written. The count at the start says it.
    wait_until("the next one counts it", lambda: any(b"north-web: 1 tellings are set aside" in text for text in world.logs().values()))
    check(world, sent)


def test_telling_15_the_database_is_killed_while_a_receiver_says_no(make_world, sent, make_sender, feeds, receiver):
    receiver.answers["north-web"] = "no"
    world = telling_world(make_world, receiver)
    world.api()
    world.worker()
    every_verdict(make_sender(world), feeds)
    wait_until("the receiver was asked", lambda: any(one.feed == "north-web" for one in receiver.all()))
    world.postgres.kill()
    receiver.answers["north-web"] = "yes"
    time.sleep(1)
    world.postgres.start_again()
    check(world, sent)
    assert states(world) == {"told": 4}


# GitHub's deliveries, for the page "live". GitHub signs only the body, so these are the attacks that are left: a delivery that
# comes again, a recorded body under a new id, a forged one, and many at once.

def runs(world):
    return {run: (attempt, status, conclusion, updated, seen) for run, attempt, status, conclusion, updated, seen in world.ask(
        "select run_id, attempt, status, conclusion, to_char(updated_at at time zone 'UTC', 'HH24:MI:SS'), seen from runs where repository = 'oplf-svg/cloud-labs'")}


def github_world(make_world, **settings):
    hub, shop = github_feed(), Feed("north-web", "north")
    world = make_world(with_feeds=[shop, hub], **settings)
    return world, hub, shop


def deliver(courier, hub, body, id=None, secret=None):
    """Until the API answers, as GitHub would not: it tries once, and a person sends again. Returns the answer and the id."""
    id = id or str(uuid.uuid4())
    for _ in range(100):
        status, _ = courier.post(f"/hooks/{hub.name}", github_signed(secret or hub.secret, id, body), body)
        if status not in (None, 503):
            return status, id
        time.sleep(0.1)
    raise AssertionError("never answered")


def life_of_runs(numbers):
    """Each run starts, goes on and ends; the bodies in the order GitHub sends them."""
    return [(run, run_body(run, status=status, conclusion=conclusion, updated=f"2026-12-01T02:{20 + step:02}:00Z"))
            for run in numbers for step, (status, conclusion) in enumerate([("requested", None), ("in_progress", None), ("completed", "success" if run % 3 else "failure")])]


def test_github_1_again_recorded_and_forged(make_world):
    world, hub, shop = github_world(make_world)
    world.api()
    world.worker()
    courier = Courier(world.ports, 1)
    life = life_of_runs(range(1, 9))
    seen = collections.Counter()
    # Half of the runs come in the order of their states, the other half the other way round.
    for run, body in [one for one in life if one[0] <= 4] + [one for one in reversed(life) if one[0] > 4]:
        status, id = deliver(courier, hub, body)
        assert status == 202
        seen[run] += 1
        # GitHub's own "Redeliver": the same id, already here.
        assert deliver(courier, hub, body, id)[0] == 200
    # Every body recorded on the way, sent again under new ids: already here, whatever its id.
    for run, body in life:
        assert deliver(courier, hub, body)[0] == 200
    # Forged: another secret, the secret of the shop of this world, a changed body.
    late = run_body(1, status="completed", conclusion="failure", updated="2026-12-01T09:00:00Z")
    for secret in (b"x" * 64, shop.secret):
        assert deliver(courier, hub, late, secret=secret)[0] == 401
    # The shop signs GitHub's way with its own secret, to its own feed: that way has no time to check, and is not open to it.
    status, _ = courier.post(f"/hooks/{shop.name}", github_signed(shop.secret, str(uuid.uuid4()), late), late)
    assert status == 400
    status, _ = courier.post(f"/hooks/{hub.name}", github_signed(hub.secret, str(uuid.uuid4()), life[0][1]), life[-1][1])
    assert status == 401
    world.settle()
    assert world.ask("select count(*), count(*) filter (where state = 'done') from inbox") == [(len(life), len(life))]
    assert runs(world) == {run: (1, "completed", "success" if run % 3 else "failure", "02:22:00", seen[run]) for run in range(1, 9)}


@pytest.mark.parametrize("point", ["worker.after_mark", "worker.after_effect", "worker.after_commit"])
def test_github_2_the_worker_is_killed(make_world, point):
    world, hub, shop = github_world(make_world)
    world.api()
    doomed = world.worker("doomed", [f"{point}:kill:3"])
    courier = Courier(world.ports, 2)
    life = life_of_runs(range(1, 5))
    for _, body in life:
        assert deliver(courier, hub, body)[0] == 202
    assert doomed.wait() == -9
    assert world.reached() == [(doomed.pid, point, "kill")]
    world.worker("next")
    world.settle()
    # Each delivery counted once, also the one that was worked on when the worker died.
    assert runs(world) == {run: (1, "completed", "success" if run % 3 else "failure", "02:22:00", 3) for run in range(1, 5)}


@pytest.mark.parametrize("inside", [False, True], ids=["apart", "inside"])
def test_github_3_a_flood(make_world, inside):
    world, hub, _ = github_world(make_world, PLATFORM_LIVE_REPOSITORY="oplf-svg/cloud-labs", PLATFORM_LIVE_ORIGINS="https://site.example")
    api = world.api(inside=inside)
    if not inside:
        world.worker()
    port = world.ports[0]
    over = threading.Event()
    refused = collections.Counter()

    def forger(number):
        courier = Courier([port], 100 + number)
        body = run_body(1, status="completed", conclusion="failure", updated="2026-12-01T09:00:00Z")
        while not over.is_set():
            # A wrong signature, headers that GitHub would never send, and a body that is too large.
            for kind, headers, sent in (("forged", github_signed(b"y" * 64, str(uuid.uuid4()), body), body), ("malformed", {"x-github-delivery": "1", "x-hub-signature-256": "sha256=0"}, body),
                                        ("large", github_signed(hub.secret, str(uuid.uuid4()), body), b"z" * (256 * 1024 + 1))):
                status, _ = courier.post(f"/hooks/{hub.name}", headers, sent)
                refused[kind, status] += 1

    def reader():
        while not over.is_set():
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/live.json", timeout=10) as answer:
                refused["live", answer.status] += 1
                runs = json.loads(answer.read())["runs"]
                # Only real runs, and nothing of what the forgers sent.
                assert all(run["run"] in range(1, 6) and run["updated_at"] != "2026-12-01T09:00:00Z" for run in runs), runs

    with concurrent.futures.ThreadPoolExecutor(24) as pool:
        attackers = [pool.submit(forger, number) for number in range(16)] + [pool.submit(reader) for _ in range(8)]
        courier = Courier([port], 3)
        life = life_of_runs(range(1, 6))
        for _, body in life:
            assert deliver(courier, hub, body)[0] == 202
        time.sleep(5)
        over.set()
        for attacker in attackers:
            attacker.result()
    # Every forged request was refused, none of them got as far as the database, and the real ones are all there.
    # Each kind got its own answer. No answer at all is allowed only for a body that is too large, which may be cut off unread; and
    # because its answer says that the connection ends, the next request goes on a new one and is answered too.
    assert {kind for kind in refused if kind[0] != "live"} == {("forged", 401), ("malformed", 400)} | {("large", status) for status in (413, None) if ("large", status) in refused}, refused
    assert refused["forged", 401] > 1000 and refused["live", 200] > 100, refused
    assert api.alive
    world.settle()
    assert world.ask("select count(*) from inbox") == [(len(life),)]
    assert world.ask("select count(*) from conflicts") == [(0,)]
    assert runs(world) == {run: (1, "completed", "success" if run % 3 else "failure", "02:22:00", 3) for run in range(1, 6)}

