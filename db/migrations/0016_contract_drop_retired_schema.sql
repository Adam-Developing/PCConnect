-- =============================================================================
-- 0016 — CONTRACT: remove retired passkey tables and non-3NF redundant columns
--
-- Runs with `--allow-destructive` after 0015 is active:
--   1. Drops unused WebAuthn/passkey tables (`webauthn_challenges`, `webauthn_credentials`).
--   2. Drops non-atomic JSON array columns (`devices.allowed_commands`,
--      `devices.password_required_commands`) superseded by `device_command_policies`.
--   3. Drops transitively dependent `commands.risk_tier` superseded by `command_types`.
-- =============================================================================

-- migrate:up

DROP TABLE IF EXISTS webauthn_challenges;
DROP TABLE IF EXISTS webauthn_credentials;

ALTER TABLE devices DROP CONSTRAINT IF EXISTS ck_devices_password_requires_allowed;
ALTER TABLE devices DROP CONSTRAINT IF EXISTS ck_devices_password_required;
ALTER TABLE devices DROP CONSTRAINT IF EXISTS ck_devices_allowed;
ALTER TABLE devices DROP COLUMN IF EXISTS password_required_commands;
ALTER TABLE devices DROP COLUMN IF EXISTS allowed_commands;

ALTER TABLE commands DROP CONSTRAINT IF EXISTS ck_commands_risk;
ALTER TABLE commands DROP COLUMN IF EXISTS risk_tier;

-- migrate:down

ALTER TABLE commands
  ADD COLUMN risk_tier text NOT NULL DEFAULT 'standard',
  ADD CONSTRAINT ck_commands_risk CHECK (risk_tier IN ('standard','destructive'));

UPDATE commands c
   SET risk_tier = ct.risk_tier
  FROM command_types ct
 WHERE ct.code = c.command_type;

ALTER TABLE devices
  ADD COLUMN allowed_commands jsonb NOT NULL DEFAULT '["shutdown","restart","signout","lock","sleep","hibernate"]'::jsonb,
  ADD COLUMN password_required_commands jsonb NOT NULL DEFAULT '["shutdown","restart","signout","hibernate"]'::jsonb,
  ADD CONSTRAINT ck_devices_allowed CHECK (jsonb_typeof(allowed_commands) = 'array'),
  ADD CONSTRAINT ck_devices_password_required CHECK (jsonb_typeof(password_required_commands) = 'array');

UPDATE devices d
   SET allowed_commands = COALESCE((
         SELECT jsonb_agg(p.command_type ORDER BY p.command_type)
           FROM device_command_policies p
          WHERE p.device_id = d.id AND p.is_allowed
       ), '[]'::jsonb),
       password_required_commands = COALESCE((
         SELECT jsonb_agg(p.command_type ORDER BY p.command_type)
           FROM device_command_policies p
          WHERE p.device_id = d.id AND p.requires_password
       ), '[]'::jsonb);

ALTER TABLE devices ADD CONSTRAINT ck_devices_password_requires_allowed CHECK (
  allowed_commands = '[]'::jsonb OR password_required_commands <@ allowed_commands
);

CREATE TABLE webauthn_credentials (
  id                    bigint       GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  public_id             uuid         NOT NULL DEFAULT uuidv7(),
  user_id               bigint       NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  credential_id         bytea        NOT NULL,
  public_key_cose       bytea        NOT NULL,
  signature_counter     bigint       NOT NULL DEFAULT 0,
  aaguid                uuid         NULL,
  transports            text         NOT NULL DEFAULT '',
  is_backup_eligible    boolean      NOT NULL DEFAULT false,
  is_uv_capable         boolean      NOT NULL DEFAULT true,
  display_name          varchar(128) NOT NULL DEFAULT '',
  created_at            timestamptz(3) NOT NULL DEFAULT now(),
  last_used_at          timestamptz(3) NULL,
  revoked_at            timestamptz(3) NULL,
  CONSTRAINT uq_webauthn_credential_id UNIQUE (credential_id),
  CONSTRAINT uq_webauthn_public_id     UNIQUE (public_id)
);

CREATE INDEX ix_webauthn_user ON webauthn_credentials (user_id) WHERE revoked_at IS NULL;

CREATE TABLE webauthn_challenges (
  id                    bigint       GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  challenge             bytea        NOT NULL,
  ceremony              text         NOT NULL,
  user_id               bigint       NULL REFERENCES users(id) ON DELETE CASCADE,
  expires_at            timestamptz(3) NOT NULL,
  consumed_at           timestamptz(3) NULL,
  created_at            timestamptz(3) NOT NULL DEFAULT now(),
  CONSTRAINT uq_webauthn_challenge UNIQUE (challenge),
  CONSTRAINT ck_webauthn_ceremony  CHECK (ceremony IN ('registration','authentication','step_up'))
);

CREATE INDEX ix_webauthn_challenges_expiry ON webauthn_challenges (expires_at);
