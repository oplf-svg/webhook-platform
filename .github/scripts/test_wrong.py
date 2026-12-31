"""How crash/wrong.py shares the planted mistakes among the jobs, and which tests it runs for one: tried without containers.

    python3 test_wrong.py

It needs Python only. The containers, the build and the tests are stand-ins, so it takes seconds.
"""

import collections
import contextlib
import dataclasses
import io
import os
import pathlib
import re
import shutil
import sys
import tempfile
import types
import unittest
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[2]


class Loaded(unittest.TestCase):
    """wrong.py and parts.py, loaded here and not above: test_red.py also runs this file where nothing else of the repository is."""

    @classmethod
    def setUpClass(cls):
        global parts, wrong, EVERY, NAMES
        sys.path.insert(0, str(ROOT / "crash"))
        # wrong.py takes the containers from world.py, which needs packages. Nothing here starts one.
        sys.modules["world"] = types.SimpleNamespace(ROOT=ROOT, DynamoLocal=None, FirestoreEmulator=None, Postgres=None)
        import parts
        import wrong

        EVERY = wrong.chosen([])
        NAMES = [one.name for one in EVERY]


def passed(total):
    return 0, f"=== TEST EXECUTION SUMMARY ===\n   Platform.Tests  Total: {total}, Errors: 0, Failed: 0, Skipped: 0\n"


def red(where="InboxTests", why="Assert.Equal() Failure", errors=0):
    return 1, f"    Platform.Tests.{where}.One_thing [FAIL]\n      {why}\n      Stack Trace:\n   Platform.Tests  Total: 44, Errors: {errors}, Failed: 1, Skipped: 0\n"


class Shares(Loaded):
    def test_every_mistake_is_in_exactly_one_part(self):
        for of in range(1, 13):
            with self.subTest(of=of):
                shares = [wrong.chosen([f"{number}/{of}"]) for number in range(1, of + 1)]
                self.assertEqual(collections.Counter(one.name for share in shares for one in share), collections.Counter(NAMES))

    def test_the_parts_are_about_as_long_as_each_other(self):
        hints, times = parts.hints(), parts.times()
        seconds = [sum(parts.seconds(one, hints, times) for one in wrong.chosen([f"{number}/6"])) for number in range(1, 7)]
        self.assertLess(max(seconds) - min(seconds), 80)

    def test_a_part_that_is_not_there(self):
        for word in ("0/6", "7/6", "1/0"):
            with self.subTest(word), self.assertRaises(SystemExit):
                wrong.chosen([word])

    def test_a_list_that_is_not_shared_as_it_should_be(self):
        first, second, *rest = EVERY
        parts.check(EVERY, [[first, *rest], [second]])
        for what, everything, shares in (
            ("one is in no part", EVERY, [[first, *rest]]),
            ("one is in two parts", EVERY, [EVERY, [second]]),
            ("two have one name", [*EVERY, first], [[*EVERY, first]]),
            ("nothing has to notice one", [dataclasses.replace(first, noticed_by=())], None),
            ("a group that there is not", [dataclasses.replace(first, noticed_by=("quik",))], None),
        ):
            with self.subTest(what), self.assertRaises(SystemExit):
                parts.check(everything, shares if shares is not None else [everything])


class Hints(Loaded):
    def test_the_file_can_be_read(self):
        self.assertGreater(len(parts.hints()), 200)
        self.assertGreater(len(parts.times()), 20)
        for name, *words in parts.lines():
            self.assertTrue(words and all(re.fullmatch(r"\w+Tests|\d+s", one) for one in words), name)


class Narrow(Loaded):
    """The classes that are named are only a way to see it sooner. Only the whole suite may say that nothing noticed it."""

    def ask(self, *answers, classes=("InboxTests",), sql=None):
        copy = wrong.Copy.__new__(wrong.Copy)
        copy.dynamo = copy.firestore = types.SimpleNamespace(address="nowhere")
        copy.asked, left = [], list(answers)

        def run(words, where=".", **more):
            copy.asked.append([word for word in words if word.startswith("Platform.Tests.")])
            return left.pop(0)

        copy.run = run
        postgres = types.SimpleNamespace(password="x", dotnet=lambda *words: "there")
        return copy.test("quick", postgres, sql=sql, classes=classes), copy.asked

    def test_the_named_classes_see_it(self):
        noticed, asked = self.ask(red())
        self.assertIn("InboxTests: One thing", noticed)
        self.assertEqual(asked, [["Platform.Tests.InboxTests"]])

    def test_the_named_classes_see_nothing(self):
        noticed, asked = self.ask(passed(44), red("ApiTests"))
        self.assertIn("ApiTests", noticed)
        self.assertEqual(asked, [["Platform.Tests.InboxTests"], []])
        self.assertIsNone(self.ask(passed(44), passed(692))[0])

    def test_a_class_that_is_gone(self):
        noticed, asked = self.ask(passed(0), red("ApiTests"), classes=("GoneTests",))
        self.assertIn("ApiTests", noticed)
        self.assertEqual(len(asked), 2)

    def test_no_test_at_all_is_not_a_pass(self):
        with self.assertRaises(ValueError):
            self.ask(passed(0), passed(0))

    def test_a_narrow_run_that_did_not_run_as_it_should(self):
        both = red()[1] + red("ApiTests", "System.TimeoutException : The operation has timed out.")[1]
        for what, answer in (
            ("no database", (1, red()[1] + "      threw in InitializeAsync\n")),
            ("it broke", (134, "Unhandled exception")),
            ("it broke after a test had failed", (134, red()[1])),
            ("an error outside the tests", red(errors=1)),
            ("no assertion failed", red(why="System.NullReferenceException : Object reference not set")),
            ("not only assertions failed", (1, both)),
        ):
            with self.subTest(what):
                self.assertEqual(len(self.ask(answer, red())[1]), 2)

    def test_sql_that_does_not_run_in_a_named_class(self):
        broken = (1, red()[1] + "42601: syntax error\n")
        # The whole suite decides, as it did before: here it sees the same and says "not valid".
        with self.assertRaises(ValueError):
            self.ask(broken, broken, sql=ROOT / "db")
        self.assertIn("ApiTests", self.ask(broken, red("ApiTests"), sql=ROOT / "db")[0])

    def test_no_class_is_named(self):
        self.assertEqual(self.ask(red(), classes=())[1], [[]])

    def test_sql_that_does_not_run(self):
        with self.assertRaises(ValueError):
            self.ask((1, red()[1] + "42601: syntax error\n"), sql=ROOT / "db", classes=())


class Unchanged(Loaded):
    def test_what_has_to_pass_first(self):
        share, hints = wrong.chosen(["1/6"]), parts.hints()
        runs = parts.unchanged(share, hints)
        self.assertIn(("quick", "", ()), runs)
        used = {one for planted in share if "quick" in planted.noticed_by for one in hints.get(planted.name, ())}
        self.assertEqual({run[2][0] for run in runs if run[2]}, used)
        steps = [run[1] for run in runs if run[0] == "steps"]
        self.assertEqual(steps, [" or ".join(sorted({f"({one.steps})" for one in share if "steps" in one.noticed_by}))])
        self.assertIn(("storm", "", ()), runs)

    def test_all_the_steps_when_one_names_none(self):
        one = dataclasses.replace(EVERY[0], noticed_by=("steps",), steps="")
        other = dataclasses.replace(EVERY[1], noticed_by=("steps",), steps="test_1")
        self.assertEqual(parts.unchanged([one, other], {}), [("steps", "", ())])


class WholeRun(Loaded):
    """All six parts as the jobs start them, with stand-ins for what needs containers and a build."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.tree = pathlib.Path(folder.name)
        for name in ("src", "db"):
            shutil.copytree(ROOT / name, self.tree / name, ignore=shutil.ignore_patterns("bin", "obj"))
        for name in {one.file for one in EVERY}:
            (self.tree / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / name, self.tree / name)

    def run_part(self, part, sees=True, alone=(0, "Total: 44", [])):
        tree = self.tree
        originals = {one.file: (ROOT / one.file).read_text(encoding="utf-8") for one in EVERY}

        class Copy:
            def __init__(self, folder, python, dynamo, firestore):
                self.folder, self.last = tree, ""

            def build(self, *what):
                pass

            def quick(self, postgres, sql, classes=()):
                return alone

            narrow = wrong.Copy.narrow
            said_by = staticmethod(wrong.Copy.said_by)

            def test(self, group, postgres, steps="", sql=None, classes=()):
                planted = sql or any((tree / name).read_text(encoding="utf-8") != text for name, text in originals.items())
                return "seen" if planted and sees else None

        stand_in = lambda: types.SimpleNamespace(start=lambda: None, remove=lambda: None)  # noqa: E731
        out = io.StringIO()
        with mock.patch.multiple(wrong, Copy=Copy, Postgres=stand_in, DynamoLocal=stand_in, FirestoreEmulator=stand_in), mock.patch.dict(os.environ, {}, clear=True), contextlib.redirect_stdout(out):
            code = wrong.main([part])
        return code, out.getvalue()

    def test_every_mistake_is_tried_exactly_once(self):
        tried, lists = [], set()
        for number in range(1, 7):
            code, said = self.run_part(f"{number}/6")
            self.assertEqual(code, 0, said[-3000:])
            tried += re.findall(r"^([a-z0-9_]+\.[a-z0-9_]+): seen", said, re.MULTILINE)
            lists.add(re.search(rf"^Part {number}/6: \d+ of (\d+) mistakes\. The list: (\w+)\.$", said, re.MULTILINE).groups())
        self.assertEqual(collections.Counter(tried), collections.Counter(NAMES))
        self.assertEqual(len(lists), 1)

    def test_a_class_that_does_not_pass_alone(self):
        one = [("InboxTests", "One_thing", "      Assert.Equal() Failure\n")]
        for what, answer in (("a test fails", (1, "", one)), ("no database", (1, "threw in InitializeAsync", one)), ("it broke", (134, "Unhandled exception", []))):
            with self.subTest(what), self.assertRaisesRegex(SystemExit, "unchanged copy already fails"):
                self.run_part("1/6", alone=answer)

    def test_a_class_that_is_gone(self):
        self.assertEqual(self.run_part("1/6", alone=(0, "Total: 0", []))[0], 0)

    def test_a_mistake_of_the_part_that_is_passed_over(self):
        # As if the loop left one out.
        with mock.patch.object(wrong, "sorted", lambda *words, **more: sorted(*words, **more)[1:] if "key" in more else sorted(*words, **more), create=True):
            code, said = self.run_part("1/6")
        self.assertEqual(code, 1)
        self.assertIn(": it was not tried", said)

    def test_a_mistake_that_is_in_no_part(self):
        right = parts.share
        with mock.patch.object(parts, "share", lambda *words: [right(*words)[0][1:], *right(*words)[1:]]), self.assertRaisesRegex(SystemExit, "0 times in the parts"):
            self.run_part("2/6")

    def test_one_that_is_not_noticed(self):
        self.assertEqual(self.run_part("1/6", sees=False)[0], 1)


if __name__ == "__main__":
    unittest.main()
