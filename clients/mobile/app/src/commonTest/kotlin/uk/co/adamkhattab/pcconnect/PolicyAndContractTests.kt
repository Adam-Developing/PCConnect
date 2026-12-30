package uk.co.adamkhattab.pcconnect

import kotlinx.coroutines.test.runTest
import kotlinx.datetime.Instant
import kotlinx.datetime.LocalDate
import kotlinx.datetime.LocalTime
import kotlinx.datetime.Month
import kotlinx.datetime.TimeZone
import kotlinx.serialization.json.Json
import uk.co.adamkhattab.pcconnect.data.ApiException
import uk.co.adamkhattab.pcconnect.data.CommandPolicy
import uk.co.adamkhattab.pcconnect.data.CommandTypes
import uk.co.adamkhattab.pcconnect.data.CreateReminderRequest
import uk.co.adamkhattab.pcconnect.data.Device
import uk.co.adamkhattab.pcconnect.data.DevicePresenceEvent
import uk.co.adamkhattab.pcconnect.data.Discovery
import uk.co.adamkhattab.pcconnect.data.ErrorCodes
import uk.co.adamkhattab.pcconnect.data.FallbackPollingPolicy
import uk.co.adamkhattab.pcconnect.data.GoogleCalendarStatus
import uk.co.adamkhattab.pcconnect.data.GoogleCalendarSyncResponse
import uk.co.adamkhattab.pcconnect.data.PasswordVerifier
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.RealtimeEnvelope
import uk.co.adamkhattab.pcconnect.data.Reminder
import uk.co.adamkhattab.pcconnect.data.ReminderOccurrenceResponse
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore
import uk.co.adamkhattab.pcconnect.data.SignalRFrame
import uk.co.adamkhattab.pcconnect.data.SignalRJsonProtocol
import uk.co.adamkhattab.pcconnect.data.ThemeMode
import uk.co.adamkhattab.pcconnect.data.UpdateGoogleCalendarRequest
import uk.co.adamkhattab.pcconnect.data.UpdateReminderOccurrenceRequest
import uk.co.adamkhattab.pcconnect.data.UpdateReminderRequest
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import uk.co.adamkhattab.pcconnect.ui.AppViewModel
import uk.co.adamkhattab.pcconnect.ui.DarkPcPalette
import uk.co.adamkhattab.pcconnect.ui.LightPcPalette
import uk.co.adamkhattab.pcconnect.ui.RepeatKind
import uk.co.adamkhattab.pcconnect.ui.RepeatSpec
import uk.co.adamkhattab.pcconnect.ui.describeRecurrence
import uk.co.adamkhattab.pcconnect.ui.describeRrule
import uk.co.adamkhattab.pcconnect.ui.filterRemindersByQuery
import uk.co.adamkhattab.pcconnect.ui.formatNaturalTime
import uk.co.adamkhattab.pcconnect.ui.hasUnsavedReminderDraftChanges
import uk.co.adamkhattab.pcconnect.ui.isActiveReminder
import uk.co.adamkhattab.pcconnect.ui.occursOn
import uk.co.adamkhattab.pcconnect.ui.parseHexColorOrNull
import uk.co.adamkhattab.pcconnect.ui.resolveIsDarkTheme
import uk.co.adamkhattab.pcconnect.ui.rruleFor
import uk.co.adamkhattab.pcconnect.ui.scheduleSummary
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertIs
import kotlin.test.assertTrue

class FallbackPollingPolicyTest {

    @Test
    fun a_connected_client_does_not_poll_at_all() {
        assertFalse(FallbackPollingPolicy.shouldPoll(socketHealthy = true))
        assertTrue(FallbackPollingPolicy.shouldPoll(socketHealthy = false))
    }

    @Test
    fun the_interval_doubles_up_to_the_cap() {
        val policy = FallbackPollingPolicy()

        assertEquals(5_000L, policy.current)
        policy.nextInterval()
        assertEquals(10_000L, policy.current)
        policy.nextInterval()
        assertEquals(20_000L, policy.current)
        policy.nextInterval()
        assertEquals(30_000L, policy.current)
        policy.nextInterval()
        assertEquals(30_000L, policy.current)
    }

    @Test
    fun reset_returns_to_the_base_interval() {
        val policy = FallbackPollingPolicy()
        policy.nextInterval()
        policy.reset()
        assertEquals(5_000L, policy.current)
    }

    @Test
    fun jitter_stays_within_twenty_percent() {
        assertEquals(12_000L, FallbackPollingPolicy.jitter(10_000, 1.0))
        assertEquals(8_000L, FallbackPollingPolicy.jitter(10_000, -1.0))
        assertEquals(10_000L, FallbackPollingPolicy.jitter(10_000, 0.0))

        repeat(200) {
            val sample = FallbackPollingPolicy.jitter(10_000)
            assertTrue(sample in 8_000..12_000, "jitter out of band: $sample")
        }
    }
}

class VersionGateTest {

    private val discovery = Discovery(
        apiVersion = "2.0.0",
        realtimeUrl = "wss://api.pcconnect.example/rt",
        minimumSupportedClient = mapOf("mobile" to "8.0.0", "desktop" to "5.0.0"),
        recommendedClient = mapOf("mobile" to "8.1.0"),
        legacySunset = mapOf("v1" to null),
        capabilities = listOf("commands.ttl"),
        serverTime = "2026-09-02T09:00:00Z",
    )

    @Test
    fun a_build_below_the_minimum_is_told_to_update() {
        assertTrue(PcConnectApi.isBelowMinimum(discovery, "7.0.3"))
        assertTrue(PcConnectApi.isBelowMinimum(discovery, "7.9.9"))
        assertFalse(PcConnectApi.isBelowMinimum(discovery, "8.0.0"))
        assertFalse(PcConnectApi.isBelowMinimum(discovery, "8.1.0"))
    }

    @Test
    fun version_comparison_handles_differing_lengths() {
        assertTrue(PcConnectApi.compareVersions("8.0", "8.0.1") < 0)
        assertTrue(PcConnectApi.compareVersions("8.1", "8.0.9") > 0)
        assertEquals(0, PcConnectApi.compareVersions("8.0.0", "8.0.0"))
        assertEquals(0, PcConnectApi.compareVersions("8.0.1-debug", "8.0.1"))
        assertTrue(PcConnectApi.compareVersions("8.0.1-debug", "8.0.0") > 0)
        assertTrue(PcConnectApi.compareVersions("8.0.0-debug", "8.1.0") < 0)
    }

    @Test
    fun recommended_update_is_detected_non_forcefully_and_handles_suffixes() {
        assertTrue(PcConnectApi.isUpdateAvailable(discovery, "8.0.0"))
        assertTrue(PcConnectApi.isUpdateAvailable(discovery, "8.0.0-debug"))
        assertFalse(PcConnectApi.isUpdateAvailable(discovery, "8.1.0"))
        assertFalse(PcConnectApi.isUpdateAvailable(discovery, "8.1.0-debug"))
        assertFalse(PcConnectApi.isUpdateAvailable(discovery, "8.2.0"))
        assertEquals("8.1.0", PcConnectApi.recommendedVersion(discovery))
    }

    @Test
    fun download_url_resolution_requires_https() {
        val withUrl = discovery.copy(
            clientDownloadUrls = mapOf("Mobile" to "https://pcconnect.adamdeveloping.co.uk/android"),
        )
        assertEquals(
            "https://pcconnect.adamdeveloping.co.uk/android",
            PcConnectApi.resolveDownloadUrl(withUrl),
        )

        val unsafe = discovery.copy(
            clientDownloadUrls = mapOf("mobile" to "javascript:alert(1)"),
        )
        assertEquals(
            PcConnectApi.DEFAULT_MOBILE_DOWNLOAD_URL,
            PcConnectApi.resolveDownloadUrl(unsafe),
        )
    }

    @Test
    fun dismissed_update_version_survives_sign_out_clear() {
        val tokens = uk.co.adamkhattab.pcconnect.data.TokenStore(
            uk.co.adamkhattab.pcconnect.data.InMemoryKeyValueStorage(),
        )
        tokens.writeRefreshToken("refresh-1")
        tokens.dismissedUpdateVersion = "8.1.0"

        tokens.clear()

        assertEquals(null, tokens.readRefreshToken())
        assertEquals("8.1.0", tokens.dismissedUpdateVersion)
    }

    @Test
    fun ios_itunes_lookup_handles_unreleased_and_newer_store_versions() {
        val unreleased = """{"resultCount":0,"results":[]}"""
        val infoUnreleased = PcConnectApi.parseItunesLookupResponse(unreleased, "8.0.0")
        assertFalse(infoUnreleased.isUpdateAvailable)
        assertEquals("App Store", infoUnreleased.storeName)

        val releasedNewer = """
            {"resultCount":1,"results":[{"version":"8.2.0","trackViewUrl":"https://apps.apple.com/gb/app/pcconnect/id123456"}]}
        """.trimIndent()
        val infoNewer = PcConnectApi.parseItunesLookupResponse(releasedNewer, "8.0.0-debug")
        assertTrue(infoNewer.isUpdateAvailable)
        assertEquals("8.2.0", infoNewer.availableVersion)
        assertEquals("https://apps.apple.com/gb/app/pcconnect/id123456", infoNewer.storeUrl)

        val releasedSame = """
            {"resultCount":1,"results":[{"version":"8.0.0","trackViewUrl":"https://apps.apple.com/gb/app/pcconnect/id123456"}]}
        """.trimIndent()
        assertFalse(PcConnectApi.parseItunesLookupResponse(releasedSame, "8.0.0-debug").isUpdateAvailable)
    }

    @Test
    fun mobile_updates_follow_store_controller_not_server_recommended_version() {
        val serverDiscovery = discovery.copy(
            minimumSupportedClient = mapOf("mobile" to "8.0.0"),
            recommendedClient = mapOf("mobile" to "9.9.9"),
        )
        val noStoreUpdate = StoreUpdateInfo(
            isUpdateAvailable = false,
            storeName = "Google Play",
            storeUrl = "https://play.google.com/store/apps/details?id=com.adamkhattab.pcconnect",
        )

        val none = uk.co.adamkhattab.pcconnect.ui.resolveMobileUpdateState(
            currentVersion = "8.0.0",
            discovery = serverDiscovery,
            storeInfo = noStoreUpdate,
            fallbackStoreName = "Google Play",
            dismissedVersion = null,
        )
        assertFalse(none.isUpdateAvailable)
        assertFalse(none.isUpdateRequired)
        assertEquals(null, none.updateNotice)

        // Google Play reports an update -> non-forceful notice appears.
        val storeUpdate = noStoreUpdate.copy(isUpdateAvailable = true, availableVersion = "8.1.0")
        val available = uk.co.adamkhattab.pcconnect.ui.resolveMobileUpdateState(
            currentVersion = "8.0.0",
            discovery = serverDiscovery,
            storeInfo = storeUpdate,
            fallbackStoreName = "Google Play",
            dismissedVersion = null,
        )
        assertTrue(available.isUpdateAvailable)
        assertTrue(available.updateNotice?.contains("Google Play") == true)
        assertTrue(available.updateNotice?.contains("8.1.0") == true)

        // Dismissed version hides banner while keeping Settings Update action available.
        val dismissed = uk.co.adamkhattab.pcconnect.ui.resolveMobileUpdateState(
            currentVersion = "8.0.0",
            discovery = serverDiscovery,
            storeInfo = storeUpdate,
            fallbackStoreName = "Google Play",
            dismissedVersion = "8.1.0",
        )
        assertTrue(dismissed.isUpdateAvailable)
        assertTrue(dismissed.isUpdateBannerDismissed)
        assertEquals(null, dismissed.updateNotice)

        // Downloaded flexible update overrides dismissal to show Install.
        val downloaded = uk.co.adamkhattab.pcconnect.ui.resolveMobileUpdateState(
            currentVersion = "8.0.0",
            discovery = serverDiscovery,
            storeInfo = storeUpdate.copy(isDownloadedReadyToInstall = true),
            fallbackStoreName = "Google Play",
            dismissedVersion = "8.1.0",
        )
        assertTrue(downloaded.isUpdateDownloaded)
        assertFalse(downloaded.isUpdateBannerDismissed)
        assertTrue(downloaded.updateNotice?.contains("Install") == true)

        // Below minimumSupportedClient still marks update as required.
        val required = uk.co.adamkhattab.pcconnect.ui.resolveMobileUpdateState(
            currentVersion = "8.0.0",
            discovery = serverDiscovery.copy(minimumSupportedClient = mapOf("mobile" to "9.0.0")),
            storeInfo = noStoreUpdate,
            fallbackStoreName = "Google Play",
            dismissedVersion = null,
        )
        assertTrue(required.isUpdateRequired)
    }
}

class CommandVocabularyTest {

    @Test
    fun the_vocabulary_is_exactly_six_types() {
        assertEquals(6, CommandTypes.ALL.size)
        assertEquals(
            setOf("shutdown", "restart", "signout", "lock", "sleep", "hibernate"),
            CommandTypes.ALL.toSet(),
        )
    }

    @Test
    fun destructive_types_are_the_ones_that_end_a_session_or_the_power_state() {
        assertEquals(
            setOf("shutdown", "restart", "signout", "hibernate"),
            CommandTypes.DESTRUCTIVE,
        )
        assertFalse("lock" in CommandTypes.DESTRUCTIVE)
        assertFalse("sleep" in CommandTypes.DESTRUCTIVE)
    }
}

class RecurrenceTest {

    private val wednesday = LocalDate(2026, Month.SEPTEMBER, 2)

    @Test
    fun plain_words_map_onto_RFC_5545_rules() {
        assertEquals(null, rruleFor(RepeatSpec(RepeatKind.Once), wednesday))
        assertEquals("FREQ=WEEKLY", rruleFor(RepeatSpec(RepeatKind.Weekly), wednesday))
        assertEquals("FREQ=MONTHLY", rruleFor(RepeatSpec(RepeatKind.Monthly), wednesday))
    }

    @Test
    fun a_custom_repeat_names_its_days() {
        val monWedFri = RepeatSpec(
            kind = RepeatKind.Custom,
            days = listOf(true, false, true, false, true, false, false),
        )

        assertEquals("FREQ=WEEKLY;BYDAY=MO,WE,FR", rruleFor(monWedFri, wednesday))
        assertEquals(
            "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE,FR",
            rruleFor(monWedFri.copy(intervalWeeks = 2), wednesday),
        )
    }

    @Test
    fun a_custom_repeat_with_no_day_ticked_falls_back_to_the_day_it_starts_on() {
        assertEquals("FREQ=WEEKLY;BYDAY=WE", rruleFor(RepeatSpec(RepeatKind.Custom), wednesday))
    }

    @Test
    fun times_never_enter_the_rule() {
        val rule = rruleFor(
            RepeatSpec(kind = RepeatKind.Custom, days = listOf(true, false, false, false, false, false, false)),
            wednesday,
        )

        assertFalse(rule!!.contains("BYHOUR"))
        assertFalse(rule.contains("BYMINUTE"))
    }

    @Test
    fun a_rule_reads_back_as_the_words_it_was_written_with() {
        assertEquals("Every weekday", describeRrule("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR"))
        assertEquals("Every week", describeRrule("FREQ=WEEKLY"))
        assertEquals("Every month", describeRrule("FREQ=MONTHLY"))
        assertEquals("Every day", describeRrule("FREQ=DAILY"))
        assertEquals(null, describeRrule(null))
    }

    @Test
    fun the_summary_says_what_was_actually_configured() {
        val spec = RepeatSpec(
            kind = RepeatKind.Custom,
            days = listOf(true, true, false, true, false, false, false),
        )

        val summary = scheduleSummary(
            spec = spec,
            date = wednesday,
            times = listOf(LocalTime(10, 30), LocalTime(15, 30)),
            today = wednesday,
        )

        assertEquals(
            "Every Monday, Tuesday and Thursday at 10:30 and 15:30, starting today. Doesn't end.",
            summary,
        )

        val summary12 = scheduleSummary(
            spec = spec,
            date = wednesday,
            times = listOf(LocalTime(10, 30), LocalTime(15, 30)),
            today = wednesday,
            is24Hour = false,
            locale = DisplayLocale.US,
        )

        assertEquals(
            "Every Monday, Tuesday and Thursday at 10:30 AM and 3:30 PM, starting today. Doesn't end.",
            summary12,
        )
        assertEquals("3:30 PM", AppViewModel.formatLocalTime(LocalTime(15, 30), is24Hour = false, locale = DisplayLocale.US))
        assertEquals("15:30", AppViewModel.formatLocalTime(LocalTime(15, 30), is24Hour = true, locale = DisplayLocale.US))
    }

    @Test
    fun a_repeat_with_no_day_chosen_says_so_rather_than_saving_nothing() {
        val summary = scheduleSummary(
            spec = RepeatSpec(kind = RepeatKind.Custom),
            date = wednesday,
            times = listOf(LocalTime(9, 0)),
            today = wednesday,
        )

        assertEquals("Pick at least one day.", summary)
    }
}

class ContractTest {

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun a_server_response_with_an_unknown_field_still_decodes() {
        val payload = """
            {
              "id": "01923f4e-0000-7000-8000-000000000000",
              "body": "Buy milk",
              "dueAt": "2026-12-01T09:00:00Z",
              "dueLocalTime": "09:00",
              "timezone": "Europe/London",
              "isCompleted": false,
              "createdAt": "2026-09-02T09:00:00Z",
              "updatedAt": "2026-09-02T09:00:00Z",
              "somethingAddedLater": 42
            }
        """.trimIndent()

        val reminder = json.decodeFromString<Reminder>(payload)

        assertEquals("Buy milk", reminder.body)
        assertEquals("Europe/London", reminder.timezone)
        assertFalse(reminder.isCompleted)
    }
}

class SignalRJsonProtocolTest {

    @Test
    fun parses_handshake_ping_invocation_and_close_frames() {
        val sep = SignalRJsonProtocol.RECORD_SEPARATOR.toString()
        val raw = listOf(
            "{}",
            """{"type":6}""",
            """{"type":1,"target":"device.presence","arguments":[{"v":1,"id":"evt-1","at":"2026-12-25T12:00:00Z","data":{"deviceId":"dev-1","isOnline":true}}]}""",
            """{"type":7,"error":"Closing"}""",
        ).joinToString(sep) + sep

        val frames = SignalRJsonProtocol.parseFrames(raw)
        assertEquals(4, frames.size)
        assertEquals(SignalRFrame.HandshakeAck, frames[0])
        assertEquals(SignalRFrame.Ping, frames[1])

        val inv = assertIs<SignalRFrame.Invocation>(frames[2])
        assertEquals("device.presence", inv.target)
        val env = Json { ignoreUnknownKeys = true }
            .decodeFromString<RealtimeEnvelope<DevicePresenceEvent>>(inv.arguments.single().toString())
        assertEquals(1, env.version)
        assertEquals("dev-1", env.data.deviceId)
        assertTrue(env.data.isOnline)

        assertEquals(SignalRFrame.Close("Closing"), frames[3])
    }
}

class RecurrenceDescriptionTest {

    @Test
    fun formats_natural_time_in_12_hour_and_24_hour_clocks() {
        assertEquals("2 pm", formatNaturalTime(LocalTime(14, 0), is24Hour = false))
        assertEquals("14:00", formatNaturalTime(LocalTime(14, 0), is24Hour = true))
        assertEquals("2:30 pm", formatNaturalTime(LocalTime(14, 30), is24Hour = false))
        assertEquals("14:30", formatNaturalTime(LocalTime(14, 30), is24Hour = true))
        assertEquals("12 am", formatNaturalTime(LocalTime(0, 0), is24Hour = false))
        assertEquals("00:00", formatNaturalTime(LocalTime(0, 0), is24Hour = true))
        assertEquals("12:10 am", formatNaturalTime(LocalTime(0, 10), is24Hour = false))
        assertEquals("00:10", formatNaturalTime(LocalTime(0, 10), is24Hour = true))
    }

    @Test
    fun describes_weekly_yearly_monthly_daily_and_hourly_recurrences_naturally() {
        val thursday = LocalDate(2026, Month.OCTOBER, 8)
        val time2pm = LocalTime(14, 0)
        val time3pm = LocalTime(15, 0)

        assertEquals("Every Thursday at 2 pm", describeRecurrence("FREQ=WEEKLY;BYDAY=TH", thursday, time2pm, is24Hour = false))
        assertEquals("Every Thursday at 14:00", describeRecurrence("FREQ=WEEKLY;BYDAY=TH", thursday, time2pm, is24Hour = true))
        assertEquals("Every 2 weeks on Thursday at 2 pm", describeRecurrence("FREQ=WEEKLY;INTERVAL=2;BYDAY=TH", thursday, time2pm, is24Hour = false))
        assertEquals("Every weekday at 9 am", describeRecurrence("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", thursday, LocalTime(9, 0), is24Hour = false))
        assertEquals("Every 8 October at 3 pm", describeRecurrence("FREQ=YEARLY", thursday, time3pm, is24Hour = false))
        assertEquals("Every 8 October at 15:00", describeRecurrence("FREQ=YEARLY", thursday, time3pm, is24Hour = true))
        assertEquals("Every month on the 8th at 3 pm", describeRecurrence("FREQ=MONTHLY", thursday, time3pm, is24Hour = false))
        assertEquals("Every month on the 8th at 15:00", describeRecurrence("FREQ=MONTHLY", thursday, time3pm, is24Hour = true))
        assertEquals("Every day at 8 am", describeRecurrence("FREQ=DAILY", thursday, LocalTime(8, 0), is24Hour = false))
        assertEquals("Every 3 days at 8:30 am", describeRecurrence("FREQ=DAILY;INTERVAL=3", thursday, LocalTime(8, 30), is24Hour = false))
        assertEquals("Every hour", describeRecurrence("FREQ=HOURLY", thursday, time2pm, is24Hour = false))
        assertEquals("Every 2 hours", describeRecurrence("FREQ=HOURLY;INTERVAL=2", thursday, time2pm, is24Hour = false))
    }

    @Test
    fun describes_recurrence_from_dueAt_string() {
        assertEquals(
            "Every Thursday at 2 pm",
            describeRecurrence(
                rrule = "FREQ=WEEKLY;BYDAY=TH",
                dueAt = "2026-10-08T14:00:00Z",
                is24Hour = false,
                zone = TimeZone.UTC,
            ),
        )
    }

    @Test
    fun deserializes_reminder_occurrence_response() {
        val json = """
            {
                "id": 42,
                "reminderId": "rem_123",
                "occursAt": "2026-10-08T14:00:00Z",
                "status": "completed",
                "completedAt": "2026-10-08T14:05:00Z",
                "customBody": "Specific meeting topic",
                "effectiveBody": "Specific meeting topic"
            }
        """.trimIndent()
        val parsed = Json { ignoreUnknownKeys = true }.decodeFromString<ReminderOccurrenceResponse>(json)
        assertEquals(42L, parsed.id)
        assertEquals("rem_123", parsed.reminderId)
        assertEquals("completed", parsed.status)
        assertEquals("Specific meeting topic", parsed.customBody)
        assertEquals("Specific meeting topic", parsed.effectiveBody)
    }

    @Test
    fun serializes_update_reminder_occurrence_request() {
        val req = UpdateReminderOccurrenceRequest(
            occursAt = "2026-10-08T14:00:00Z",
            status = "skipped",
            customBody = "Updated text",
        )
        val json = Json.encodeToString(UpdateReminderOccurrenceRequest.serializer(), req)
        assertTrue(json.contains("\"occursAt\":\"2026-10-08T14:00:00Z\""))
        assertTrue(json.contains("\"status\":\"skipped\""))
        assertTrue(json.contains("\"customBody\":\"Updated text\""))
    }

    @Test
    fun serializes_update_reminder_request_omitting_null_clearDeviceIds_and_including_true() {
        val wireJson = Json { explicitNulls = false }

        val regular = UpdateReminderRequest(
            body = "Updated body",
            dueAt = "2026-10-08T14:00:00Z",
            timezone = "Europe/London",
            rrule = "",
        )
        val regularPayload = wireJson.encodeToString(UpdateReminderRequest.serializer(), regular)
        assertFalse(regularPayload.contains("clearDeviceIds"))
        assertTrue(regularPayload.contains("\"rrule\":\"\""))

        val clearing = regular.copy(clearDeviceIds = true)
        val clearingPayload = wireJson.encodeToString(UpdateReminderRequest.serializer(), clearing)
        assertTrue(clearingPayload.contains("\"clearDeviceIds\":true"))
    }

    @Test
    fun active_recurring_reminders_remain_visible_on_device_screen_even_when_series_is_marked_completed() {
        val now = Instant.parse("2026-11-01T15:30:00Z")
        val recurringCompletedToday = Reminder(
            id = "rem-rec-1",
            body = "rhhggd",
            dueAt = "2026-10-28T04:00:00Z",
            dueLocalTime = "04:00",
            timezone = "Europe/London",
            rrule = "FREQ=HOURLY;INTERVAL=21",
            recurrenceUntil = "2027-02-10T23:59:59Z",
            isCompleted = true,
            completedAt = "2026-11-01T04:05:00Z",
            createdAt = "2026-10-28T03:00:00Z",
            updatedAt = "2026-11-01T04:05:00Z",
        )
        assertTrue(recurringCompletedToday.isActiveReminder(now))
        assertFalse(recurringCompletedToday.copy(recurrenceUntil = "2026-10-31T23:59:59Z").isActiveReminder(now))
        assertFalse(recurringCompletedToday.copy(rrule = null, recurrenceUntil = null, isCompleted = true).isActiveReminder(now))
        assertTrue(recurringCompletedToday.copy(rrule = null, recurrenceUntil = null, isCompleted = false).isActiveReminder(now))
    }

    @Test
    fun occurrences_are_sorted_oldest_to_newest_and_hourly_interval_is_respected() {
        val unsorted = listOf(
            ReminderOccurrenceResponse(reminderId = "r1", occursAt = "2026-11-03T07:00:00Z", effectiveBody = "rhhggd"),
            ReminderOccurrenceResponse(reminderId = "r1", occursAt = "2026-10-30T19:00:00Z", effectiveBody = "rhhggd"),
            ReminderOccurrenceResponse(reminderId = "r1", occursAt = "2026-11-01T13:00:00Z", effectiveBody = "rhhggd"),
            ReminderOccurrenceResponse(reminderId = "r1", occursAt = "2026-10-31T16:00:00Z", effectiveBody = "rhhggd"),
            ReminderOccurrenceResponse(reminderId = "r1", occursAt = "2026-11-02T10:00:00Z", effectiveBody = "rhhggd"),
        )

        val sorted = AppViewModel.sortOccurrencesOldestToNewest(unsorted)
        assertEquals(
            listOf(
                "2026-10-30T19:00:00Z",
                "2026-10-31T16:00:00Z",
                "2026-11-01T13:00:00Z",
                "2026-11-02T10:00:00Z",
                "2026-11-03T07:00:00Z",
            ),
            sorted.map { it.occursAt },
        )

        val newestFirst = AppViewModel.sortOccurrences(unsorted, oldestFirst = false)
        assertEquals(
            listOf(
                "2026-11-03T07:00:00Z",
                "2026-11-02T10:00:00Z",
                "2026-11-01T13:00:00Z",
                "2026-10-31T16:00:00Z",
                "2026-10-30T19:00:00Z",
            ),
            newestFirst.map { it.occursAt },
        )

        val reminder = Reminder(
            id = "rem-hourly",
            body = "rhhggd",
            dueAt = "2026-10-28T04:00:00Z",
            dueLocalTime = "04:00",
            timezone = "UTC",
            rrule = "FREQ=HOURLY;INTERVAL=21",
            recurrenceUntil = "2027-02-10T23:59:59Z",
            isCompleted = false,
            createdAt = "2026-10-28T03:00:00Z",
            updatedAt = "2026-10-28T03:00:00Z",
        )
        val generated = AppViewModel.generateLocalOccurrencesFor(
            reminder = reminder,
            now = Instant.parse("2026-11-01T18:00:00Z"),
            zone = TimeZone.UTC,
        )
        assertEquals(10, generated.size)
        assertEquals("2026-11-02T10:00:00Z", generated[0].occursAt)
        assertEquals("2026-11-03T07:00:00Z", generated[1].occursAt)
        assertTrue(
            generated.zipWithNext().all { (older, newer) ->
                Instant.parse(older.occursAt).isBefore(Instant.parse(newer.occursAt))
            },
        )
    }

    @Test
    fun desktop_command_preferences_apply_per_PC_and_take_priority_over_mobile_settings() {
        val officePc = Device(
            id = "pc-office",
            displayName = "OFFICE-PC",
            platform = "windows",
            osVersion = "Windows 11",
            agentVersion = "2.0.0",
            status = "active",
            isOnline = true,
            pairedAt = "2026-10-01T00:00:00Z",
            allowedCommands = listOf("lock", "sleep", "restart", "shutdown"),
            passwordRequiredCommands = listOf("restart", "shutdown"),
        )
        val laptopPc = officePc.copy(
            id = "pc-laptop",
            displayName = "LAPTOP",
            allowedCommands = emptyList(),
            passwordRequiredCommands = listOf("shutdown"),
        )
        val mobileProtected = setOf("hibernate", "lock")

        assertEquals(listOf("lock", "sleep", "restart", "shutdown"), CommandPolicy.availableCommands(officePc))
        assertEquals(CommandTypes.ALL, CommandPolicy.availableCommands(laptopPc))
        assertFalse(CommandPolicy.isCommandAllowed(officePc, "hibernate"))
        assertTrue(CommandPolicy.isCommandAllowed(laptopPc, "hibernate"))
        assertFalse(CommandPolicy.isCommandProtected(officePc, "hibernate", mobileProtected))
        assertTrue(CommandPolicy.isCommandProtected(officePc, "restart", mobileProtected))
        assertFalse(CommandPolicy.isCommandProtected(laptopPc, "restart", mobileProtected))
        assertTrue(CommandPolicy.isCommandProtected(officePc, "lock", mobileProtected))
        assertFalse(CommandPolicy.isCommandProtected(officePc, "sleep", mobileProtected))
    }
}

class ReminderOfflineStoreTest {

    @Test
    fun offline_create_coalesces_edits_and_remaps_local_id_across_queued_mutations_on_flush() = runTest {
        val storage = ReminderOfflineStore.InMemoryStorage()
        val store = ReminderOfflineStore(storage)
        val localId = ReminderOfflineStore.createLocalId()
        val dueIso = "2026-12-25T10:00:00Z"

        val initial = Reminder(
            id = localId,
            body = "Draft gift list",
            dueAt = dueIso,
            dueLocalTime = "10:00",
            timezone = "Europe/London",
            isCompleted = false,
            createdAt = dueIso,
            updatedAt = dueIso,
        )
        store.enqueueCreate(initial, CreateReminderRequest(body = "Draft gift list", dueAt = dueIso, timezone = "Europe/London"))
        assertEquals(1, store.pendingCount)

        val edited = initial.copy(body = "Final gift list", dueAt = "2026-12-25T11:30:00Z", dueLocalTime = "11:30")
        store.enqueueUpdate(
            localId,
            UpdateReminderRequest(body = "Final gift list", dueAt = "2026-12-25T11:30:00Z", timezone = "Europe/London"),
            edited,
        )
        assertEquals(1, store.pendingCount)

        val completed = edited.copy(isCompleted = true, completedAt = "2026-12-25T11:35:00Z")
        store.enqueueComplete(localId, completed = true, occurrenceAt = null, optimistic = completed)
        assertEquals(2, store.pendingCount)

        val reloaded = ReminderOfflineStore(storage)
        assertEquals(2, reloaded.pendingCount)
        assertEquals("Final gift list", reloaded.getReminders().single().body)
        assertTrue(reloaded.getReminders().single().isCompleted)

        val calls = mutableListOf<String>()
        var isOffline = true
        val executor = object : ReminderOfflineStore.MutationExecutor {
            override suspend fun createReminder(request: CreateReminderRequest): Reminder {
                if (isOffline) throw ApiException(0, "network.unavailable", "Offline")
                calls += "create:${request.body}:${request.dueAt}"
                return Reminder(
                    id = "server-uuid-99",
                    body = request.body,
                    dueAt = request.dueAt,
                    dueLocalTime = "11:30",
                    timezone = request.timezone ?: "UTC",
                    isCompleted = false,
                    createdAt = request.dueAt,
                    updatedAt = request.dueAt,
                )
            }

            override suspend fun updateReminder(reminderId: String, request: UpdateReminderRequest): Reminder {
                throw AssertionError("Coalesced edit should not emit separate update")
            }

            override suspend fun completeReminder(reminderId: String, completed: Boolean, occurrenceAt: String?): Reminder {
                calls += "complete:$reminderId:$completed"
                return Reminder(
                    id = reminderId,
                    body = "Final gift list",
                    dueAt = "2026-12-25T11:30:00Z",
                    dueLocalTime = "11:30",
                    timezone = "Europe/London",
                    isCompleted = completed,
                    completedAt = "2026-12-25T11:35:00Z",
                    createdAt = "2026-12-25T11:30:00Z",
                    updatedAt = "2026-12-25T11:35:00Z",
                )
            }

            override suspend fun deleteReminder(reminderId: String, entireSeries: Boolean) {
                calls += "delete:$reminderId:$entireSeries"
            }

            override suspend fun updateReminderOccurrence(
                reminderId: String,
                request: UpdateReminderOccurrenceRequest,
            ): ReminderOccurrenceResponse = ReminderOccurrenceResponse(
                reminderId = reminderId,
                occursAt = request.occursAt,
                effectiveBody = request.customBody ?: "Final gift list",
            )

            override suspend fun deleteReminderOccurrence(reminderId: String, occursAt: String) {
                calls += "delOcc:$reminderId"
            }
        }

        assertFalse(reloaded.flush(executor))
        assertEquals(2, reloaded.pendingCount)

        isOffline = false
        val mapped = mutableListOf<Pair<String, String>>()
        assertTrue(reloaded.flush(executor) { fromId, created -> mapped += fromId to created.id })
        assertFalse(reloaded.hasPendingMutations)
        assertEquals(listOf(localId to "server-uuid-99"), mapped)
        assertEquals(listOf("create:Final gift list:2026-12-25T11:30:00Z", "complete:server-uuid-99:true"), calls)
        assertEquals("server-uuid-99", reloaded.getReminders().single().id)
        assertTrue(reloaded.getReminders().single().isCompleted)
    }

    @Test
    fun deleting_an_unsynced_local_reminder_cancels_its_pending_create() {
        val store = ReminderOfflineStore(ReminderOfflineStore.InMemoryStorage())
        val localId = ReminderOfflineStore.createLocalId()
        val dueIso = "2026-12-26T09:00:00Z"
        val item = Reminder(
            id = localId,
            body = "Temporary offline note",
            dueAt = dueIso,
            dueLocalTime = "09:00",
            timezone = "UTC",
            isCompleted = false,
            createdAt = dueIso,
            updatedAt = dueIso,
        )

        store.enqueueCreate(item, CreateReminderRequest(body = item.body, dueAt = dueIso, timezone = "UTC"))
        assertTrue(store.hasPendingMutations)

        store.enqueueDelete(localId)
        assertFalse(store.hasPendingMutations)
        assertTrue(store.getReminders().isEmpty())
    }
}

class ReminderSearchTest {

    private val zone = TimeZone.UTC
    private val now = Instant.parse("2026-12-23T12:00:00Z")

    private val devices = listOf(
        Device(
            id = "pc-office",
            displayName = "Office Desktop",
            platform = "windows",
            osVersion = "Windows 11",
            agentVersion = "5.0.0",
            status = "active",
            isOnline = true,
            pairedAt = "2026-12-01T00:00:00Z",
            allowedCommands = emptyList(),
            passwordRequiredCommands = emptyList(),
        ),
    )

    private val reminders = listOf(
        Reminder(
            id = "r1",
            body = "Buy milk and eggs",
            dueAt = "2026-12-24T09:00:00Z",
            dueLocalTime = "09:00",
            timezone = "UTC",
            isCompleted = false,
            createdAt = "2026-12-23T08:00:00Z",
            updatedAt = "2026-12-23T08:00:00Z",
            deviceIds = listOf("pc-office"),
        ),
        Reminder(
            id = "r2",
            body = "Submit VAT return",
            dueAt = "2026-12-20T15:00:00Z",
            dueLocalTime = "15:00",
            timezone = "UTC",
            isCompleted = true,
            completedAt = "2026-12-20T16:00:00Z",
            createdAt = "2026-12-19T08:00:00Z",
            updatedAt = "2026-12-20T16:00:00Z",
        ),
        Reminder(
            id = "r3",
            body = "Stand-up meeting",
            dueAt = "2026-12-25T10:00:00Z",
            dueLocalTime = "10:00",
            timezone = "UTC",
            rrule = "FREQ=DAILY",
            isCompleted = false,
            createdAt = "2026-12-23T08:00:00Z",
            updatedAt = "2026-12-23T08:00:00Z",
        ),
    )

    @Test
    fun blank_query_returns_all_reminders() {
        assertEquals(reminders, filterRemindersByQuery(reminders, "   ", devices, true, zone, now))
    }

    @Test
    fun search_matches_body_target_pc_recurrence_and_status_tokens() {
        assertEquals(listOf("r1"), filterRemindersByQuery(reminders, "MILK office", devices, true, zone, now).map { it.id })
        assertEquals(listOf("r2"), filterRemindersByQuery(reminders, "done vat", devices, true, zone, now).map { it.id })
        assertEquals(listOf("r3"), filterRemindersByQuery(reminders, "every day recurring", devices, true, zone, now).map { it.id })
        assertTrue(filterRemindersByQuery(reminders, "no-such-reminder", devices, true, zone, now).isEmpty())
    }
}

class AppLockPasswordVerifierTest {

    @Test
    fun salted_PBKDF2_verifier_validates_exact_password_and_rejects_wrong_or_tampered_inputs() {
        val v1 = PasswordVerifier.create("CorrectHorseBatteryStaple!")
        val v2 = PasswordVerifier.create("CorrectHorseBatteryStaple!")

        assertFalse(v1 == v2)
        assertTrue(PasswordVerifier.verify("CorrectHorseBatteryStaple!", v1))
        assertTrue(PasswordVerifier.verify("CorrectHorseBatteryStaple!", v2))
        assertFalse(PasswordVerifier.verify("WrongPassword123!", v1))
        assertFalse(PasswordVerifier.verify("", v1))
        assertFalse(PasswordVerifier.verify("CorrectHorseBatteryStaple!", ""))
        assertFalse(PasswordVerifier.verify("CorrectHorseBatteryStaple!", "malformed"))
        assertFalse(PasswordVerifier.verify("CorrectHorseBatteryStaple!", "10:bad:base64"))
    }
}

class RecurringOccurrenceUncompleteRegressionTest {

    private val zone = TimeZone.UTC
    private val now = Instant.parse("2026-12-25T03:01:30Z")

    @Test
    fun uncompleting_a_deleted_past_occurrence_on_an_active_series_never_drops_it_on_reload() {
        val activeHourly = Reminder(
            id = "rem-gi-active",
            body = "gi",
            dueAt = "2026-12-25T00:00:00Z",
            dueLocalTime = "00:00",
            timezone = "UTC",
            rrule = "FREQ=HOURLY",
            recurrenceUntil = null,
            isCompleted = false,
            createdAt = "2026-12-25T00:00:00Z",
            updatedAt = "2026-12-25T03:01:30Z",
        )

        val defaultServer = listOf(
            ReminderOccurrenceResponse(id = 43, reminderId = "rem-gi-active", occursAt = "2026-12-25T03:00:00+00:00", status = "completed", effectiveBody = "gi"),
            ReminderOccurrenceResponse(id = 0, reminderId = "rem-gi-active", occursAt = "2026-12-25T04:00:00Z", status = "pending", effectiveBody = "gi"),
        )
        val pastRangeServer = listOf(
            ReminderOccurrenceResponse(id = 0, reminderId = "rem-gi-active", occursAt = "2026-12-25T00:00:00Z", status = "pending", effectiveBody = "gi"),
            ReminderOccurrenceResponse(id = 0, reminderId = "rem-gi-active", occursAt = "2026-12-25T01:00:00Z", status = "pending", effectiveBody = "gi"),
            ReminderOccurrenceResponse(id = 42, reminderId = "rem-gi-active", occursAt = "2026-12-25T02:00:00+00:00", status = "pending", effectiveBody = "gi"),
            ReminderOccurrenceResponse(id = 43, reminderId = "rem-gi-active", occursAt = "2026-12-25T03:00:00+00:00", status = "completed", effectiveBody = "gi"),
        )

        val merged = AppViewModel.mergeOccurrencesForDetail(
            reminder = activeHourly,
            defaultServerList = defaultServer,
            pastRangeServerList = pastRangeServer,
            now = now,
            zone = zone,
        )

        assertEquals(3, merged.size)
        assertTrue(AppViewModel.sameOccurrenceInstant("2026-12-25T02:00:00Z", merged[0].occursAt))
        assertEquals("pending", merged[0].status)
        assertEquals(42L, merged[0].id)
        assertTrue(AppViewModel.sameOccurrenceInstant("2026-12-25T03:00:00Z", merged[1].occursAt))
        assertEquals("completed", merged[1].status)
        assertTrue(AppViewModel.sameOccurrenceInstant("2026-12-25T04:00:00Z", merged[2].occursAt))
    }

    @Test
    fun uncompleting_an_occurrence_on_a_deleted_ended_recurring_series_preserves_it_online_and_offline() {
        val endedHourly = Reminder(
            id = "rem-gi-ended",
            body = "gi",
            dueAt = "2026-12-25T02:00:00Z",
            dueLocalTime = "02:00",
            timezone = "UTC",
            rrule = "FREQ=HOURLY",
            recurrenceUntil = "2026-12-25T03:00:00Z",
            isCompleted = true,
            completedAt = "2026-12-25T03:01:00Z",
            createdAt = "2026-12-25T02:00:00Z",
            updatedAt = "2026-12-25T03:01:00Z",
        )

        val defaultServer = listOf(
            ReminderOccurrenceResponse(id = 51, reminderId = "rem-gi-ended", occursAt = "2026-12-25T03:00:00Z", status = "completed", effectiveBody = "gi"),
        )
        val endedRangeServer = listOf(
            ReminderOccurrenceResponse(id = 50, reminderId = "rem-gi-ended", occursAt = "2026-12-25T02:00:00+00:00", status = "pending", effectiveBody = "gi"),
            ReminderOccurrenceResponse(id = 51, reminderId = "rem-gi-ended", occursAt = "2026-12-25T03:00:00+00:00", status = "completed", effectiveBody = "gi"),
        )

        val merged = AppViewModel.mergeOccurrencesForDetail(
            reminder = endedHourly,
            defaultServerList = defaultServer,
            pastRangeServerList = endedRangeServer,
            now = now,
            zone = zone,
        )

        assertEquals(2, merged.size)
        assertTrue(AppViewModel.sameOccurrenceInstant("2026-12-25T02:00:00Z", merged[0].occursAt))
        assertEquals("pending", merged[0].status)
        assertTrue(AppViewModel.sameOccurrenceInstant("2026-12-25T03:00:00Z", merged[1].occursAt))

        val offlineFallback = AppViewModel.generateLocalOccurrencesFor(endedHourly, now = now, zone = zone)
        assertEquals(listOf("2026-12-25T02:00:00Z", "2026-12-25T03:00:00Z"), offlineFallback.map { it.occursAt })

        val store = ReminderOfflineStore(ReminderOfflineStore.InMemoryStorage())
        store.enqueueDeleteOccurrence("rem-gi-ended", "2026-12-25T02:00:00Z")
        store.enqueueUpdateOccurrence(
            "rem-gi-ended",
            UpdateReminderOccurrenceRequest(occursAt = "2026-12-25T02:00:00+00:00", status = "pending"),
        )
        assertEquals(1, store.pendingCount)
        val overridden = store.applyPendingOccurrenceOverrides(endedHourly, offlineFallback)
        assertEquals("pending", overridden.first().status)
    }
}

class ReminderEditorDraftAndDeleteModeTest {

    private val baseDate = LocalDate(2026, Month.DECEMBER, 25)
    private val baseTime = LocalTime(10, 0)
    private val baseRepeat = RepeatSpec(kind = RepeatKind.Daily)

    @Test
    fun draft_guard_returns_false_when_unchanged_and_true_on_any_edit() {
        assertFalse(hasUnsavedReminderDraftChanges("Take meds", "Take meds", baseDate, baseDate, listOf(baseTime), listOf(baseTime), baseRepeat, baseRepeat, true, true, emptySet(), emptySet()))
        assertTrue(hasUnsavedReminderDraftChanges("Take meds!", "Take meds", baseDate, baseDate, listOf(baseTime), listOf(baseTime), baseRepeat, baseRepeat, true, true, emptySet(), emptySet()))
        assertTrue(hasUnsavedReminderDraftChanges("Take meds", "Take meds", baseDate.plusDays(1), baseDate, listOf(baseTime), listOf(baseTime), baseRepeat, baseRepeat, true, true, emptySet(), emptySet()))
        assertTrue(hasUnsavedReminderDraftChanges("Take meds", "Take meds", baseDate, baseDate, listOf(baseTime, LocalTime(14, 0)), listOf(baseTime), baseRepeat, baseRepeat, true, true, emptySet(), emptySet()))
        assertTrue(hasUnsavedReminderDraftChanges("Take meds", "Take meds", baseDate, baseDate, listOf(baseTime), listOf(baseTime), RepeatSpec(kind = RepeatKind.Weekly), baseRepeat, true, true, emptySet(), emptySet()))
        assertTrue(hasUnsavedReminderDraftChanges("Take meds", "Take meds", baseDate, baseDate, listOf(baseTime), listOf(baseTime), baseRepeat, baseRepeat, false, true, setOf("pc-1"), emptySet()))
    }

    @Test
    fun offline_store_preserves_entireSeries_flag_separately_for_cancel_future_and_full_delete() = runTest {
        val store = ReminderOfflineStore(ReminderOfflineStore.InMemoryStorage())
        val dueIso = "2026-12-25T09:00:00Z"
        val rCancel = Reminder(
            id = "rem-cancel",
            body = "Cancel future",
            dueAt = dueIso,
            dueLocalTime = "09:00",
            timezone = "UTC",
            rrule = "FREQ=DAILY",
            isCompleted = false,
            createdAt = dueIso,
            updatedAt = dueIso,
        )
        val rFull = rCancel.copy(id = "rem-full", body = "Delete whole series")

        store.saveServerReminders(listOf(rCancel, rFull))
        store.enqueueDelete("rem-cancel", optimisticEnded = rCancel.copy(isCompleted = true), entireSeries = false)
        store.enqueueDelete("rem-full", optimisticEnded = null, entireSeries = true)
        assertEquals(listOf("rem-cancel"), store.getReminders().map { it.id })

        val calls = mutableListOf<String>()
        val executor = object : ReminderOfflineStore.MutationExecutor {
            override suspend fun createReminder(request: CreateReminderRequest): Reminder = error("unused")
            override suspend fun updateReminder(reminderId: String, request: UpdateReminderRequest): Reminder = error("unused")
            override suspend fun completeReminder(reminderId: String, completed: Boolean, occurrenceAt: String?): Reminder = error("unused")
            override suspend fun deleteReminder(reminderId: String, entireSeries: Boolean) {
                calls += "$reminderId:$entireSeries"
            }
            override suspend fun updateReminderOccurrence(reminderId: String, request: UpdateReminderOccurrenceRequest): ReminderOccurrenceResponse = error("unused")
            override suspend fun deleteReminderOccurrence(reminderId: String, occursAt: String) = error("unused")
        }

        assertTrue(store.flush(executor))
        assertEquals(listOf("rem-cancel:false", "rem-full:true"), calls)
    }
}

class ThemeModeTest {

    @Test
    fun missing_or_invalid_storage_keys_default_to_System() {
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey(null))
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey(""))
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey("   "))
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey("invalid"))
    }

    @Test
    fun storage_keys_parse_case_insensitively_with_whitespace_trimmed_and_round_trip() {
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey("  SYSTEM "))
        assertEquals(ThemeMode.Light, ThemeMode.fromStorageKey("Light"))
        assertEquals(ThemeMode.Dark, ThemeMode.fromStorageKey(" DARK\n"))

        ThemeMode.entries.forEach { mode ->
            assertEquals(mode, ThemeMode.fromStorageKey(mode.storageKey))
        }
    }

    @Test
    fun resolveIsDarkTheme_handles_all_mode_and_system_combinations() {
        assertFalse(resolveIsDarkTheme(ThemeMode.System, systemInDarkTheme = false))
        assertTrue(resolveIsDarkTheme(ThemeMode.System, systemInDarkTheme = true))
        assertFalse(resolveIsDarkTheme(ThemeMode.Light, systemInDarkTheme = false))
        assertFalse(resolveIsDarkTheme(ThemeMode.Light, systemInDarkTheme = true))
        assertTrue(resolveIsDarkTheme(ThemeMode.Dark, systemInDarkTheme = false))
        assertTrue(resolveIsDarkTheme(ThemeMode.Dark, systemInDarkTheme = true))
    }
}

class PaletteContrastTest {

    private fun contrastRatio(a: Color, b: Color): Float {
        val lumA = a.luminance()
        val lumB = b.luminance()
        val lighter = maxOf(lumA, lumB)
        val darker = minOf(lumA, lumB)
        return (lighter + 0.05f) / (darker + 0.05f)
    }

    private fun assertContrastAtLeast(label: String, fg: Color, bg: Color, minimum: Float) {
        val ratio = contrastRatio(fg, bg)
        assertTrue(ratio >= minimum, "$label contrast ratio $ratio is below $minimum")
    }

    @Test
    fun light_palette_preserves_exact_original_brand_hex_colours() {
        assertEquals(Color(0xFFF8FAFC), LightPcPalette.bg)
        assertEquals(Color(0xFFFFFFFF), LightPcPalette.surface)
        assertEquals(Color(0xFF0F172A), LightPcPalette.ink)
        assertEquals(Color(0xFF2563EB), LightPcPalette.primary)
    }

    @Test
    fun dark_palette_text_and_status_pairs_meet_WCAG_AA_contrast() {
        val p = DarkPcPalette

        listOf("bg" to p.bg, "surface" to p.surface, "track" to p.track).forEach { (surfaceName, bg) ->
            assertContrastAtLeast("ink on $surfaceName", p.ink, bg, 4.5f)
            assertContrastAtLeast("inkSoft on $surfaceName", p.inkSoft, bg, 4.5f)
            assertContrastAtLeast("inkFaint on $surfaceName", p.inkFaint, bg, 4.5f)
        }

        assertContrastAtLeast("ink on surfaceElevated", p.ink, p.surfaceElevated, 4.5f)
        assertContrastAtLeast("onInk on ink", p.onInk, p.ink, 4.5f)
        assertContrastAtLeast("primary on bg", p.primary, p.bg, 4.5f)
        assertContrastAtLeast("primary on surface", p.primary, p.surface, 4.5f)
        assertContrastAtLeast("primary on primaryTint", p.primary, p.primaryTint, 4.5f)
        assertContrastAtLeast("primary on track", p.primary, p.track, 4.5f)
        assertContrastAtLeast("onlineInk on onlineBg", p.onlineInk, p.onlineBg, 4.5f)
        assertContrastAtLeast("onlineInk on surface", p.onlineInk, p.surface, 4.5f)
        assertContrastAtLeast("dangerInk on dangerBg", p.dangerInk, p.dangerBg, 4.5f)
        assertContrastAtLeast("dangerInk on surface", p.dangerInk, p.surface, 4.5f)
        assertContrastAtLeast("dangerInk on bg", p.dangerInk, p.bg, 4.5f)
        assertContrastAtLeast("warnInk on warnBg", p.warnInk, p.warnBg, 4.5f)
        assertContrastAtLeast("warnInk on surface", p.warnInk, p.surface, 4.5f)
        assertContrastAtLeast("snackbarInk on snackbarBg", p.snackbarInk, p.snackbarBg, 4.5f)
        assertContrastAtLeast("snackbarAction on snackbarBg", p.snackbarAction, p.snackbarBg, 4.5f)
        assertContrastAtLeast("white on primary", Color.White, p.primary, 3.0f)
        assertContrastAtLeast("white on danger", Color.White, p.danger, 3.0f)
    }
}

class GoogleCalendarContractTest {

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun decodes_google_calendar_status_and_sync_response_and_encodes_update_request() {
        val statusPayload = """
            {
              "isConfigured": true,
              "isConnected": true,
              "googleEmail": "adam@example.com",
              "syncEnabled": true,
              "connectedAt": "2026-12-25T10:00:00Z",
              "lastSyncedAt": "2026-12-25T16:00:00Z",
              "lastSyncError": null,
              "importedReminderCount": 2,
              "calendars": [
                {
                  "id": "primary",
                  "summary": "Personal",
                  "timeZone": "Europe/London",
                  "isPrimary": true,
                  "isSelected": true
                }
              ],
              "futureField": "ignored"
            }
        """.trimIndent()

        val status = json.decodeFromString<GoogleCalendarStatus>(statusPayload)
        assertTrue(status.isConfigured)
        assertTrue(status.isConnected)
        assertEquals("adam@example.com", status.googleEmail)
        assertEquals(2, status.importedReminderCount)
        assertEquals("Personal", status.calendars.single().summary)

        val syncPayload = """
            {
              "created": 1,
              "updated": 1,
              "removed": 0,
              "syncedAt": "2026-12-25T16:05:00Z",
              "status": $statusPayload
            }
        """.trimIndent()

        val sync = json.decodeFromString<GoogleCalendarSyncResponse>(syncPayload)
        assertEquals(1, sync.created)
        assertEquals(1, sync.updated)
        assertTrue(sync.status.isConnected)

        val updateJson = Json { explicitNulls = false }.encodeToString(
            UpdateGoogleCalendarRequest.serializer(),
            UpdateGoogleCalendarRequest(selectedCalendarIds = listOf("primary")),
        )
        assertTrue(updateJson.contains("\"selectedCalendarIds\":[\"primary\"]"))
        assertFalse(updateJson.contains("syncEnabled"))
    }

    @Test
    fun decodes_reminder_google_calendar_metadata_and_parses_hex_colors() {
        val payload = """
            {
              "id": "rem-gcal-1",
              "body": "Design Review",
              "dueAt": "2026-12-29T10:00:00Z",
              "dueLocalTime": "10:00",
              "timezone": "Europe/London",
              "isCompleted": false,
              "createdAt": "2026-12-29T09:00:00Z",
              "updatedAt": "2026-12-29T09:00:00Z",
              "source": "google_calendar",
              "externalUrl": "https://calendar.google.com/calendar/event?eid=123",
              "colorHex": "#0B8043"
            }
        """.trimIndent()

        val reminder = json.decodeFromString<Reminder>(payload)
        assertTrue(reminder.isFromGoogleCalendar)
        assertEquals("https://calendar.google.com/calendar/event?eid=123", reminder.externalUrl)
        assertEquals("#0B8043", reminder.colorHex)

        assertEquals(Color(0xFF0B8043), parseHexColorOrNull("#0B8043"))
        assertEquals(Color(0xFFAABBCC), parseHexColorOrNull("#abc"))
        assertEquals(null, parseHexColorOrNull("invalid"))

        assertEquals(
            listOf("rem-gcal-1"),
            filterRemindersByQuery(listOf(reminder), "google calendar", emptyList(), true, TimeZone.UTC, Instant.parse("2026-12-29T08:00:00Z")).map { it.id },
        )
    }

    @Test
    fun monthly_bymonthday_and_ordinal_byday_rules_match_and_describe() {
        val start = LocalDate(2026, Month.OCTOBER, 1)
        assertTrue(occursOn("FREQ=MONTHLY;BYMONTHDAY=15", start, LocalDate(2026, Month.OCTOBER, 15)))
        assertFalse(occursOn("FREQ=MONTHLY;BYMONTHDAY=15", start, LocalDate(2026, Month.OCTOBER, 16)))
        assertTrue(occursOn("FREQ=MONTHLY;BYDAY=2TU", start, LocalDate(2026, Month.OCTOBER, 13)))
        assertFalse(occursOn("FREQ=MONTHLY;BYDAY=2TU", start, LocalDate(2026, Month.OCTOBER, 20)))
        assertTrue(occursOn("FREQ=MONTHLY;BYDAY=-1FR", start, LocalDate(2026, Month.OCTOBER, 30)))
        assertFalse(occursOn("FREQ=MONTHLY;BYDAY=-1FR", start, LocalDate(2026, Month.OCTOBER, 23)))

        assertTrue(describeRecurrence("FREQ=MONTHLY;BYDAY=2TU", LocalDate(2026, Month.OCTOBER, 13), LocalTime(9, 0), is24Hour = true)?.contains("2nd Tuesday") == true)
        assertTrue(describeRecurrence("FREQ=MONTHLY;BYDAY=-1FR", LocalDate(2026, Month.OCTOBER, 30), LocalTime(9, 0), is24Hour = true)?.contains("last Friday") == true)
    }
}

class StepUpEscalationTest {

    @Test
    fun escalates_unconfirmed_command_to_step_up_prompt_when_server_requires_confirmation() {
        val stepUpRequired = ApiException(403, ErrorCodes.STEP_UP_REQUIRED, "Confirm")
        val stepUpInvalid = ApiException(403, ErrorCodes.STEP_UP_INVALID, "Invalid")
        val forbidden = ApiException(403, ErrorCodes.COMMAND_TYPE_NOT_ALLOWED, "Disabled")

        assertTrue(stepUpRequired.isStepUpRequired)
        assertTrue(AppViewModel.shouldEscalateCommandToStepUp(stepUpRequired, attemptedToken = null))
        assertFalse(AppViewModel.shouldEscalateCommandToStepUp(stepUpRequired, attemptedToken = "tok-1"))
        assertFalse(AppViewModel.shouldEscalateCommandToStepUp(stepUpInvalid, attemptedToken = null))
        assertFalse(AppViewModel.shouldEscalateCommandToStepUp(forbidden, attemptedToken = null))
    }

    @Test
    fun formatLogTime_prefixes_today_yesterday_and_older_dates() {
        val zone = TimeZone.UTC
        val today = LocalDate(2026, Month.DECEMBER, 25)

        assertEquals(
            "Today 15:32",
            AppViewModel.formatLogTime("2026-12-25T15:32:00Z", is24Hour = true, zone = zone, locale = DisplayLocale.UK, today = today),
        )
        assertEquals(
            "Today 3:32 PM",
            AppViewModel.formatLogTime("2026-12-25T15:32:00Z", is24Hour = false, zone = zone, locale = DisplayLocale.US, today = today),
        )
        assertEquals(
            "Yesterday 23:10",
            AppViewModel.formatLogTime("2026-12-24T23:10:00Z", is24Hour = true, zone = zone, locale = DisplayLocale.UK, today = today),
        )
        val older = AppViewModel.formatLogTime("2026-12-23T01:16:00Z", is24Hour = true, zone = zone, locale = DisplayLocale.UK, today = today)
        assertTrue(older.endsWith("01:16") && !older.startsWith("Today") && !older.startsWith("Yesterday"), "Got: $older")
    }
}
