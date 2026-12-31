"""Whether the .NET that is pinned here has fallen behind a security release. watch.yml asks every morning.

Red when Microsoft's public list names a newer security release of 10.0 that has been out for more than 14 days, or when the
list does not name the release that is pinned, so that nobody can say. A list that cannot be fetched or read is only a warning,
until the pinned release is more than 60 days old: then nobody may go on believing that all is well.
To move on: global.json, the Dockerfile's FROM line and the day above it, and what test_image_look.py holds of them.
"""

import datetime
import http.client
import json
import re
import sys
import urllib.request

import image_look as look

LIST = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json"
DAYS = 14
BLIND_DAYS = 60


def get():
    with urllib.request.urlopen(LIST, timeout=30) as answer:
        return answer.read(32 * 1024 * 1024)


def pinned(dockerfile=None):
    """The version of .NET that the Dockerfile names, and the day on which it was released. Tests tie both to global.json."""
    text = (look.ROOT / "Dockerfile").read_text(encoding="utf-8") if dockerfile is None else dockerfile
    version = look.FROM.search(text).group(3)
    day = re.search(rf"(?m)^# \.NET {re.escape(version)} was released on (\d{{4}}-\d\d-\d\d)\.$", text)
    look.need(day, f"The Dockerfile does not say when .NET {version} was released.")
    return version, datetime.date.fromisoformat(day.group(1))


def number(version):
    return tuple(map(int, version.split(".")))


def check(ours, released, today, fetch=get):
    try:
        data = json.loads(fetch())
    except (OSError, http.client.HTTPException, ValueError) as problem:
        old = (today - released).days > BLIND_DAYS
        print(f"::{'error' if old else 'warning'}::Microsoft's list of releases could not be read, so nothing is known today: {type(problem).__name__}. .NET {ours} is of {released}.")
        return 1 if old else 0
    try:
        # Previews have another form, and are left out.
        releases = [(number(one["release-version"]), datetime.date.fromisoformat(one["release-date"]), one["security"])
                    for one in data["releases"] if re.fullmatch(r"10\.0\.\d+", one["release-version"])]
    except (KeyError, TypeError, ValueError):
        releases = []
    if number(ours) not in [version for version, _, _ in releases]:
        print(f"::error::Microsoft's list does not name .NET {ours} in the form that is known here, so nobody can say whether it is old.")
        return 1
    newer = sorted((version, date) for version, date, security in releases if security and version > number(ours))
    if not newer:
        print(f".NET {ours} is behind no security release.")
        return 0
    first, latest = min(date for _, date in newer), ".".join(map(str, newer[-1][0]))
    old = (today - first).days > DAYS
    print(f"::{'error' if old else 'warning'}::.NET {ours} is pinned, and a security release has been out since {first}. The newest is {latest}.")
    return 1 if old else 0


if __name__ == "__main__":
    sys.exit(check(*pinned(), datetime.date.today()))
