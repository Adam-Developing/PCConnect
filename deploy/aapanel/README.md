# Deploying PCConnect v2 on aaPanel (`pcconnect.adamdeveloping.co.uk`)

This folder contains the Nginx configuration and deployment workflow for hosting **PCConnect v2** on an aaPanel server where aaPanel Nginx manages ports `80` and `443`.

## Architecture on the VPS

1. **aaPanel Apache (`:80` / `:443`)**:
   - Terminates TLS behind Cloudflare using certificates managed by aaPanel.
   - **Staging Coexistence Mode (`DEPLOY_MODE=staging`, default)**:
     - Keeps `/` and `/api/*` untouched on the existing v1 PHP + MySQL stack so existing installed users are unaffected.
     - Serves the revamped v2 static website at `https://pcconnect.adamdeveloping.co.uk/staging/`.
     - Proxies `/v2/*`, `/rt` (SignalR WebSockets), and `/.well-known/jwks.json` to `http://127.0.0.1:5080`.
   - **Full Cutover Mode (`DEPLOY_MODE=cutover`, when ready)**:
     - Promotes `site/` to `/` and proxies `/api/*` and `/legacy/*` to the v2 compatibility shim.
2. **Docker Compose (`deploy/docker-compose.yml`)**:
   - Runs `postgres` (PostgreSQL 18), `valkey` (Valkey 8), `migrate`, `api`, `worker`, and `backup`.
   - `postgres` binds strictly to loopback (`127.0.0.1:5432:5432`) so it can also be viewed inside aaPanel's **Databases -> PgSQL** tab while remaining unreachable from the internet; `valkey` publishes zero ports.
   - `api` binds solely to loopback (`127.0.0.1:5080:8080`) and connects outbound over HTTPS to `api.resend.com` (Resend transactional email) and `api.pwnedpasswords.com` (k-anonymity breach checks).
   - `caddy` is placed behind `profiles: ["standalone-caddy"]` so it does not conflict with aaPanel.

---

## Step 1 - Configure the Website in aaPanel

1. Open **aaPanel -> Website -> Add site** (or select existing `pcconnect.adamdeveloping.co.uk`):
   - **Domain**: `pcconnect.adamdeveloping.co.uk`
   - **Root directory**: `/www/wwwroot/pcconnect.adamdeveloping.co.uk`
   - **PHP Version**: **Pure Static** (`PHP-00`, as the v2 website uses zero PHP and v1 client `.php` endpoints under `/api/*` are handled by the .NET compatibility shim)
   - **SSL**: Enable Let's Encrypt certificate and turn on **Force HTTPS**.
2. In **Resend** (`https://resend.com/domains`), verify `adamdeveloping.co.uk` (SPF + DKIM DNS records) so `PCConnect <pcconnect@adamdeveloping.co.uk>` is authorised to send password-reset and email-verification messages.

---

## Step 2 - Prepare `deploy/.env` on the VPS

Clone the repository onto the VPS (for example `/opt/pcconnect`) and create `deploy/.env`:

```bash
cd /opt/pcconnect
cp deploy/.env.example deploy/.env
chmod 600 deploy/.env
./deploy/env/generate-secrets.sh
```

Paste the generated secrets (`POSTGRES_PASSWORD`, `KEK_KEY_K1`, `JWT_PRIVATE_KEY_PEM`, `BACKUP_AGE_RECIPIENT`) into `deploy/.env` (and save `KEK_KEY_K1`, `JWT_PRIVATE_KEY_PEM`, and the offline `age` private key in your password manager), then set your Resend key:

```dotenv
PCCONNECT_DOMAIN=pcconnect.adamdeveloping.co.uk
API_HOST_PORT=5080
RESEND_API_KEY=<your-resend-api-key>
RESEND_FROM="PCConnect <pcconnect@adamdeveloping.co.uk>"
RESEND_REPLY_TO=pcconnect@adamdeveloping.co.uk
```

Once you sign your release Android app (`com.adamkhattab.pcconnect`), also update:
- `ANDROID_APK_KEY_HASH=android:apk-key-hash:<base64url-sha256>` in `deploy/.env`
- `sha256_cert_fingerprints` in `site/.well-known/assetlinks.json`

---

## Step 3 - Deploy Backend, Static Site, and Nginx Rules

Run the aaPanel deployment script on the VPS:

```bash
sudo ./deploy/deploy-aapanel.sh
```

This script:
- Creates `/srv/pcconnect/postgres` and `/srv/pcconnect/backups` with strict permissions.
- Builds and starts the Docker Compose services and waits for `http://127.0.0.1:5080/readyz`.
- Archives any existing PHP files in `/www/wwwroot/pcconnect.adamdeveloping.co.uk` to `/srv/pcconnect/legacy-webroot-backup-<timestamp>`, deploys `site/`, and preserves `/downloads/` and `/images/`.
- Installs `deploy/aapanel/pcconnect.adamdeveloping.co.uk.rewrite.conf` into `/www/server/panel/vhost/rewrite/pcconnect.adamdeveloping.co.uk.conf`, validates with `nginx -t`, and reloads Nginx.

---

## Step 4 - Migrate Legacy MySQL Data to PostgreSQL (When Ready)

The migration tool (`PCConnect.LegacyMigrator` / `pcconnect-import`) is idempotent and always supports a zero-write dry run before live execution.

### Option A - Run directly on the VPS

```bash
export LEGACY_MYSQL_CS="Server=127.0.0.1;Port=3306;Database=pcconnect_db;User ID=pcconnect_user;Password=...;"
./tools/migrate-legacy-db.sh --dry-run
./tools/migrate-legacy-db.sh --execute
```

### Option B - Run from Windows over an SSH port-forwarding tunnel

```powershell
$env:LEGACY_MYSQL_CS = "Server=127.0.0.1;Port=13306;Database=pcconnect_db;User ID=pcconnect_user;Password=...;"
$env:TARGET_PG_CS    = "Host=127.0.0.1;Port=15432;Database=pcconnect;Username=pcconnect;Password=...;"
$env:PCCONNECT_KEK__CURRENTKEKID = "k1"
$env:PCCONNECT_KEK__KEYS__k1     = "<KEK_KEY_K1 from deploy/.env>"

.\tools\migrate-legacy-db.ps1 -SshHost steak-burger-chips-ssh.adamkhattab.co.uk -DryRun
.\tools\migrate-legacy-db.ps1 -SshHost steak-burger-chips-ssh.adamkhattab.co.uk -Execute
```

After running `--execute`, review any quarantined rows with:

```bash
./tools/migrate-legacy-db.sh --exceptions
```
