-- =============================================================================
-- 0014 — Atomic user and feedback names (First Normal Form)
--
-- Splits non-atomic full-name columns (`users.display_name` and `feedback.name`)
-- into separate atomic `first_name` and `last_name` columns.
-- =============================================================================

-- migrate:up

ALTER TABLE users ADD COLUMN last_name varchar(128) NOT NULL DEFAULT '';
ALTER TABLE users RENAME COLUMN display_name TO first_name;

UPDATE users
   SET last_name = CASE
         WHEN position(' ' in btrim(first_name)) > 0
           THEN left(ltrim(substr(btrim(first_name), position(' ' in btrim(first_name)) + 1)), 128)
         ELSE ''
       END,
       first_name = CASE
         WHEN btrim(first_name) = '' THEN ''
         WHEN position(' ' in btrim(first_name)) > 0
           THEN left(split_part(btrim(first_name), ' ', 1), 128)
         ELSE left(btrim(first_name), 128)
       END;

ALTER TABLE users ALTER COLUMN first_name TYPE varchar(128);

COMMENT ON COLUMN users.first_name IS 'Atomic given name (1NF)';
COMMENT ON COLUMN users.last_name  IS 'Atomic family name / surname (1NF)';

ALTER TABLE feedback ADD COLUMN last_name varchar(128) NOT NULL DEFAULT '';
ALTER TABLE feedback RENAME COLUMN name TO first_name;

UPDATE feedback
   SET last_name = CASE
         WHEN position(' ' in btrim(first_name)) > 0
           THEN left(ltrim(substr(btrim(first_name), position(' ' in btrim(first_name)) + 1)), 128)
         ELSE ''
       END,
       first_name = CASE
         WHEN btrim(first_name) = '' THEN ''
         WHEN position(' ' in btrim(first_name)) > 0
           THEN left(split_part(btrim(first_name), ' ', 1), 128)
         ELSE left(btrim(first_name), 128)
       END;

ALTER TABLE feedback ALTER COLUMN first_name TYPE varchar(128);

-- migrate:down

ALTER TABLE feedback ALTER COLUMN first_name TYPE varchar(255);

UPDATE feedback
   SET first_name = CASE
         WHEN first_name <> '' AND last_name <> '' THEN left(first_name || ' ' || last_name, 255)
         WHEN first_name <> '' THEN first_name
         ELSE last_name
       END;

ALTER TABLE feedback RENAME COLUMN first_name TO name;
ALTER TABLE feedback DROP COLUMN last_name;

ALTER TABLE users ALTER COLUMN first_name TYPE varchar(255);

UPDATE users
   SET first_name = CASE
         WHEN first_name <> '' AND last_name <> '' THEN left(first_name || ' ' || last_name, 255)
         WHEN first_name <> '' THEN first_name
         ELSE last_name
       END;

ALTER TABLE users RENAME COLUMN first_name TO display_name;
ALTER TABLE users DROP COLUMN last_name;
