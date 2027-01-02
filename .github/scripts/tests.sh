#!/usr/bin/env bash
# Everything that has to pass before something is merged. Needs the .NET SDK that global.json names, Python 3.12 or newer, Docker, jq and Ruby.
set -euo pipefail
cd "$(dirname "$0")/../.."

python3 .github/scripts/test_texts.py
python3 .github/scripts/test_wrong.py
# wrong.sh runs it too, in other jobs: an error that is lost here is seen there.
python3 .github/scripts/test_red.py
bash .github/scripts/prepare.sh

echo "What counts the storm, and what records it. It needs no database."
cd crash
../build/venv/bin/python -m pytest -p no:cacheprovider -q test_count.py test_recorder.py
cd ..

echo "Two builds: one that is meant to be used, and one that can be told to die."
for part in api worker lambda google healer; do
  case "$part" in api) name=Platform.Api ;; worker) name=Platform.Worker ;; lambda) name=Platform.Lambda ;; google) name=Platform.Google ;; *) name=Platform.HealerAws ;; esac
  project="src/$name"
  dotnet publish "$project" --configuration Release --verbosity quiet --artifacts-path build/r --output "build/release/$part"
  dotnet publish "$project" --configuration Release --verbosity quiet --artifacts-path build/f --output "build/faults/$part" -p:Faults=true
done

# A list of packages that is missing is made silently. In CI that has to be an error.
if [ "${CI:-}" = true ]; then
  # In a line of its own: the end of a command that stands within a condition does not count.
  changed="$(git status --porcelain -- '*packages.lock.json')"
  if [ -n "$changed" ]; then
    echo "A packages.lock.json is missing or does not fit:"
    echo "$changed"
    exit 1
  fi
fi

echo "The tests in C#."
bash .github/scripts/quick.sh

echo "The tests that kill things."
cd crash
../build/venv/bin/python -m pytest -p no:cacheprovider -v test_steps.py
../build/venv/bin/python -m pytest -p no:cacheprovider -s test_storm.py
cd ..

# The image is made of what was tested just now, and tried. Not on a Mac: it would be for another kind of machine.
[ "${CI:-}" != true ] || bash .github/scripts/image_try.sh

# A branch that must not be merged yet has this file: one line that says why, and until when. It comes last, so that everything
# else is seen. A link is not followed, because the log is public.
if [ -f HOLD ] && [ ! -L HOLD ]; then
  echo "Not to be merged yet: $(head -n 1 HOLD)"
  exit 1
elif [ -e HOLD ] || [ -L HOLD ]; then
  echo "Not to be merged yet: HOLD is not a plain file."
  exit 1
fi
