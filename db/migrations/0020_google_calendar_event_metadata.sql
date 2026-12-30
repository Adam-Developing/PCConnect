-- =============================================================================
-- 0020 — Google Calendar event link and colour metadata
--
-- Stores each Google Calendar's background hex colour and each imported
-- event's direct Google Calendar URL (`htmlLink`) and resolved hex colour so
-- clients can badge imported reminders, render their event colour naturally,
-- and link directly to the source Google Calendar event.
-- =============================================================================

-- migrate:up

ALTER TABLE google_calendar_selections
  ADD COLUMN background_color varchar(16) NULL;

ALTER TABLE google_calendar_synced_events
  ADD COLUMN event_html_link varchar(1024) NULL,
  ADD COLUMN event_color     varchar(16)   NULL;

-- migrate:down

ALTER TABLE google_calendar_synced_events
  DROP COLUMN IF EXISTS event_color,
  DROP COLUMN IF EXISTS event_html_link;

ALTER TABLE google_calendar_selections
  DROP COLUMN IF EXISTS background_color;
