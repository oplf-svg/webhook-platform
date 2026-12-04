#!/usr/bin/env bash
# The tests in C#, against a database of their own, DynamoDB Local for the receiver on AWS, and Firestore's emulator for the one on Google. They take seconds, so this is the one to run while writing SQL.
# Words after it go to the tests, for example: quick.sh --filter-class Platform.Tests.InboxTests
set -euo pipefail
cd "$(dirname "$0")/../.."

name="quick-$RANDOM$RANDOM"
password="$(openssl rand -hex 16)"
ports="$(python3 -c 'import socket; free = [socket.socket() for _ in range(3)]; [one.bind(("127.0.0.1", 0)) for one in free]; print(*(one.getsockname()[1] for one in free))')"
read -r port dynamo firestore <<< "$ports"
trap 'docker rm --force --volumes "$name-firestore" > /dev/null 2>&1 || true; docker rm --force --volumes "$name-dynamo" > /dev/null 2>&1 || true; docker rm --force --volumes "$name" > /dev/null' EXIT
docker run --detach --name "$name" --env POSTGRES_PASSWORD="$password" --publish "127.0.0.1:$port:5432" "$(cat .github/postgres-image)" > /dev/null
# Kept in memory only, and reached only from this machine. The tests wait until it answers.
docker run --detach --name "$name-dynamo" --publish "127.0.0.1:$dynamo:8000" "$(cat .github/dynamodb-image)" -jar DynamoDBLocal.jar -inMemory -sharedDb > /dev/null
docker run --detach --name "$name-firestore" --publish "127.0.0.1:$firestore:8080" "$(cat .github/firestore-image)" gcloud emulators firestore start --host-port=0.0.0.0:8080 > /dev/null
ready=no
for _ in $(seq 120); do
  docker exec "$name" pg_isready --quiet --host 127.0.0.1 && ready=yes && break
  sleep 0.5
done
[ "$ready" = yes ] || { echo "The database did not start."; exit 1; }
PLATFORM_TEST_DATABASE="Host=127.0.0.1;Port=$port;Username=postgres;Password=$password;Database=postgres" PLATFORM_TEST_DYNAMODB="http://127.0.0.1:$dynamo" PLATFORM_TEST_FIRESTORE="127.0.0.1:$firestore" \
  dotnet test --project tests/Platform.Tests --configuration Release "$@"
