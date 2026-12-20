-- =============================================================================
-- 0015 — Strict Third Normal Form (3NF) and hot-path PostgreSQL index tuning
--
-- 1. Normalises command types and their risk tiers into `command_types` (3NF:
--    eliminates the transitive dependency `commands.id -> command_type -> risk_tier`).
-- 2. Normalises per-device command policies into `device_command_policies`
--    (1NF/3NF/BCNF: replaces `devices.allowed_commands` and
--    `devices.password_required_commands` JSON arrays with atomic relational rows).
-- 3. Replaces redundant and oversized B-tree indexes with covering (`INCLUDE`)
--    and partial indexes tailored to the live query plans.
-- =============================================================================

-- migrate:up

CREATE TABLE command_types (
  code                  text         PRIMARY KEY,
  risk_tier             text         NOT NULL,
  sort_order            smallint     NOT NULL,

  CONSTRAINT ck_command_types_code CHECK (code IN
    ('lock','sleep','signout','hibernate','restart','shutdown')),
  CONSTRAINT ck_command_types_risk CHECK (risk_tier IN ('standard','destructive'))
);

INSERT INTO command_types (code, risk_tier, sort_order) VALUES
  ('lock',      'standard',    1),
  ('sleep',     'standard',    2),
  ('signout',   'destructive', 3),
  ('hibernate', 'destructive', 4),
  ('restart',   'destructive', 5),
  ('shutdown',  'destructive', 6);

ALTER TABLE commands
  ADD CONSTRAINT fk_commands_command_type
  FOREIGN KEY (command_type) REFERENCES command_types(code);

CREATE TABLE device_command_policies (
  device_id             bigint       NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
  command_type          text         NOT NULL REFERENCES command_types(code),
  is_allowed            boolean      NOT NULL DEFAULT true,
  requires_password     boolean      NOT NULL DEFAULT false,

  CONSTRAINT pk_device_command_policies PRIMARY KEY (device_id, command_type),
  CONSTRAINT ck_device_command_policies_coherence CHECK (is_allowed OR NOT requires_password)
);

COMMENT ON TABLE device_command_policies IS
  '3NF per-device command policy: whether each command is accepted and whether it requires confirmation.';

-- Backfill policies for every existing device from the legacy JSONB columns.
-- An empty `allowed_commands` array meant "all six commands allowed".
INSERT INTO device_command_policies (device_id, command_type, is_allowed, requires_password)
SELECT d.id,
       ct.code,
       CASE
         WHEN d.allowed_commands = '[]'::jsonb THEN true
         ELSE d.allowed_commands @> to_jsonb(ct.code)
       END AS is_allowed,
       CASE
         WHEN (d.allowed_commands = '[]'::jsonb OR d.allowed_commands @> to_jsonb(ct.code))
           THEN d.password_required_commands @> to_jsonb(ct.code)
         ELSE false
       END AS requires_password
  FROM devices d
 CROSS JOIN command_types ct;

-- ── Index efficiency tuning ──────────────────────────────────────────────────

-- `pk_reminder_devices (reminder_id, device_id)` already has `reminder_id` as
-- its leading column, making `ix_reminder_devices_reminder (reminder_id)` 100%
-- duplicate storage and write amplification.
DROP INDEX IF EXISTS ix_reminder_devices_reminder;

-- `ix_commands_device_pending` indexed all historical terminal rows forever.
-- Replace with a compact partial index covering only active commands.
DROP INDEX IF EXISTS ix_commands_device_pending;
CREATE INDEX ix_commands_device_active
  ON commands (device_id, expires_at)
  WHERE status IN ('issued','delivered');

-- Cursor pagination in `GET /v2/reminders` filters `user_id` + `deleted_at IS NULL`
-- and orders by `id DESC LIMIT N`.
CREATE INDEX ix_reminders_user_id_desc
  ON reminders (user_id, id DESC)
  WHERE deleted_at IS NULL;

-- Zero-heap Index-Only Scans for CallerResolver on every authenticated request.
CREATE INDEX ix_users_active_auth
  ON users (public_id) INCLUDE (id, status)
  WHERE deleted_at IS NULL;

CREATE INDEX ix_devices_active_auth
  ON devices (public_id, user_id) INCLUDE (id)
  WHERE status = 'active';

-- migrate:down

DROP INDEX IF EXISTS ix_devices_active_auth;
DROP INDEX IF EXISTS ix_users_active_auth;
DROP INDEX IF EXISTS ix_reminders_user_id_desc;

DROP INDEX IF EXISTS ix_commands_device_active;
CREATE INDEX ix_commands_device_pending ON commands (device_id, status, expires_at);

CREATE INDEX ix_reminder_devices_reminder ON reminder_devices (reminder_id);

DROP TABLE IF EXISTS device_command_policies;

ALTER TABLE commands DROP CONSTRAINT IF EXISTS fk_commands_command_type;

DROP TABLE IF EXISTS command_types;
