#!/usr/bin/env bash
# RF-05: rebuilds staging from scratch - an empty database, the schema of db/migrations and the seed.
# Every row and upload of the staging volumes is lost.
#
#   ./scripts/staging-reset.sh
#
# Needs Docker and a .env.staging next to docker-compose.staging.yml (copy .env.staging.example).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
compose="$root/docker-compose.staging.yml"
env_file="$root/.env.staging"
[ -f "$env_file" ] || { echo "Missing $env_file - copy .env.staging.example and set the secrets." >&2; exit 1; }

docker compose -f "$compose" --env-file "$env_file" down -v
docker compose -f "$compose" --env-file "$env_file" up -d --build

port="$(grep -E '^STAGING_PORT=' "$env_file" | cut -d= -f2)"; port="${port:-5180}"
for _ in $(seq 1 90); do
  if curl -fs "http://localhost:$port/api/v1/system/info" >/dev/null; then
    echo "Staging is up: http://localhost:$port (Swagger: /swagger)"; exit 0
  fi
  sleep 2
done
echo "Staging did not answer - see: docker compose -f docker-compose.staging.yml logs api" >&2; exit 1
