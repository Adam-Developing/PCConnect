-- =============================================================================
-- 0018 — CONTRACT: drop retired username columns from users
--
-- Runs with `--allow-destructive` after 0017 is active. Leaves `email` /
-- `email_normalised` as the sole human login identifier on `users` (3NF).
-- =============================================================================

-- migrate:up

ALTER TABLE users DROP CONSTRAINT IF EXISTS uq_users_username;
ALTER TABLE users DROP COLUMN IF EXISTS username_normalised;
ALTER TABLE users DROP COLUMN IF EXISTS username;

-- migrate:down

ALTER TABLE users ADD COLUMN username varchar(64) NULL;
ALTER TABLE users ADD COLUMN username_normalised varchar(64) NULL;

UPDATE users
   SET username = left(email, 64),
       username_normalised = left(email_normalised, 64);

ALTER TABLE users ALTER COLUMN username SET NOT NULL;
ALTER TABLE users ALTER COLUMN username_normalised SET NOT NULL;
ALTER TABLE users ADD CONSTRAINT uq_users_username UNIQUE (username_normalised);
