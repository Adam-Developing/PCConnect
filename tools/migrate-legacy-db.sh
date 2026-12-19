#!/usr/bin/env bash
# =============================================================================
# Runs the v1 (aaPanel MySQL) -> v2 (Docker PostgreSQL) migration directly on
# the VPS host without exposing any database port publicly.
#
# Usage (from /opt/pcconnect on the VPS, with deploy/.env populated and
# LEGACY_MYSQL_USER / LEGACY_MYSQL_PASSWORD / LEGACY_MYSQL_DB exported):
#
#   ./tools/migrate-legacy-db.sh dry-run
#   ./tools/migrate-legacy-db.sh import
#   ./tools/migrate-legacy-db.sh exceptions
#   ./tools/migrate-legacy-db.sh verify
# =============================================================================

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
action="${1:-dry-run}"
extra_arg="${2:-}"
env_file="${ENV_FILE:-$root/deploy/.env}"

if [ -f "$env_file" ]; then
    set -a
    # shellcheck disable=SC1090
    . "$env_file"
    set +a
fi

: "${POSTGRES_PASSWORD:?POSTGRES_PASSWORD must be set (via deploy/.env)}"
: "${KEK_CURRENT_ID:=k1}"
: "${KEK_KEY_K1:=}"
: "${KEK_KEY_K2:=}"

pg_container="${POSTGRES_CONTAINER:-pcconnect-postgres-1}"
pg_ip="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$pg_container")"
[ -n "$pg_ip" ] || { echo "FATAL: Could not resolve IP for $pg_container" >&2; exit 1; }

mysql_host="${LEGACY_MYSQL_HOST:-172.17.0.1}"
mysql_port="${LEGACY_MYSQL_PORT:-3306}"
mysql_db="${LEGACY_MYSQL_DB:-pcconnect}"
mysql_user="${LEGACY_MYSQL_USER:-}"
mysql_pass="${LEGACY_MYSQL_PASSWORD:-}"

legacy_conn="${PCCONNECT_LEGACY__CONNECTIONSTRING:-}"
if [ -z "$legacy_conn" ] && [ -n "$mysql_user" ]; then
    legacy_conn="Server=${mysql_host};Port=${mysql_port};Database=${mysql_db};Uid=${mysql_user};Pwd=${mysql_pass};SslMode=None;AllowZeroDateTime=True;ConvertZeroDateTime=True"
fi

docker run --rm \
    --network host \
    -v "$root:/src" \
    -w /src \
    -e "PCCONNECT_LEGACY__CONNECTIONSTRING=${legacy_conn}" \
    -e "PCCONNECT_DATABASE__CONNECTIONSTRING=Host=${pg_ip};Port=5432;Database=pcconnect;Username=pcconnect;Password=${POSTGRES_PASSWORD}" \
    -e "PCCONNECT_KEK__CURRENTKEKID=${KEK_CURRENT_ID}" \
    -e "PCCONNECT_KEK__KEYS__k1=${KEK_KEY_K1}" \
    -e "PCCONNECT_KEK__KEYS__k2=${KEK_KEY_K2}" \
    mcr.microsoft.com/dotnet/sdk:10.0-alpine \
    dotnet run --project src/PCConnect.LegacyMigrator -c Release -- "$action" ${extra_arg:+"$extra_arg"}
