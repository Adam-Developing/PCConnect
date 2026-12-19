#!/usr/bin/env bash
# =============================================================================
# PCConnect v2 — aaPanel VPS Deployment Script
#
# Deploys:
#   1. Backend Docker Compose stack (`postgres`, `valkey`, `migrate`, `api`,
#      `worker`, `backup`) with `api` bound strictly to `127.0.0.1:5080`.
#   2. Revamped static website (`site/`) into aaPanel's webroot
#      (`/www/wwwroot/pcconnect.adamdeveloping.co.uk`), preserving existing
#      `/downloads/` and `/images/` directories and backing up the previous
#      webroot once before cutover.
#   3. aaPanel Nginx URL rewrite rules (`/www/server/panel/vhost/rewrite/...`)
#      followed by `nginx -t` validation and `nginx -s reload`.
#
# Note: This script intentionally DOES NOT run the v1 MySQL -> v2 PostgreSQL
# data migration. Run `tools/migrate-legacy-db.sh` (or `.ps1` over SSH) when
# ready to migrate production data.
#
# Usage (on the aaPanel VPS):
#   sudo ./deploy/deploy-aapanel.sh
# =============================================================================

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
env_file="${ENV_FILE:-$repo_root/deploy/.env}"

if [ ! -f "$env_file" ]; then
    echo "Missing $env_file." >&2
    echo "Copy deploy/.env.example to deploy/.env, run ./deploy/env/generate-secrets.sh, and set RESEND_API_KEY." >&2
    exit 1
fi

set -a
# shellcheck disable=SC1090
. "$env_file"
set +a

domain="${PCCONNECT_DOMAIN:-pcconnect.adamdeveloping.co.uk}"
api_port="${API_HOST_PORT:-5080}"
postgres_dir="${POSTGRES_DATA_DIR:-/srv/pcconnect/postgres}"
backup_dir="${BACKUP_DIR:-/srv/pcconnect/backups}"
webroot="${WEBROOT:-/www/wwwroot/$domain}"
rewrite_target="/www/server/panel/vhost/rewrite/${domain}.conf"

for required_var in POSTGRES_PASSWORD JWT_PRIVATE_KEY_PEM KEK_CURRENT_ID KEK_KEY_K1 BACKUP_AGE_RECIPIENT; do
    if [ -z "${!required_var:-}" ]; then
        echo "Required variable $required_var is empty in $env_file." >&2
        exit 1
    fi
done

if [ -z "${RESEND_API_KEY:-}" ]; then
    echo "WARNING: RESEND_API_KEY is empty in $env_file. Password-reset and verification emails will log instead of sending via Resend." >&2
fi

echo "==> Ensuring persistent host directories exist..."
mkdir -p "$postgres_dir" "$backup_dir"
chown -R 999:999 "$postgres_dir"
chmod 700 "$postgres_dir" "$backup_dir"

echo "==> Building and starting PCConnect v2 Docker services..."
docker compose -f "$repo_root/deploy/docker-compose.yml" --env-file "$env_file" up -d --build --remove-orphans

echo "==> Waiting for API readiness on http://127.0.0.1:${api_port}/readyz ..."
ready=0
for _ in $(seq 1 45); do
    if curl -fsS "http://127.0.0.1:${api_port}/readyz" >/dev/null 2>&1; then
        ready=1
        break
    fi
    sleep 2
done

if [ "$ready" -ne 1 ]; then
    echo "API did not report ready within 90 seconds. Recent logs:" >&2
    docker compose -f "$repo_root/deploy/docker-compose.yml" --env-file "$env_file" logs --tail=50 api migrate >&2
    exit 1
fi

echo "==> Deploying revamped static website to $webroot ..."
mkdir -p "$webroot"

# If legacy PHP files still exist in the webroot, take a one-time archive in /srv/pcconnect before removing them.
if compgen -G "$webroot/*.php" >/dev/null 2>&1; then
    archive_dir="/srv/pcconnect/legacy-webroot-backup-$(date -u +%Y%m%dT%H%M%SZ)"
    echo "    Archiving previous PHP webroot to $archive_dir ..."
    mkdir -p "$archive_dir"
    cp -a "$webroot/." "$archive_dir/"
    chmod 700 "$archive_dir"
fi

# Copy static site assets while preserving existing `/downloads/` and `/images/` directories.
cp -a "$repo_root/site/." "$webroot/"
mkdir -p "$webroot/downloads" "$webroot/images"

# Remove legacy top-level PHP scripts and legacy PHP `/api` directory from webroot if present.
rm -f "$webroot"/*.php
if [ -d "$webroot/api" ]; then
    rm -rf "$webroot/api"
fi

if id -u www >/dev/null 2>&1; then
    chown -R www:www "$webroot"
fi

# aaPanel sets `.user.ini` immutable (`chattr +i`); leave `.user.ini` untouched and chmod regular items.
find "$webroot" -maxdepth 3 -not -name ".user.ini" -type d -exec chmod 755 {} +
find "$webroot" -maxdepth 3 -not -name ".user.ini" -type f -exec chmod 644 {} +

if [ -d "/www/server/panel/vhost/rewrite" ]; then
    echo "==> Installing aaPanel Nginx rewrite rules to $rewrite_target ..."
    cp "$repo_root/deploy/aapanel/pcconnect.adamdeveloping.co.uk.rewrite.conf" "$rewrite_target"

    nginx_bin=""
    if [ -x "/www/server/nginx/sbin/nginx" ]; then
        nginx_bin="/www/server/nginx/sbin/nginx"
    elif command -v nginx >/dev/null 2>&1; then
        nginx_bin="$(command -v nginx)"
    fi

    if [ -n "$nginx_bin" ]; then
        echo "==> Validating and reloading Nginx..."
        "$nginx_bin" -t
        "$nginx_bin" -s reload
    fi
else
    echo "NOTE: /www/server/panel/vhost/rewrite not found; copy deploy/aapanel/pcconnect.adamdeveloping.co.uk.rewrite.conf into your Nginx config manually."
fi

echo "==> Smoke-checking local API discovery..."
curl -fsS "http://127.0.0.1:${api_port}/v2/meta/discovery"
echo
echo "==> Deployment complete for https://${domain}"
echo "    Database migration (old MySQL -> new PostgreSQL) has NOT been run yet."
echo "    When ready, run: ./tools/migrate-legacy-db.sh --dry-run (then --execute)"
