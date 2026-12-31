"""Builds the program files of the image once more, and says what each of them is.

    python3 .github/scripts/again.py        prints one line, "files=...", and leaves in build/image what the image holds in /app

It builds as tests.sh does, without the tests, and lays the files out with image.sh, which needs Docker. Needs a clone with git,
and the SDK of global.json. image.yml does this on a second machine and compares the line with the image that it is to sign.
"""

import json
import os
import shutil
import subprocess
import sys

import image_look as look


def run(*words):
    # What the builds say goes to the log: standard output holds the one line alone. CI makes the builds as on GitHub.
    subprocess.run(words, cwd=look.ROOT, env=os.environ | {"CI": "true"}, stdout=sys.stderr, check=True)


def main():
    for old in ("build/r", "build/release", "build/image"):
        shutil.rmtree(look.ROOT / old, ignore_errors=True)
    for part, name in look.PROGRAMS.items():
        run("dotnet", "publish", f"src/{name}", "--configuration", "Release", "--verbosity", "quiet", "--artifacts-path", "build/r", "--output", f"build/release/{part}")
    run("bash", ".github/scripts/image.sh", "webhook-platform:again")
    print(f"files={json.dumps(look.listed(look.ROOT / 'build/image'), separators=(',', ':'))}")


if __name__ == "__main__":
    main()
