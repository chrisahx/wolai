#!/usr/bin/env bash
# Verify a built production image against an isolated, disposable PostgreSQL instance.
# Usage: bash tests/deployment-smoke.sh <image>
set -euo pipefail

image=${1:?Usage: bash tests/deployment-smoke.sh <image>}
name="wolai-smoke-$$"
scratch=$(mktemp -d)
cleanup() {
    docker rm -fv "$name-web" "$name-db" >/dev/null 2>&1 || true
    docker network rm "$name" >/dev/null 2>&1 || true
    rm -rf "$scratch"
}
trap cleanup EXIT

docker network create "$name" >/dev/null
docker run -d --name "$name-db" --network "$name" \
    -e POSTGRES_DB=wolai -e POSTGRES_USER=wolai \
    -e POSTGRES_PASSWORD=deployment-smoke-only postgres:17 >/dev/null
ready=false
for ((attempt=0; attempt<60; attempt++)); do
    if docker exec "$name-db" pg_isready -U wolai -d wolai >/dev/null 2>&1; then
        ready=true
        break
    fi
    sleep 1
done
if [[ $ready != true ]]; then
    echo 'FAIL: disposable PostgreSQL did not become ready' >&2
    exit 1
fi

docker run -d --name "$name-web" --network "$name" -p 127.0.0.1::8080 \
    -e ASPNETCORE_ENVIRONMENT=Production \
    -e Auth__Password=deployment-smoke-only \
    -e "ConnectionStrings__wolai=Host=$name-db;Database=wolai;Username=wolai;Password=deployment-smoke-only" \
    "$image" >/dev/null
base="http://$(docker port "$name-web" 8080/tcp)"
ready=false
for ((attempt=0; attempt<60; attempt++)); do
    if curl --silent --fail "$base/login" -o "$scratch/login.html"; then
        ready=true
        break
    fi
    sleep 1
done
if [[ $ready != true ]]; then
    echo 'FAIL: production login page did not become ready' >&2
    docker logs "$name-web" >&2
    exit 1
fi

# This exact URL returned 404 in production, leaving prerendered pages inert.
# No cookies are sent: framework assets must be available before sign-in too.
curl --silent --show-error --fail "$base/_framework/blazor.web.js" \
    -D "$scratch/headers" -o "$scratch/blazor.web.js"
grep -qi '^content-type: .*javascript' "$scratch/headers"
test -s "$scratch/blazor.web.js"
curl --silent --show-error --fail "$base/css/theme.css" -o "$scratch/theme.css"
grep -q 'color-scheme: dark' "$scratch/theme.css"
echo 'PASS: production login page, anonymous Blazor bootstrap JavaScript, and theme CSS'
