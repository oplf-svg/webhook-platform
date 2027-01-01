"""The recording of the storm: it has to add up to what is counted at the end, and say so when it does not. It needs no database."""

import collections
import copy
import os
import random
import time

import psycopg

import test_storm
from feed import Sent
from world import Waker


class World:
    """As much of a world as the recorder looks at. Its database can be away."""

    def __init__(self, folder):
        self.faults, self.database, self.postgres = folder, "nothing", self
        self.orders = self.aside = 0
        self.away = False

    def connect(self, _):
        if self.away:
            raise psycopg.OperationalError("it was killed")
        return self

    def __enter__(self):
        return self

    def __exit__(self, *_):
        pass

    def execute(self, _):
        return self

    def fetchone(self):
        return self.orders, self.aside

    def ask(self, _):
        return [self.fetchone()]


def record(folder):
    """Three seconds of a storm that is made up, and how often everything happened in it."""
    sent, world, dice = Sent(), World(folder), random.Random(1)
    start = time.monotonic()
    recorder = test_storm.Recorder(world, sent, start)
    recorder.start()
    while (now := time.monotonic() - start) < 3:
        world.away = 1.0 < now < 2.0
        with sent.lock:
            sent.tries["a-feed", f"e{dice.randrange(400)}"] += 1
            sent.answers[dice.choice([202, 200, None, 503])] += 1
            sent.forged["a made-up secret", 401] += dice.random() < 0.3
        if not world.away:
            world.orders += 1
            world.aside += dice.random() < 0.1
        time.sleep(0.004)
    recorder.finish()
    counted = {
        "Real events": len(sent.tries), "Times they were sent": sum(sent.tries.values()), "Forged or malformed requests": sum(sent.forged.values()),
        "Requests that got no answer, because something had just been killed": sent.answers[None] + sent.answers[503], "Orders made": world.orders,
        "Events set aside for a person, each with its reason": world.aside, "A process killed at any other moment": 2, "Connections to the database that were cut": 7, "The database killed": 1,
    } | dict.fromkeys(test_storm.WORDS.values(), 1)
    marks = [{"what": "a process is killed at any moment"}, {"what": "a process is killed at any moment"}, {"what": "connections are cut", "times": 3}, {"what": "connections are cut", "times": 4}, {"what": "the database is killed"}]
    return counted, marks + [{"what": words} for words in test_storm.WORDS.values()], recorder.rows


def test_it_adds_up_and_notices_what_does_not(tmp_path):
    counted, marks, rows = record(tmp_path)
    add_up = test_storm.does_not_add_up
    assert add_up(counted, marks, rows) == []
    assert 11 <= len(rows) <= 14
    assert all(tuple(row) == test_storm.Recorder.COLUMNS and min(row.values()) >= 0 for row in rows)
    # While the database was away, nothing was done, and the rest went on.
    assert [row["done"] for row in rows[5:7]] == [0, 0] and all(row["again"] for row in rows[5:7])
    for column in test_storm.Recorder.COLUMNS:
        wrong = copy.deepcopy(rows)
        wrong[3][column] += 1
        assert add_up(counted, marks, wrong), column
    assert add_up(counted, marks, rows[:-2])
    for number in range(len(marks)):
        assert add_up(counted, marks[:number] + marks[number + 1:], rows), marks[number]
    for what in counted:
        assert add_up(counted | {what: counted[what] + 1}, marks, rows), what


def test_when_a_fault_happened(tmp_path):
    world = World(tmp_path)
    waker = Waker(world, 1)

    def write(pid, text, at):
        (tmp_path / str(pid)).write_text(text, encoding="utf-8")
        os.utime(tmp_path / str(pid), (at, at))

    write(100, "worker.after_mark kill\n", 1000.25)
    # This one was stopped first, and died of another fault later.
    waker.seen_at[200, "worker.after_claim stop"] = 1001.5
    write(200, "worker.after_claim stop\nworker.after_commit kill\n", 1009.0)
    write(300, "api.after_store kill\nhalf a li", 1002.0)
    assert waker.when() == [("worker.after_mark", "kill", 1000.25), ("worker.after_claim", "stop", 1001.5), ("api.after_store", "kill", 1002.0), ("worker.after_commit", "kill", 1009.0)]


def test_a_cut_of_nothing_is_no_mark():
    marks, chaos = [], object.__new__(test_storm.Chaos)
    chaos.done, chaos.marks = collections.Counter(), lambda *mark: marks.append(mark)
    chaos.note("database", "connections are cut", times=0)
    chaos.note("database", "connections are cut", times=3)
    chaos.note("worker", "a process is killed at any moment", "killed at any moment")
    assert marks == [("database", "connections are cut", 3), ("worker", "a process is killed at any moment", 1)]
    assert chaos.done == {"connections are cut": 3, "killed at any moment": 1}
