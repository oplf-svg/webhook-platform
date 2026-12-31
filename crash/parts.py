"""How the planted mistakes of wrong.py are shared among the jobs, and what has to pass before one is planted.

Nothing here needs a package or a container, so .github/scripts/test_wrong.py tries it in seconds.
"""

import collections
import pathlib

HERE = pathlib.Path(__file__).resolve().parent
GROUPS = ("quick", "steps", "storm")


def lines():
    """The lines of wrong_hints.txt: the name of a mistake, and what is known about it."""
    text = (HERE / "wrong_hints.txt").read_text(encoding="utf-8")
    return [line.split() for line in text.splitlines() if line and not line.startswith("#")]


def hints():
    """For a mistake, the classes of the C# tests that have noticed it."""
    found = {name: tuple(word for word in words if word.endswith("Tests")) for name, *words in lines()}
    return {name: classes for name, classes in found.items() if classes}


def times():
    """For a slow mistake, how many seconds it took before."""
    return {name: int(words[-1][:-1]) for name, *words in lines() if words[-1][-1:] == "s" and words[-1][:-1].isdigit()}


def seconds(wrong, hints, times):
    """About how long one mistake takes on a runner. Only for sharing them: a bad guess costs time and nothing else."""
    if wrong.name in times:
        # Measured while the whole C# suite ran, which the named classes now save a part of.
        return times[wrong.name] - (12 if wrong.name in hints else 0)
    cost = {"quick": 8 if wrong.name in hints else 22, "steps": 12, "storm": 65}
    return (0 if wrong.text else 3) + sum(cost[group] for group in wrong.noticed_by)


def share(everything, of, hints, times):
    """The longest first, each into the part that has least so far. Every job computes the same from the same commit."""
    loads, shares = [0] * of, [[] for _ in range(of)]
    cost = [seconds(one, hints, times) for one in everything]
    for index in sorted(range(len(everything)), key=lambda index: (-cost[index], index)):
        least = loads.index(min(loads))
        loads[least] += cost[index]
        shares[least].append(index)
    return [[everything[index] for index in sorted(one)] for one in shares]


def check(everything, shares):
    """Ends the run unless the parts together are the whole list, each mistake once, and each of them can be tried."""
    names = collections.Counter(one.name for one in everything)
    wrong = [f"{name}: more than one mistake has this name" for name, times in names.items() if times > 1]
    wrong += [f"{one.name}: what has to notice it is not known: {one.noticed_by}" for one in everything if not one.noticed_by or set(one.noticed_by) - set(GROUPS)]
    shared = collections.Counter(one.name for part in shares for one in part)
    wrong += [f"{name}: {shared[name]} times in the parts, {names[name]} in the list" for name in names | shared if shared[name] != names[name]]
    if wrong:
        raise SystemExit("The list cannot be tried as it is:\n" + "\n".join(wrong))


def unchanged(todo, hints):
    """What the unchanged copy has to pass, as (group, steps, classes): everything that will be asked about these mistakes."""
    runs = []
    for group in GROUPS:
        of_group = [one for one in todo if group in one.noticed_by]
        if not of_group:
            continue
        if group == "steps":
            named = {one.steps for one in of_group}
            # All of them when one mistake names none.
            runs.append((group, "" if "" in named else " or ".join(sorted(f"({one})" for one in named)), ()))
        else:
            runs.append((group, "", ()))
        if group == "quick":
            # Each class also alone, because one that only passes in company would seem to notice every mistake.
            runs += [(group, "", (one,)) for one in sorted({one for planted in of_group for one in hints.get(planted.name, ())})]
    return runs
