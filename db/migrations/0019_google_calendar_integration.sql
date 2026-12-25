-- =============================================================================
-- 0019 — Google Calendar integration
--
-- Stores per-user OAuth 2.0 tokens encrypted at rest under the user's envelope
-- DEK (domain-separated AAD), the calendars the user selected to import, and
-- the mapping from (calendar, event, minutes_before) to PCConnect reminders.
-- All tables cascade on users(id) delete for GDPR erasure.
-- =============================================================================

-- migrate:up

CREATE TABLE google_calendar_connections (
  user_id                  bigint        PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
  google_email             varchar(320)  NOT NULL,
  -- AES-256-GCM under the user's DEK: [12B nonce][ciphertext][16B tag].
  refresh_token_ciphertext bytea         NOT NULL,
  access_token_ciphertext  bytea         NULL,
  access_token_expires_at  timestamptz(3) NULL,
  sync_enabled             boolean       NOT NULL DEFAULT true,
  last_synced_at           timestamptz(3) NULL,
  last_sync_error          varchar(500)  NULL,
  connected_at             timestamptz(3) NOT NULL DEFAULT now(),
  updated_at               timestamptz(3) NOT NULL DEFAULT now(),

  CONSTRAINT ck_gcal_refresh_ciphertext CHECK (octet_length(refresh_token_ciphertext) >= 29),
  CONSTRAINT ck_gcal_access_ciphertext  CHECK (access_token_ciphertext IS NULL OR octet_length(access_token_ciphertext) >= 29)
);

CREATE INDEX ix_gcal_connections_sync_due
  ON google_calendar_connections (last_synced_at)
  WHERE sync_enabled = true;

CREATE TABLE google_calendar_selections (
  user_id     bigint       NOT NULL REFERENCES google_calendar_connections(user_id) ON DELETE CASCADE,
  calendar_id varchar(255) NOT NULL,
  summary     varchar(255) NOT NULL,
  time_zone   varchar(64)  NULL,
  is_primary  boolean      NOT NULL DEFAULT false,
  is_selected boolean      NOT NULL DEFAULT true,
  updated_at  timestamptz(3) NOT NULL DEFAULT now(),

  PRIMARY KEY (user_id, calendar_id)
);

CREATE TABLE google_calendar_synced_events (
  id              bigint         GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id         bigint         NOT NULL REFERENCES google_calendar_connections(user_id) ON DELETE CASCADE,
  calendar_id     varchar(255)   NOT NULL,
  google_event_id varchar(512)   NOT NULL,
  minutes_before  integer        NOT NULL,
  event_start_utc timestamptz(3) NOT NULL,
  event_etag      varchar(255)   NULL,
  reminder_id     bigint         NOT NULL REFERENCES reminders(id) ON DELETE CASCADE,
  synced_at       timestamptz(3) NOT NULL DEFAULT now(),

  CONSTRAINT uq_gcal_synced_event UNIQUE (user_id, calendar_id, google_event_id, minutes_before),
  CONSTRAINT uq_gcal_synced_reminder UNIQUE (reminder_id)
);

CREATE INDEX ix_gcal_synced_events_user_window
  ON google_calendar_synced_events (user_id, event_start_utc);

-- migrate:down

DROP TABLE IF EXISTS google_calendar_synced_events;
DROP TABLE IF EXISTS google_calendar_selections;
DROP TABLE IF EXISTS google_calendar_connections;
