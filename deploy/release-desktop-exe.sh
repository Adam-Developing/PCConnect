#!/usr/bin/env bash
# =============================================================================
# PCConnect v2 — Self-Hosted Windows .exe Release Helper
#
# Publishes a compiled Windows installer `.exe` directly onto this VPS in
# `<webroot>/downloads/v2/` so connected desktop clients detect the update via
# `GET /v2/meta/discovery` and prompt users: "Would you like to update?"
#
# No GitHub push or Docker rebuild is required. You can also simply upload a
# versioned `.exe` directly into `<webroot>/downloads/v2/` using aaPanel or SCP.
#
# Usage:
#   pcconnect-release --status
#   pcconnect-release /path/to/PCConnect-Setup-5.1.0.exe
#   pcconnect-release /path/to/PCConnect-Setup.exe 5.1.0 "Bug fixes and faster sync"
# =============================================================================

set -euo pipefail

script_path="$(readlink -f "${BASH_SOURCE[0]}")"
repo_root="$(cd "$(dirname "$script_path")/.." && pwd)"
env_file="${ENV_FILE:-$repo_root/deploy/.env}"

if [ "$(id -u)" -ne 0 ]; then
    exec sudo -E "$script_path" "$@"
fi

domain="pcconnect.adamdeveloping.co.uk"
api_port="5080"
if [ -f "$env_file" ]; then
    set -a
    # shellcheck disable=SC1090
    . "$env_file"
    set +a
    domain="${PCCONNECT_DOMAIN:-$domain}"
    api_port="${API_HOST_PORT:-$api_port}"
fi

if [ -n "${WEBROOT:-}" ]; then
    webroot="$WEBROOT"
elif [ -d "/www/wwwroot/pcconnect.adamkhattab.co.uk" ] && [ ! -d "/www/wwwroot/$domain" ]; then
    webroot="/www/wwwroot/pcconnect.adamkhattab.co.uk"
else
    webroot="/www/wwwroot/$domain"
fi

releases_dir="${DESKTOP_RELEASES_DIR:-$webroot/downloads/v2}"
mkdir -p "$releases_dir"
if id -u www >/dev/null 2>&1; then
    chown www:www "$releases_dir"
fi
chmod 755 "$releases_dir"

show_status() {
    echo "==> Self-hosted Windows releases directory: $releases_dir"
    ls -lh "$releases_dir"
    echo
    echo "==> Currently advertised discovery response (http://127.0.0.1:${api_port}/v2/meta/discovery):"
    curl -fsS "http://127.0.0.1:${api_port}/v2/meta/discovery"
    echo
}

if [ "${1:-}" = "--status" ] || [ "${1:-}" = "--check" ] || [ "$#" -eq 0 ]; then
    show_status
    exit 0
fi

if [ "${1:-}" = "-h" ] || [ "${1:-}" = "--help" ]; then
    cat <<'EOF'
Usage:
  pcconnect-release --status
  pcconnect-release <path-to-installer.exe> [version] [notes]

Publishes a Windows .exe installer directly on this server (no GitHub required).
Connected desktop clients check discovery and ask the user if they want to update.
EOF
    exit 0
fi

src_exe="$1"
version="${2:-}"
notes="${3:-}"

if [ ! -f "$src_exe" ]; then
    echo "Error: installer file not found: $src_exe" >&2
    exit 1
fi

base_name="$(basename "$src_exe")"
if [[ ! "$base_name" =~ \.[eE][xX][eE]$ ]]; then
    echo "Error: expected a .exe file, got: $base_name" >&2
    exit 1
fi

dest_exe="$releases_dir/$base_name"
cp -f "$src_exe" "$dest_exe"
chmod 644 "$dest_exe"
if id -u www >/dev/null 2>&1; then
    chown www:www "$dest_exe"
fi

sha256="$(sha256sum "$dest_exe" | awk '{print $1}')"
size_bytes="$(stat -c%s "$dest_exe")"

if [ -n "$version" ] || [ -n "$notes" ]; then
    python3 - "$releases_dir/latest.json" "$base_name" "$version" "$notes" "$sha256" "$size_bytes" <<'PY'
import datetime, json, sys

out_path, file_name, version, notes, sha256, size_bytes = sys.argv[1:7]
payload = {
    "fileName": file_name,
    "sha256": sha256,
    "sizeBytes": int(size_bytes),
    "publishedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(),
}
if version.strip():
    payload["version"] = version.strip()
if notes.strip():
    payload["notes"] = notes.strip()

with open(out_path, "w", encoding="utf-8", newline="\n") as fh:
    json.dump(payload, fh, indent=2)
    fh.write("\n")
PY
    chmod 644 "$releases_dir/latest.json"
    if id -u www >/dev/null 2>&1; then
        chown www:www "$releases_dir/latest.json"
    fi
elif [ -f "$releases_dir/latest.json" ]; then
    echo "==> Removing previous latest.json so the API auto-detects the new .exe version..."
    rm -f "$releases_dir/latest.json"
fi

echo "==> Published $base_name ($size_bytes bytes, sha256=$sha256)"
echo "==> Waiting 6 seconds for API release detector cache refresh..."
sleep 6
show_status
