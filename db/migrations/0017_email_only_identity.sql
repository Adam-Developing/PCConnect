-- =============================================================================
-- 0017 — Email-only account identity (relax legacy username columns)
--
-- Removes uniqueness and NOT NULL constraints on `users.username` and
-- `users.username_normalised` so all v2 services authenticate and register
-- accounts exclusively by email address. Physical column removal follows in
-- contract migration 0018 (`--allow-destructive`).
-- =============================================================================

-- migrate:up

ALTER TABLE users DROP CONSTRAINT IF EXISTS uq_users_username;
ALTER TABLE users ALTER COLUMN username DROP NOT NULL;
ALTER TABLE users ALTER COLUMN username_normalised DROP NOT NULL;

-- migrate:down

UPDATE users
   SET username = COALESCE(NULLIF(username, ''), left(email, 64)),
       username_normalised = COALESCE(NULLIF(username_normalised, ''), left(email_normalised, 64))
 WHERE username IS NULL OR username_normalised IS NULL;

ALTER TABLE users ALTER COLUMN username SET NOT NULL;
ALTER TABLE users ALTER COLUMN username_normalised SET NOT NULL;
ALTER TABLE users ADD CONSTRAINT uq_users_username UNIQUE (username_normalised);
