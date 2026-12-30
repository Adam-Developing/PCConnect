#!/usr/bin/env bash
# =============================================================================
# PCConnect v2 — aaPanel VPS Deployment Script
#
# Modes (`DEPLOY_MODE`, default `staging`):
#   - `staging` (Zero-Impact Coexistence — DEFAULT):
#       * Starts v2 Docker stack (`postgres`, `valkey`, `migrate`, `api`,
#         `worker`, `backup`) on loopback `127.0.0.1:5080` and `127.0.0.1:5432`.
#       * Leaves existing v1 website (`/`) and v1 PHP API (`/api/*`) completely
#         untouched so existing installed users are 100% unaffected.
#       * Deploys revamped v2 website into `<webroot>/staging/`
#         (`https://pcconnect.adamdeveloping.co.uk/staging/`).
#       * Configures aaPanel Apache (or Nginx) to proxy `/v2/*`, `/rt`, and
#         `/.well-known/jwks.json` to `127.0.0.1:5080`.
#
#   - `cutover` (Full Root Cutover — run later when ready to retire v1 PHP):
#       * Archives old PHP webroot to `/srv/pcconnect/legacy-webroot-backup-*`,
#         promotes `site/` to `<webroot>/`, and also proxies `/api/*` and
#         `/legacy/*` to the v2 compatibility shim.
#
# Note: This script intentionally DOES NOT run the v1 MySQL -> v2 PostgreSQL
# data migration. Run `tools/migrate-legacy-db.sh` when ready.
# =============================================================================

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
env_file="${ENV_FILE:-$repo_root/deploy/.env}"
deploy_mode="${DEPLOY_MODE:-staging}"

if [ ! -f "$env_file" ]; then
    echo "Missing $env_file." >&2
    echo "Copy deploy/.env.example to deploy/.env and populate generated secrets." >&2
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

# Auto-detect the existing aaPanel DocumentRoot for `pcconnect.adamdeveloping.co.uk`
if [ -n "${WEBROOT:-}" ]; then
    webroot="$WEBROOT"
elif [ -d "/www/wwwroot/pcconnect.adamkhattab.co.uk" ] && [ ! -d "/www/wwwroot/$domain" ]; then
    webroot="/www/wwwroot/pcconnect.adamkhattab.co.uk"
else
    webroot="/www/wwwroot/$domain"
fi

for required_var in POSTGRES_PASSWORD JWT_PRIVATE_KEY_PEM KEK_CURRENT_ID KEK_KEY_K1 BACKUP_AGE_RECIPIENT; do
    if [ -z "${!required_var:-}" ]; then
        echo "Required variable $required_var is empty in $env_file." >&2
        exit 1
    fi
done

if [ -z "${RESEND_API_KEY:-}" ]; then
    echo "WARNING: RESEND_API_KEY is empty in $env_file. Transactional emails will log to container output until RESEND_API_KEY is set." >&2
fi

echo "==> Ensuring persistent host directories exist..."
mkdir -p "$postgres_dir" "$backup_dir" "$webroot/downloads/v2"
# `postgres:18-alpine` runs as uid:gid 70:70 (Alpine's `postgres` user).
chown -R 70:70 "$postgres_dir"
chmod 700 "$postgres_dir" "$backup_dir"
if id -u www >/dev/null 2>&1; then
    chown www:www "$webroot/downloads/v2"
fi
chmod 755 "$webroot/downloads/v2"

if [ -f "$repo_root/deploy/release-desktop-exe.sh" ]; then
    chmod +x "$repo_root/deploy/release-desktop-exe.sh"
    ln -sf "$repo_root/deploy/release-desktop-exe.sh" /usr/local/bin/pcconnect-release
fi

echo "==> Building and starting PCConnect v2 Docker services..."
DESKTOP_RELEASES_DIR="$webroot/downloads/v2" \
    docker compose -f "$repo_root/deploy/docker-compose.yml" --env-file "$env_file" up -d --build --remove-orphans

echo "==> Waiting for v2 API readiness on http://127.0.0.1:${api_port}/readyz ..."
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

if [ "$deploy_mode" = "staging" ]; then
    staging_dir="$webroot/staging"
    echo "==> Deploying revamped website to $staging_dir (leaving live v1 site & /api/* untouched)..."
    mkdir -p "$staging_dir" "$webroot/.well-known"
    find "$staging_dir" -mindepth 1 -maxdepth 2 -exec rm -rf {} +
    cp -a "$repo_root/site/." "$staging_dir/"
    cp "$repo_root/site/.well-known/assetlinks.json" "$webroot/.well-known/assetlinks.json"

    if id -u www >/dev/null 2>&1; then
        chown -R www:www "$staging_dir" "$webroot/.well-known"
    fi
    find "$staging_dir" -type d -exec chmod 755 {} +
    find "$staging_dir" -type f -exec chmod 644 {} +
    chmod 644 "$webroot/.well-known/assetlinks.json"
elif [ "$deploy_mode" = "cutover" ]; then
    echo "==> Cutover mode: deploying revamped website to root $webroot ..."
    mkdir -p "$webroot"
    if compgen -G "$webroot/*.php" >/dev/null 2>&1; then
        archive_dir="/srv/pcconnect/legacy-webroot-backup-$(date -u +%Y%m%dT%H%M%SZ)"
        echo "    Archiving previous PHP webroot to $archive_dir ..."
        mkdir -p "$archive_dir"
        cp -a "$webroot/." "$archive_dir/"
        chmod 700 "$archive_dir"
    fi
    cp -a "$repo_root/site/." "$webroot/"
    mkdir -p "$webroot/downloads" "$webroot/images"
    rm -f "$webroot"/*.php
    rm -rf "$webroot/api" "$webroot/staging"
    if id -u www >/dev/null 2>&1; then
        chown -R www:www "$webroot"
    fi
    find "$webroot" -maxdepth 3 -not -name ".user.ini" -type d -exec chmod 755 {} +
    find "$webroot" -maxdepth 3 -not -name ".user.ini" -type f -exec chmod 644 {} +
else
    echo "Unknown DEPLOY_MODE='$deploy_mode' (expected 'staging' or 'cutover')." >&2
    exit 1
fi

# Configure aaPanel Apache (active when httpd owns :80/:443)
apache_vhost="/www/server/panel/vhost/apache/${domain}.conf"
apache_bin="/www/server/apache/bin/apachectl"
if [ -f "$apache_vhost" ] && [ -x "$apache_bin" ]; then
    proxy_dir="/www/server/panel/vhost/apache/proxy/${domain}"
    proxy_conf="$proxy_dir/pcconnect-v2.conf"
    include_line="IncludeOptional /www/server/panel/vhost/apache/proxy/${domain}/*.conf"

    echo "==> Configuring aaPanel Apache proxy snippet at $proxy_conf ..."
    mkdir -p "$proxy_dir"
    cp "$repo_root/deploy/aapanel/pcconnect.adamdeveloping.co.uk.apache-proxy.conf" "$proxy_conf"

    if [ "$deploy_mode" = "cutover" ]; then
        cat >> "$proxy_conf" <<'EOF'

# Cutover: route legacy v1 client requests (/api/*, /legacy/*) to the v2 compatibility shim
ProxyPass        /api/     http://127.0.0.1:5080/api/ retry=0
ProxyPassReverse /api/     http://127.0.0.1:5080/api/
ProxyPass        /legacy/  http://127.0.0.1:5080/legacy/ retry=0
ProxyPassReverse /legacy/  http://127.0.0.1:5080/legacy/
EOF
    fi

    if ! grep -Fq "$include_line" "$apache_vhost"; then
        echo "    Adding aaPanel proxy IncludeOptional to $apache_vhost ..."
        cp "$apache_vhost" "${apache_vhost}.bak-$(date -u +%Y%m%dT%H%M%SZ)"
        python3 - "$apache_vhost" "$include_line" <<'PY'
import sys

path, include_line = sys.argv[1], sys.argv[2]
with open(path, "r", encoding="utf-8") as fh:
    lines = fh.readlines()

out = []
for line in lines:
    out.append(line)
    if "ServerAlias" in line and "pcconnect.adamdeveloping.co.uk" in line:
        out.append(f"    {include_line}\n")

with open(path, "w", encoding="utf-8") as fh:
    fh.writelines(out)
PY
    fi

    echo "==> Validating and gracefully reloading aaPanel Apache..."
    "$apache_bin" -t
    "$apache_bin" graceful
fi

echo "==> Smoke-checking local v2 API discovery..."
curl -fsS "http://127.0.0.1:${api_port}/v2/meta/discovery"
echo
echo "==> Deployment complete ($deploy_mode mode):"
echo "    - Live v1 site (untouched): https://${domain}/"
echo "    - New v2 site (/staging):   https://${domain}/staging/"
echo "    - Live v2 API & hub:        https://${domain}/v2/meta/discovery"
