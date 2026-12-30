#!/usr/bin/env bash
# =============================================================================
# PCConnect v2 — Pull Latest Code from GitHub & Redeploy on VPS
#
# Installed globally via symlink at /usr/local/bin/pcconnect-update so you can
# simply run `pcconnect-update` from anywhere on the server.
#
# Usage:
#   pcconnect-update                  # Fetch origin/main, reset cleanly & deploy
#   pcconnect-update --status         # Check current commit vs GitHub (no deploy)
#   pcconnect-update --branch <name>  # Update from a specific branch
# =============================================================================

set -euo pipefail

script_path="$(readlink -f "${BASH_SOURCE[0]}")"
repo_root="$(cd "$(dirname "$script_path")/.." && pwd)"
branch="${PCCONNECT_GIT_BRANCH:-main}"
status_only=0

while [ "$#" -gt 0 ]; do
    case "$1" in
        --status|--check)
            status_only=1
            shift
            ;;
        --branch)
            if [ "$#" -lt 2 ]; then
                echo "Missing branch name after --branch" >&2
                exit 1
            fi
            branch="$2"
            shift 2
            ;;
        -h|--help)
            cat <<'EOF'
Usage: pcconnect-update [options]

Options:
  --status, --check   Fetch from GitHub and show pending commits without deploying
  --branch <name>     Deploy a specific branch (default: main)
  -h, --help          Show this help message
EOF
            exit 0
            ;;
        *)
            echo "Unknown argument: $1 (try --help)" >&2
            exit 1
            ;;
    esac
done

if [ "$(id -u)" -ne 0 ]; then
    if [ "$status_only" -eq 1 ]; then
        exec sudo -E "$script_path" --status --branch "$branch"
    else
        exec sudo -E "$script_path" --branch "$branch"
    fi
fi

if [ ! -d "$repo_root/.git" ]; then
    echo "Error: $repo_root is not a git repository." >&2
    exit 1
fi

if ! git config --global --get-all safe.directory 2>/dev/null | grep -Fxq "$repo_root"; then
    git config --global --add safe.directory "$repo_root"
fi

env_file="${ENV_FILE:-$repo_root/deploy/.env}"
backup_env="/srv/pcconnect/.env.deploy-backup"

if [ ! -f "$env_file" ] && [ -f "$backup_env" ]; then
    echo "==> Restoring missing $env_file from $backup_env ..."
    cp -a "$backup_env" "$env_file"
    chmod 600 "$env_file"
fi

if [ ! -f "$env_file" ]; then
    echo "Error: missing $env_file (and no backup at $backup_env)." >&2
    exit 1
fi

echo "==> Fetching latest commits from GitHub (origin/$branch)..."
git -C "$repo_root" fetch --prune origin "$branch"

before_sha="$(git -C "$repo_root" rev-parse --short HEAD 2>/dev/null || echo unknown)"
after_sha="$(git -C "$repo_root" rev-parse --short "origin/$branch")"
pending_count="$(git -C "$repo_root" rev-list --count "HEAD..origin/$branch" 2>/dev/null || echo 1)"

echo "    Current commit: $before_sha"
echo "    GitHub commit:  $after_sha ($branch)"

if [ "$pending_count" -gt 0 ]; then
    echo "==> Pending commits:"
    git -C "$repo_root" log --oneline "HEAD..origin/$branch"
else
    echo "==> Already at latest GitHub commit ($after_sha)."
fi

if [ "$status_only" -eq 1 ]; then
    exit 0
fi

echo "==> Backing up $env_file to $backup_env ..."
mkdir -p "$(dirname "$backup_env")"
cp -a "$env_file" "$backup_env"
chmod 600 "$backup_env" "$env_file"

echo "==> Updating working tree to origin/$branch ($after_sha)..."
git -C "$repo_root" checkout -f -B "$branch" "origin/$branch"
git -C "$repo_root" reset --hard "origin/$branch"

if [ ! -f "$env_file" ]; then
    echo "==> Restoring $env_file from $backup_env after checkout..."
    cp -a "$backup_env" "$env_file"
fi
chmod 600 "$env_file"

chmod +x "$repo_root/deploy/deploy-aapanel.sh" "$repo_root/deploy/update-from-github.sh"
if [ -f "$repo_root/deploy/release-desktop-exe.sh" ]; then
    chmod +x "$repo_root/deploy/release-desktop-exe.sh"
    ln -sf "$repo_root/deploy/release-desktop-exe.sh" /usr/local/bin/pcconnect-release
fi
if [ "$(readlink -f /usr/local/bin/pcconnect-update 2>/dev/null || true)" != "$repo_root/deploy/update-from-github.sh" ]; then
    ln -sf "$repo_root/deploy/update-from-github.sh" /usr/local/bin/pcconnect-update
fi

echo "==> Running deploy-aapanel.sh (DEPLOY_MODE=${DEPLOY_MODE:-staging})..."
DEPLOY_MODE="${DEPLOY_MODE:-staging}" ENV_FILE="$env_file" "$repo_root/deploy/deploy-aapanel.sh"

echo
echo "==> PCConnect updated successfully: $before_sha -> $after_sha"
echo "    Latest commit: $(git -C "$repo_root" log -1 --oneline)"
docker compose -f "$repo_root/deploy/docker-compose.yml" --env-file "$env_file" ps
