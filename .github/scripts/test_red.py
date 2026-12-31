"""What decides whether something is red, tried itself: the scripts that a workflow starts, the workflows, and the required check.

A script is run in a copy, with stand-ins for all that it calls. First every call succeeds, and the script has to be green. Then
one call at a time fails, and it has to be red; what starts tests fails also with the other numbers that tests end with. Nothing
that a script starts may be given a setting that is not on a short list. The text of the required check is run with each result
that a job can have.

    python3 test_red.py          all of it, and then mistakes are put into the copy, and each of them has to be noticed
    python3 test_red.py Red      without the mistakes. wrong.sh does that: an error that is lost in one job is seen in the other

It needs bash, jq and ruby (for YAML), and writes only to a folder that is thrown away.
"""

import contextlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPTS, FLOWS = ".github/scripts", ".github/workflows"

# Says in a file that it was called, and does what the next calls need. Then it fails, if this is the call that has to fail: with
# everything there, so that no other command can notice it by what is missing.
STAND_IN = r"""#!/bin/bash
words="${0##*/} $*"
printf '%s\n' "${words//$'\n'/ }" >> "$CALLS"
# Which settings it was given, by their names only.
printf '%s\t%s\n' "${words//$'\n'/ }" "$(compgen -e | tr '\n' ' ')" >> "$CALLS.env"
PATH=/usr/bin:/bin
case "$words" in
  "python3 -m venv "*) mkdir -p "$3/bin" && cp "$0" "$3/bin/python" ;;
  "python3 -c "*) echo 5000 ;;
  "openssl rand "*) echo secret ;;
  "git status "*) printf '%s' "$CHANGED" ;;
  "git rev-parse "*) echo c0ffee ;;
  "docker run --rm "*) echo '{}' ;;
  cp*|mkdir*|chmod*|sed*) "${0##*/}" "$@" || exit 1 ;;
esac
case "$words" in $FAIL) exit "${CODE:-1}" ;; esac
exit 0
"""
TOOLS = ("bash", "python3", "dotnet", "docker", "git", "openssl", "sleep", "cp", "mkdir", "chmod", "sed")

# Each script, how it is started, and what it has to call on GitHub, in this order. More words may follow a call, but not where
# the last sign is a dollar.
PYTEST, PUBLISH = "python -m pytest -p no:cacheprovider", "dotnet publish src/Platform.{} --configuration Release --verbosity quiet --artifacts-path build/{}"
CALLS = {
    "tests.sh": ([], [
        "python3 .github/scripts/test_texts.py$", "python3 .github/scripts/test_wrong.py$", "python3 .github/scripts/test_red.py$", "bash .github/scripts/prepare.sh$",
        *(PUBLISH.format(part, kind) for part in ("Api", "Worker", "Lambda", "Google", "HealerAws") for kind in "rf"), "git status --porcelain -- *packages.lock.json$", "bash .github/scripts/quick.sh$",
        f"{PYTEST} -v test_steps.py$", f"{PYTEST} -s test_storm.py$", "bash .github/scripts/image_try.sh$",
    ]),
    "prepare.sh": ([], ["python3 -m venv build/venv$", "python -m pip install"]),
    "quick.sh": ([], ["openssl rand", "python3 -c", "docker run --detach", "docker run --detach", "docker run --detach", "docker exec", "dotnet test --project tests/Platform.Tests --configuration Release$", "docker rm"]),
    "wrong.sh": (["2/6"], ["python3 .github/scripts/test_red.py Red$", "bash .github/scripts/prepare.sh$", "python wrong.py 2/6$"]),
    "image_try.sh": ([], [
        "python3 .github/scripts/test_image_look.py$", "python3 .github/scripts/test_image_workflow.py$", "bash .github/scripts/image.sh webhook-platform:new", "python3 .github/scripts/image_test.py webhook-platform:new$",
        "docker save --output build/image.tar webhook-platform:new$", "python3 .github/scripts/image_look.py build/image.tar", "bash .github/scripts/image_list.sh build/image.tar",
    ]),
    "image.sh": (["webhook-platform:new", "c0ffee"], ["docker build"]),
    "image_list.sh": (["build/image.tar", "build/contents.spdx.json", "c0ffee"], ["docker run --rm", "python3 .github/scripts/image_look.py build/image.tar --contents build/contents.spdx.json$"]),
}
# Asks again until the database answers, and cleans up after everything was said.
MAY_FAIL = ("sleep", "docker rm")
# What starts tests ends with other numbers too when it fails: pytest with 5 when it found no test, the test platform of dotnet with
# 2 for a test that failed and 8 when no test ran. A script that lets one of them through is green although nothing was tested.
RUNNERS, CODES = ("python -m pytest", "dotnet test", "python wrong.py", "python3 .github/scripts/test_", "python3 .github/scripts/image_test.py"), (2, 5, 8)
# The only settings that a script may give to what it starts. Any other one could change what a test does, or whether it fails:
# PYTEST_ADDOPTS=--co only collects the tests, TESTINGPLATFORM_EXITCODE_IGNORE=2 lets failed tests through, STORM_EVENTS=1 is
# a storm of one event.
SETTINGS = {"quick.sh": {"PLATFORM_TEST_DATABASE", "PLATFORM_TEST_DYNAMODB", "PLATFORM_TEST_FIRESTORE"}, "image.sh": {"DOCKER_BUILDKIT"}}


class Copy:
    """A copy of the scripts, in which every program is a stand-in."""

    def __init__(self, folder):
        self.folder, self.tools, self.calls = folder / "repo", folder / "tools", folder / "calls"
        shutil.copytree(ROOT / SCRIPTS, self.folder / SCRIPTS, ignore=shutil.ignore_patterns("__pycache__"))
        for name in ("crash", "certificates", "licenses"):
            (self.folder / name).mkdir()
        for name in ("certificates/a.pem", "licenses/a.txt", "LICENSE"):
            (self.folder / name).touch()
        for name in ("NOTICE", ".github/postgres-image", ".github/dynamodb-image", ".github/firestore-image"):
            shutil.copyfile(ROOT / name, self.folder / name)
        self.tools.mkdir()
        for name in TOOLS:
            self.stand_in(self.tools / name)
        # What the shell gives everything by itself, found out once, with a change of folder as in the scripts.
        (self.folder / "own.sh").write_text("cd .\nsleep 0\n", encoding="utf-8")
        self.calls.write_text("", encoding="utf-8")
        pathlib.Path(f"{self.calls}.env").write_text("", encoding="utf-8")
        subprocess.run(["/bin/bash", "own.sh"], cwd=self.folder, env=self.environment(), check=True, timeout=60)
        (self.folder / "own.sh").unlink()
        self.own = set().union(*(names for _, names in self.given()))

    def stand_in(self, path):
        path.write_text(STAND_IN, encoding="utf-8")
        path.chmod(0o755)

    def run(self, script, fail="", **more):
        """Runs one script. Returns whether it was green, what it called, and what it said."""
        shutil.rmtree(self.folder / "build", ignore_errors=True)
        for part, name in (("api", "Api"), ("worker", "Worker"), ("lambda", "Lambda"), ("google", "Google"), ("healer", "HealerAws")):
            (self.folder / f"build/release/{part}").mkdir(parents=True)
            (self.folder / f"build/release/{part}/Platform.{name}.dll").touch()
        if script != "prepare.sh":
            (self.folder / "build/venv/bin").mkdir(parents=True)
            self.stand_in(self.folder / "build/venv/bin/python")
        self.calls.write_text("", encoding="utf-8")
        pathlib.Path(f"{self.calls}.env").write_text("", encoding="utf-8")
        done = subprocess.run(["/bin/bash", f"{SCRIPTS}/{script}", *CALLS[script][0]], cwd=self.folder, env=self.environment(fail, **more), stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
        return done.returncode == 0, self.calls.read_text(encoding="utf-8").splitlines(), done.stdout

    def environment(self, fail="", **more):
        return {"PATH": f"{self.tools}:/usr/bin:/bin", "HOME": str(self.folder), "CI": "true", "GITHUB_SHA": "c0ffee", "CALLS": str(self.calls), "FAIL": fail, "CHANGED": "", "CODE": "1"} | more

    def given(self):
        """Each call of the last run, with the names of the settings that it was given."""
        lines = pathlib.Path(f"{self.calls}.env").read_text(encoding="utf-8").splitlines()
        return [(call, set(names.split())) for call, names in (line.split("\t", 1) for line in lines)]

    @contextlib.contextmanager
    def changed(self, script, change):
        """With a mistake in one script, until the end of the block."""
        path = self.folder / SCRIPTS / script
        right = path.read_text(encoding="utf-8")
        wrong = change(right)
        if wrong == right:
            raise AssertionError(f"{script}: there is nothing to change")
        path.write_text(wrong, encoding="utf-8")
        try:
            yield
        finally:
            path.write_text(right, encoding="utf-8")


def pattern(call):
    """The call as a pattern for the stand-ins. What is another number in each run can be any number."""
    return re.sub(r"\d{4,}", "*", re.sub(r"([][*?\\])", r"\\\1", call))


def left_out(copy, script):
    """What a script does not call, although it has to."""
    green, calls, text = copy.run(script)
    if not green:
        return [f"it is red although nothing failed:\n{text}"]
    for start in CALLS[script][1]:
        while calls and not (calls[0] == start[:-1] if start.endswith("$") else calls[0].startswith(start)):
            calls.pop(0)
        if not calls:
            return [f"it is left out, or comes too early: {start}"]
        calls.pop(0)
    return []


def silent(copy, script, start=""):
    """The calls of a script that may fail without making it red."""
    green, calls, _ = copy.run(script)
    if not green:
        return ["it is red although nothing failed"]
    found = []
    for call in dict.fromkeys(calls):
        if call.startswith(start) and not call.startswith(MAY_FAIL):
            ends = [code for code in (1, *(CODES if call.startswith(RUNNERS) else ())) if copy.run(script, pattern(call), CODE=str(code))[0]]
            found += [f"it may fail: {call}, when it ends with {', '.join(map(str, ends))}"] if ends else []
    return found


def settings(copy, script):
    """The settings that a script gives to what it starts, beyond those of the shell and of the list."""
    green, _, text = copy.run(script)
    if not green:
        return [f"it is red although nothing failed:\n{text}"]
    allowed = copy.own | SETTINGS.get(script, set())
    return [f"{call} is given {', '.join(sorted(names - allowed))}" for call, names in copy.given() if names - allowed]


def hold_problems(copy):
    """A branch that must not be merged yet holds a file HOLD, and then tests.sh is red, after everything else."""
    found, hold, secret = [], copy.folder / "HOLD", copy.folder / "secret"
    everything = len(copy.run("tests.sh")[1])
    secret.write_text("not to be seen\n", encoding="utf-8")

    def file():
        hold.write_text("until the reasons are read\nnot to be seen\n", encoding="utf-8")

    for what, make in (("a file", file), ("an empty file", hold.touch), ("a link", lambda: hold.symlink_to(secret)), ("a link to nothing", lambda: hold.symlink_to("nowhere")), ("a folder", hold.mkdir)):
        make()
        green, calls, text = copy.run("tests.sh")
        if green:
            found.append(f"{what}: it is green")
        if len(calls) != everything:
            found.append(f"{what}: not everything else was seen")
        if "Not to be merged yet" not in "".join(text.splitlines()[-1:]):
            found.append(f"{what}: nobody says so")
        if "not to be seen" in text:
            found.append(f"{what}: it says too much")
        if what == "a file" and "until the reasons are read" not in text:
            found.append(f"{what}: it does not say why")
        if what == "a folder":
            hold.rmdir()
        else:
            hold.unlink()
    if not copy.run("tests.sh")[0]:
        found.append("without it, it is red")
    # Also on a Mac, where no image is made.
    hold.touch()
    if copy.run("tests.sh", CI="")[0]:
        found.append("green where no image is made")
    hold.unlink()
    return found


PLANTED = 'class Planted(unittest.TestCase):\n    def test_planted(self):\n        self.assertEqual(1, {})\n\n\nif __name__ == "__main__":\n'


def ends_well(name, result, change=lambda same: same):
    """Whether a file of tests ends well with one more test in it, of which the result is known. Only that one is run."""
    start = 'if __name__ == "__main__":\n'
    with tempfile.TemporaryDirectory(prefix="red-") as folder:
        copy = pathlib.Path(folder, "scripts")
        shutil.copytree(ROOT / SCRIPTS, copy, ignore=shutil.ignore_patterns("__pycache__"))
        text = change((copy / name).read_text(encoding="utf-8"))
        if text.count("\n" + start) != 1:
            raise AssertionError(f"{name}: nobody knows how it is started")
        (copy / name).write_text(text.replace("\n" + start, "\n" + PLANTED.format(result)), encoding="utf-8")
        return subprocess.run(["python3", str(copy / name), "Planted"], cwd=folder, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60).returncode == 0


def load(text):
    done = subprocess.run(["ruby", "-ryaml", "-rjson", "-e", "puts JSON.dump(YAML.load(STDIN.read))"], input=text, capture_output=True, text=True)
    if done.returncode:
        raise AssertionError(done.stderr)
    data = json.loads(done.stdout)
    data["on"] = data.pop("true", data.get("on"))  # YAML 1.1 reads "on" as true
    return data


def flow_problems(name, text):
    """What could keep a workflow from being red. Empty if nothing can."""
    found = []

    def need(right, what):
        if not right:
            found.append(f"{name}: {what}")

    flow = load(text)
    need(flow.get("defaults", {"run": {"shell": "bash"}}) == {"run": {"shell": "bash"}}, "another shell")
    for key, job in flow["jobs"].items():
        need(not {"continue-on-error", "defaults"} & set(job), f"{key} may fail, or has another shell")
        need("if" not in job or (name, key, job["if"]) == ("ci.yml", "ci", "${{ always() }}"), f"{key} may be left out")
        for step in job["steps"]:
            run = step.get("run", "")
            need(not {"continue-on-error", "shell"} & set(step), f"{key}: a step may fail, or has another shell")
            need("if" not in step or (step["if"] == "${{ always() }}" and not run), f"{key}: a step may be left out")
            for line in run.splitlines():
                need("scripts/" not in line or not re.search(r"\|\||[;|&]|\bexit\b|\btrap\b", line), f"{key}: the end of a script is not the end of the step: {line}")
            need("scripts/" not in run or len(run.strip().splitlines()) == 1, f"{key}: more than a script in one step")
    if name == "ci.yml":
        need(flow["on"] == {"pull_request": {"types": ["opened", "synchronize", "reopened", "edited"]}}, "it starts at something else")
        need(sorted(flow["jobs"]) == ["blocked-terms", "ci", "same", "tests", "wrong"], "other jobs")
        runs = {key: [step["run"].strip() for step in job["steps"] if "run" in step] for key, job in flow["jobs"].items()}
        need(runs["tests"] == ["bash .github/scripts/tests.sh"], f"tests runs {runs['tests']}")
        need(runs["same"] == ['python3 again/.github/scripts/again.py >> "$GITHUB_OUTPUT"', 'python3 again/.github/scripts/image_look.py in/image.tar --same "$AGAIN"'], f"same runs {runs['same']}")
        need(flow["jobs"]["same"].get("needs") == "tests" and "env" not in flow["jobs"]["same"], "the second build does not wait for the tests")
        need(flow["jobs"]["same"].get("permissions") == {"contents": "read"}, "the second build may do more than read")
        need([step.get("env") for step in flow["jobs"]["same"]["steps"] if "run" in step] == [None, {"AGAIN": "${{ steps.again.outputs.files }}"}], "the comparison is of something else")
        need(runs["wrong"] == ['bash .github/scripts/wrong.sh "$PART"'], f"wrong runs {runs['wrong']}")
        need(runs["blocked-terms"][-1:] == ['python3 -I "$RUNNER_TEMP/blocked_terms.py"'] and len(runs["blocked-terms"]) == 3, "nobody looks for private terms")
        strategy = flow["jobs"]["wrong"].get("strategy", {}).get("matrix", {})
        parts = strategy.get("part", [])
        need(list(strategy) == ["part"] and len(parts) > 1 and parts == [f"{number}/{len(parts)}" for number in range(1, len(parts) + 1)], f"not every mistake is tried: {parts}")
        need([step.get("env") for step in flow["jobs"]["wrong"]["steps"] if "run" in step] == [{"PART": "${{ matrix.part }}"}], "not every part is asked for")
        need([flow["jobs"][key].get("needs") for key in ("tests", "wrong")] == ["blocked-terms"] * 2, "what is printed may hold a private term")
        need("env" not in flow and not any("env" in flow["jobs"][key] for key in ("tests", "wrong")), "settings for every step of the tests")
        need([step.get("env") for step in flow["jobs"]["tests"]["steps"] if "run" in step] == [None], "settings for the tests")
        check = flow["jobs"]["ci"]
        need(check.get("if") == "${{ always() }}", "the required check can be skipped, and that counts as passed")
        need(check.get("needs") == ["blocked-terms", "tests", "same", "wrong"], "the required check does not wait for all")
        need("name" not in check, "the required check has another name")
        steps = [step for step in check["steps"] if "run" in step]
        need(len(check["steps"]) == 1 == len(steps) and steps[0]["env"] == {"RESULTS": "${{ toJSON(needs) }}", "ATTEMPT": "${{ github.run_attempt }}"}, "the required check looks at something else")
        found += [f"{name}: the required check is {'green' if green else 'red'}: {what}" for what, green, right in decided(steps[0]["run"]) if green != right]
    return found


def decided(run):
    """Runs the step of the required check as GitHub does, for each way in which the other jobs can end."""
    def results(attempt="1", **ends):
        ends = {"blocked-terms": "success", "tests": "success", "same": "success", "wrong": "success"} | {key.replace("_", "-"): value for key, value in ends.items()}
        return {key: {"result": value, "outputs": {"attempt": attempt} if key == "blocked-terms" and attempt else {}} for key, value in ends.items() if value != "missing"}

    cases = [("all is well", results(), "1", True), ("all is well at the second attempt", results("2"), "2", True)]
    cases += [(f"{job} is {end}", results(**{job: end}), "1", False) for job in ("tests", "same", "wrong", "blocked_terms") for end in ("failure", "cancelled", "skipped", "", None, "missing")]
    cases += [("all have failed", results(tests="failure", same="failure", wrong="failure", blocked_terms="failure"), "1", False), ("the terms were looked for before the title was edited", results("1"), "2", False),
              ("nobody says when the terms were looked for", results(""), "1", False), ("nothing is known", {}, "1", False), ("no words", "", "1", False)]
    with tempfile.TemporaryDirectory(prefix="red-") as folder:
        script = pathlib.Path(folder, "step.sh")
        script.write_text(run, encoding="utf-8")
        for what, needs, attempt, right in cases:
            done = subprocess.run(["bash", "--noprofile", "--norc", "-e", str(script)], env={"PATH": os.environ["PATH"], "RESULTS": json.dumps(needs), "ATTEMPT": attempt}, capture_output=True)
            yield what, done.returncode == 0, right


def flows():
    return {path.name: path.read_text(encoding="utf-8") for path in sorted((ROOT / FLOWS).glob("*.yml"))}


class Case(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory(prefix="red-")
        self.addCleanup(folder.cleanup)
        self.copy = Copy(pathlib.Path(folder.name).resolve())


class Red(Case):
    """As it is."""

    def test_every_script_is_tried_here(self):
        self.assertEqual({path.name for path in (ROOT / SCRIPTS).glob("*.sh")}, set(CALLS))

    def test_every_call_counts(self):
        for script in CALLS:
            with self.subTest(script):
                self.assertEqual(left_out(self.copy, script), [])
                self.assertEqual(silent(self.copy, script), [])
                self.assertEqual(settings(self.copy, script), [])

    def test_a_list_of_packages_that_is_missing(self):
        green, calls, text = self.copy.run("tests.sh", CHANGED=" M src/packages.lock.json")
        self.assertFalse(green)
        self.assertIn("packages.lock.json is missing", text)
        self.assertNotIn("bash .github/scripts/quick.sh", calls)

    def test_both_looks_at_an_image_are_made(self):
        for bad in ("python3 .github/scripts/image_look.py*", "bash .github/scripts/image_list.sh*"):
            green, calls, _ = self.copy.run("image_try.sh", bad)
            self.assertFalse(green)
            self.assertTrue(calls[-1].startswith("bash .github/scripts/image_list.sh"), calls)

    def test_hold(self):
        self.assertEqual(hold_problems(self.copy), [])

    def test_a_test_that_fails_makes_its_file_red(self):
        started = sorted({name for script in CALLS for call in CALLS[script][1] for name in re.findall(r"^python3 \.github/scripts/(test_\w+\.py)", call)})
        self.assertEqual(started, ["test_image_look.py", "test_image_workflow.py", "test_red.py", "test_texts.py", "test_wrong.py"])
        for name in started:
            with self.subTest(name):
                self.assertTrue(ends_well(name, 1))
                self.assertFalse(ends_well(name, 2))

    def test_nothing_keeps_a_workflow_from_being_red(self):
        self.assertIn("ci.yml", flows())
        for name, text in flows().items():
            with self.subTest(name):
                self.assertEqual(flow_problems(name, text), [])


def behind(line, words):
    """A change that puts words behind a command. One that goes on in the next line gets them at its end."""
    def change(text):
        lines = text.split("\n")
        at = [number for number, one in enumerate(lines) if one.strip().startswith(line)]
        if len(at) != 1:
            raise AssertionError(f"stands there {len(at)} times: {line}")
        end = at[0]
        while lines[end].endswith("\\"):
            end += 1
        lines[end] += words
        return "\n".join(lines)
    return change


def instead(old, new):
    return lambda text: text.replace(old, new)


class Mistakes(Case):
    """One at a time, and each of them has to be noticed by what is meant for it."""

    def test_a_call_that_may_fail(self):
        # The script, the start of the line, and the start of the call that shows it, if that is another one.
        pytest, publish = "../build/venv/bin/python -m pytest -p no:cacheprovider", 'dotnet publish "$project" --configuration Release --verbosity quiet --artifacts-path'
        lines = [
            ("tests.sh", "python3 .github/scripts/test_texts.py", ""), ("tests.sh", "python3 .github/scripts/test_wrong.py", ""), ("tests.sh", "python3 .github/scripts/test_red.py", ""), ("tests.sh", "bash .github/scripts/prepare.sh", ""),
            ("tests.sh", f"{publish} build/r", "dotnet publish src/Platform.Api"), ("tests.sh", f"{publish} build/f", "dotnet publish src/Platform.Api"), ("tests.sh", 'changed="$(git status', "git status"), ("tests.sh", "bash .github/scripts/quick.sh", ""),
            ("tests.sh", f"{pytest} -v test_steps.py", "python -m pytest"), ("tests.sh", f"{pytest} -s test_storm.py", "python -m pytest"), ("tests.sh", '[ "${CI:-}" != true ] || bash .github/scripts/image_try.sh', "bash .github/scripts/image_try.sh"),
            ("prepare.sh", "[ -x build/venv/bin/python ] ||", "python3 -m venv"), ("prepare.sh", "build/venv/bin/python -m pip install", "python -m pip"), ("quick.sh", 'docker run --detach --name "$name" ', "docker run --detach"), ("quick.sh", 'docker run --detach --name "$name-dynamo"', "docker run --detach"), ("quick.sh", 'docker run --detach --name "$name-firestore"', "docker run --detach"), ("quick.sh", "PLATFORM_TEST_DATABASE=", "dotnet test"),
            ("wrong.sh", "python3 .github/scripts/test_red.py", ""), ("wrong.sh", "bash .github/scripts/prepare.sh", ""), ("wrong.sh", "../build/venv/bin/python wrong.py", "python wrong.py"),
            ("image_try.sh", "python3 .github/scripts/test_image_look.py", ""), ("image_try.sh", "python3 .github/scripts/test_image_workflow.py", ""), ("image_try.sh", "bash .github/scripts/image.sh", ""), ("image_try.sh", "python3 .github/scripts/image_test.py", ""), ("image_try.sh", "docker save", ""),
            ("image.sh", "DOCKER_BUILDKIT=1 docker build", "docker build"), ("image.sh", "chmod", ""), ("image_list.sh", "docker run --rm", ""), ("image_list.sh", "python3 .github/scripts/image_look.py", ""),
        ]
        # In the background only what nothing after it needs. Otherwise it is red or not by luck.
        needed = {'changed="$(git status', "[ -x build/venv/bin/python ] ||", "chmod"}
        mistakes = [(script, f"{words} behind {line}", behind(line, words), start or line) for script, line, start in lines for words in (" || true", " || echo failed", *([" &"] if line not in needed else []))]
        mistakes += [
            ("tests.sh", "goes on after an error", instead("set -euo pipefail", "set -uo pipefail"), "python3 .github/scripts/test_texts.py"),
            ("tests.sh", "always ends well", instead("set -euo pipefail", "set -euo pipefail\ntrap 'exit 0' EXIT"), "python3 .github/scripts/test_texts.py"),
            ("tests.sh", "git within a condition", lambda text: text.replace('  changed="$(git status --porcelain -- \'*packages.lock.json\')"\n', "").replace('if [ -n "$changed" ]', 'if [ -n "$(git status --porcelain -- \'*packages.lock.json\')" ]').replace('echo "$changed"', "true"), "git status"),
            ("prepare.sh", "goes on after an error", instead("set -euo pipefail", "set -uo pipefail"), "python3 -m venv"),
            ("quick.sh", "always ends well", instead("docker rm --force --volumes \"$name\" > /dev/null' EXIT", "docker rm --force --volumes \"$name\" > /dev/null; exit 0' EXIT"), "dotnet test"),
            ("quick.sh", "goes on without a database", instead('did not start."; exit 1; }', 'did not start."; }'), "docker exec"),
            ("wrong.sh", "goes on after an error", instead("set -euo pipefail", "set -uo pipefail"), "bash .github/scripts/prepare.sh"),
            ("image_try.sh", "always ends well", instead('exit "$failed"', "exit 0"), "python3 .github/scripts/image_look.py"),
            ("image_try.sh", "the look does not count", instead('"$commit" || failed=1\nbash', '"$commit" || true\nbash'), "python3 .github/scripts/image_look.py"),
            ("image_try.sh", "the list does not count", instead('contents.spdx.json "$commit" || failed=1', 'contents.spdx.json "$commit" || true'), "bash .github/scripts/image_list.sh"),
            ("image.sh", "goes on after an error", instead("set -euo pipefail", "set -uo pipefail"), "chmod"),
            ("image_list.sh", "goes on after an error", instead("set -euo pipefail", "set -uo pipefail"), "docker run"),
            ("tests.sh", "no test found is fine", behind(f"{pytest} -v test_steps.py", " || [ $? -eq 5 ]"), "python -m pytest"),
            ("quick.sh", "no test that ran is fine", behind("PLATFORM_TEST_DATABASE=", " || [ $? -eq 8 ]"), "dotnet test"),
        ]
        for script, what, change, start in mistakes:
            with self.subTest(f"{script}: {what}"), self.copy.changed(script, change):
                found = silent(self.copy, script, start)
                self.assertTrue(found and found[0].startswith("it may fail"), found)

    def test_a_setting_that_changes_the_tests(self):
        for script, change in (
            ("tests.sh", instead("set -euo pipefail\n", "set -euo pipefail\nexport PYTEST_ADDOPTS=--co\n")), ("tests.sh", instead("set -euo pipefail\n", "set -euo pipefail\nexport STORM_EVENTS=1\n")),
            ("quick.sh", instead("PLATFORM_TEST_DATABASE=", "TESTINGPLATFORM_EXITCODE_IGNORE=2 PLATFORM_TEST_DATABASE=")), ("wrong.sh", instead("set -euo pipefail\n", "set -euo pipefail\nexport CRASH_SEED=1\n")),
        ):
            with self.subTest(script), self.copy.changed(script, change):
                found = settings(self.copy, script)
                self.assertTrue(found and " is given " in found[0], found)

    def test_a_call_that_is_left_out(self):
        for script, old, new in (
            ("tests.sh", "../build/venv/bin/python -m pytest -p no:cacheprovider -s test_storm.py\n", ""),
            ("tests.sh", "../build/venv/bin/python -m pytest -p no:cacheprovider -v test_steps.py\n", ""), ("tests.sh", "-v test_steps.py", "-v test_steps.py -k forged"), ("tests.sh", "bash .github/scripts/quick.sh\n", ""),
            ("tests.sh", "python3 .github/scripts/test_red.py\n", ""), ("tests.sh", "python3 .github/scripts/test_red.py\n", "python3 .github/scripts/test_red.py Red\n"), ("tests.sh", '[ "${CI:-}" != true ] ||', '[ "${CI:-}" = true ] ||'), ("tests.sh", "for part in api worker", "for part in api"),
            ("quick.sh", "dotnet test", "dotnet build"), ("quick.sh", '--configuration Release "$@"', "--configuration Release --filter-class Platform.Tests.OrderTests"), ("wrong.sh", '../build/venv/bin/python wrong.py "$@"', ""), ("wrong.sh", 'wrong.py "$@"', "wrong.py"),
            ("wrong.sh", "python3 .github/scripts/test_red.py Red\n", ""), ("image_try.sh", "python3 .github/scripts/image_test.py webhook-platform:new\n", ""), ("prepare.sh", "build/venv/bin/python -m pip", "true build/venv/bin/python -m pip"),
        ):
            with self.subTest(f"{script}: {new.strip() or 'nothing'} instead of {old.strip()}"), self.copy.changed(script, instead(old, new)):
                found = left_out(self.copy, script)
                self.assertTrue(found and found[0].startswith("it is left out"), found)

    def test_hold(self):
        mistakes = {
            "in another folder": instead("if [ -f HOLD ]", "cd crash\nif [ -f HOLD ]"), "a link is followed": instead("[ -f HOLD ] && [ ! -L HOLD ]", "[ -f HOLD ]"), "a link to nothing is fine": instead("elif [ -e HOLD ] || [ -L HOLD ]", "elif [ -e HOLD ]"),
            "a folder is fine": instead("elif [ -e HOLD ] || [ -L HOLD ]", "elif [ -L HOLD ]"), "it says so and is green": instead('HOLD)"\n  exit 1', 'HOLD)"\n  exit 0'), "another name": instead("HOLD ", "HALT "),
            "all of it is said": instead("head -n 1 HOLD", "cat HOLD"), "it comes first": instead("set -euo pipefail\n", "set -euo pipefail\n[ ! -e HOLD ] || { echo 'Not to be merged yet'; exit 1; }\n"),
            "only where an image is made": instead("if [ -f HOLD ]", 'if [ "${CI:-}" != true ]; then exit 0; fi\nif [ -f HOLD ]'),
        }
        for what, change in mistakes.items():
            with self.subTest(what), self.copy.changed("tests.sh", change):
                self.assertNotEqual(hold_problems(self.copy), [])

    def test_a_file_of_tests_that_is_always_green(self):
        for end in ("    unittest.main(exit=False)", "    try:\n        unittest.main()\n    except SystemExit:\n        pass", "    pass"):
            self.assertTrue(ends_well("test_texts.py", 2, instead("    unittest.main()", end)), end)

    def test_workflows(self):
        ci, watch, image = "ci.yml", "watch.yml", "image.yml"
        tests, result = "run: bash .github/scripts/tests.sh\n", '<<< "$RESULTS" > /dev/null\n'
        mistakes = {
            "|| true behind the tests": (ci, tests, tests[:-1] + " || true\n"), "|| true behind the mistakes": (ci, 'wrong.sh "$PART"', 'wrong.sh "$PART" || true'), "|| echo behind the tests": (ci, tests, tests[:-1] + " || echo failed\n"),
            "another command behind the tests": (ci, tests, tests[:-1] + "; true\n"), "the tests in the background": (ci, tests, tests[:-1] + " &\n"), "two lines": (ci, tests, "run: |\n          set +e\n          bash .github/scripts/tests.sh\n          exit 0\n"),
            "the tests into something else": (ci, tests, tests[:-1] + " | cat\n"), "other tests": (ci, tests, "run: bash .github/scripts/quick.sh\n"), "|| true behind the terms": (ci, 'python3 -I "$RUNNER_TEMP/blocked_terms.py"\n', 'python3 -I "$RUNNER_TEMP/blocked_terms.py" || true\n'),
            "the tests may fail": (ci, tests, tests + "        continue-on-error: true\n"), "the job may fail": (ci, "  tests:\n    needs:", "  tests:\n    continue-on-error: true\n    needs:"), "the tests now and then": (ci, tests, tests + "        if: ${{ github.run_attempt == 1 }}\n"),
            "the job now and then": (ci, "  tests:\n    needs:", "  tests:\n    if: ${{ false }}\n    needs:"), "another shell": (ci, "jobs:\n", "defaults:\n  run:\n    shell: bash {0} || true\n\njobs:\n"), "another shell for a job": (ci, "  tests:\n    needs:", "  tests:\n    defaults:\n      run:\n        shell: bash +e {0}\n    needs:"),
            "another shell for the tests": (ci, tests, tests + "        shell: bash +e {0}\n"), "a part of the mistakes is missing": (ci, "[1/6, 2/6, 3/6, 4/6, 5/6, 6/6]", "[1/6, 2/6, 3/6, 4/6, 5/6]"), "one part twice": (ci, "[1/6, 2/6, 3/6,", "[1/6, 2/6, 2/6,"),
            "some parts are left out": (ci, "        part: [1/6", "        exclude: [{part: 2/6}]\n        part: [1/6"), "always the same part": (ci, "PART: ${{ matrix.part }}", "PART: 1/6"), "by hand": (ci, "on:\n  pull_request:", "on:\n  workflow_dispatch:\n  pull_request:"),
            "only some files": (ci, "    types: [opened, synchronize, reopened, edited]\n", "    types: [opened, synchronize, reopened, edited]\n    paths: ['src/**']\n"), "not for every push": (ci, "[opened, synchronize, reopened, edited]", "[opened, edited]"),
            "the check is skipped": (ci, "    if: ${{ always() }}\n    needs:", "    needs:"), "the check only after a success": (ci, "    if: ${{ always() }}\n    needs:", "    if: ${{ success() }}\n    needs:"), "the check does not wait for the mistakes": (ci, "needs: [blocked-terms, tests, same, wrong]", "needs: [blocked-terms, tests, same]"),
            "the check does not wait for the second build": (ci, "needs: [blocked-terms, tests, same, wrong]", "needs: [blocked-terms, tests, wrong]"),
            "the difference does not count": (ci, '--same "$AGAIN"\n', '--same "$AGAIN" || true\n'), "no second build": (ci, "  same:\n    needs: tests\n", "  same:\n    if: ${{ false }}\n    needs: tests\n"),
            "the check has another name": (ci, "  ci:\n    if:", "  ci:\n    name: all\n    if:"), "the check is always green": (ci, result, result[:-1] + " || true\n"), "the check says nothing": (ci, "jq --exit-status --arg", "jq --arg"), "the check only says that it is red": (ci, result, result[:-1] + " || echo red\n"),
            "the check does not look": (ci, "        run: |\n          jq --raw-output", "        run: |\n          exit 0\n          jq --raw-output"), "a skipped job is fine": (ci, 'all(.[]; .result == "success")', 'all(.[]; .result == "success" or .result == "skipped")'),
            "only a failure counts": (ci, 'all(.[]; .result == "success")', 'all(.[]; .result != "failure")'), "any success is enough": (ci, 'all(.[]; .result == "success")', 'any(.[]; .result == "success")'), "a job too few is fine": (ci, "length == 4\n            and ", ""),
            "an old look is fine": (ci, '            and ."blocked-terms".outputs.attempt == $attempt\n', ""), "other results": (ci, "RESULTS: ${{ toJSON(needs) }}", "RESULTS: '{}'"), "the check may fail": (ci, "      - name: Fail unless every job succeeded\n", "      - name: Fail unless every job succeeded\n        continue-on-error: true\n"),
            "the look at the night run may fail": (watch, "schedules cloud-labs\n", "schedules cloud-labs || true\n"), "main without the end of the tests": (image, tests, tests[:-1] + " || true\n"),
            "settings for the tests": (ci, tests, tests + "        env:\n          PYTEST_ADDOPTS: --co\n"), "settings for the job of the tests": (ci, "  tests:\n    needs:", "  tests:\n    env:\n      TESTINGPLATFORM_EXITCODE_IGNORE: 2\n    needs:"),
            "settings for the mistakes": (ci, "PART: ${{ matrix.part }}", "PART: ${{ matrix.part }}\n          STORM_EVENTS: 1"), "settings for every job": (ci, "jobs:\n", "env:\n  PYTEST_ADDOPTS: --co\n\njobs:\n"),
        }
        texts = flows()
        for what, (name, old, new) in mistakes.items():
            with self.subTest(what):
                # Once is meant, so that nobody changes less or more than that.
                self.assertEqual(texts[name].count(old), 1, old)
                self.assertNotEqual(flow_problems(name, texts[name].replace(old, new)), [])


if __name__ == "__main__":
    unittest.main()
