package uk.co.adamkhattab.pcconnect

import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.co.adamkhattab.pcconnect.data.ApiException
import uk.co.adamkhattab.pcconnect.data.CommandPolicy
import uk.co.adamkhattab.pcconnect.data.CommandTypes
import uk.co.adamkhattab.pcconnect.data.CreateReminderRequest
import uk.co.adamkhattab.pcconnect.data.Device
import uk.co.adamkhattab.pcconnect.data.Discovery
import uk.co.adamkhattab.pcconnect.data.FallbackPollingPolicy
import uk.co.adamkhattab.pcconnect.data.GoogleCalendarStatus
import uk.co.adamkhattab.pcconnect.data.GoogleCalendarSyncResponse
import uk.co.adamkhattab.pcconnect.data.PasswordVerifier
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.Reminder
import uk.co.adamkhattab.pcconnect.data.ReminderOccurrenceResponse
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore
import uk.co.adamkhattab.pcconnect.data.UpdateGoogleCalendarRequest
import uk.co.adamkhattab.pcconnect.data.UpdateReminderOccurrenceRequest
import uk.co.adamkhattab.pcconnect.data.UpdateReminderRequest
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import uk.co.adamkhattab.pcconnect.data.ThemeMode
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
import uk.co.adamkhattab.pcconnect.ui.resolveIsDarkTheme
import uk.co.adamkhattab.pcconnect.ui.rruleFor
import uk.co.adamkhattab.pcconnect.ui.scheduleSummary
import java.time.Instant
import java.time.LocalDate
import java.time.LocalTime
import java.time.ZoneId

class FallbackPollingPolicyTest {

    @Test
    fun `a connected client does not poll at all`() {
        assertFalse(FallbackPollingPolicy.shouldPoll(socketHealthy = true))
        assertTrue(FallbackPollingPolicy.shouldPoll(socketHealthy = false))
    }

    @Test
    fun `the interval doubles up to the cap`() {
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
    fun `reset returns to the base interval`() {
        val policy = FallbackPollingPolicy()
        policy.nextInterval()
        policy.reset()
        assertEquals(5_000L, policy.current)
    }

    @Test
    fun `jitter stays within twenty percent`() {
        // Without this a server restart makes every client reconnect on the same
        // tick, which is a self-inflicted thundering herd (05 section 5).
        assertEquals(12_000L, FallbackPollingPolicy.jitter(10_000, 1.0))
        assertEquals(8_000L, FallbackPollingPolicy.jitter(10_000, -1.0))
        assertEquals(10_000L, FallbackPollingPolicy.jitter(10_000, 0.0))

        repeat(200) {
            val sample = FallbackPollingPolicy.jitter(10_000)
            assertTrue("jitter out of band: $sample", sample in 8_000..12_000)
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
    fun `a build below the minimum is told to update`() {
        // This is the lever that eventually lets the legacy endpoints be
        // switched off (04 section 2).
        assertTrue(PcConnectApi.isBelowMinimum(discovery, "7.0.3"))
        assertTrue(PcConnectApi.isBelowMinimum(discovery, "7.9.9"))
        assertFalse(PcConnectApi.isBelowMinimum(discovery, "8.0.0"))
        assertFalse(PcConnectApi.isBelowMinimum(discovery, "8.1.0"))
    }

    @Test
    fun `version comparison handles differing lengths`() {
        assertTrue(PcConnectApi.compareVersions("8.0", "8.0.1") < 0)
        assertTrue(PcConnectApi.compareVersions("8.1", "8.0.9") > 0)
        assertEquals(0, PcConnectApi.compareVersions("8.0.0", "8.0.0"))
    }
}

class CommandVocabularyTest {

    @Test
    fun `the vocabulary is exactly six types`() {
        assertEquals(6, CommandTypes.ALL.size)
        assertEquals(
            setOf("shutdown", "restart", "signout", "lock", "sleep", "hibernate"),
            CommandTypes.ALL.toSet(),
        )
    }

    @Test
    fun `destructive types are the ones that end a session or the power state`() {
        assertEquals(
            setOf("shutdown", "restart", "signout", "hibernate"),
            CommandTypes.DESTRUCTIVE,
        )
        assertFalse("lock" in CommandTypes.DESTRUCTIVE)
        assertFalse("sleep" in CommandTypes.DESTRUCTIVE)
    }
}

class RecurrenceTest {

    private val wednesday = LocalDate.of(2026, 9, 2)

    @Test
    fun `plain words map onto RFC 5545 rules`() {
        assertEquals(null, rruleFor(RepeatSpec(RepeatKind.Once), wednesday))
        assertEquals("FREQ=WEEKLY", rruleFor(RepeatSpec(RepeatKind.Weekly), wednesday))
        assertEquals("FREQ=MONTHLY", rruleFor(RepeatSpec(RepeatKind.Monthly), wednesday))
    }

    @Test
    fun `a custom repeat names its days`() {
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
    fun `a custom repeat with no day ticked falls back to the day it starts on`() {
        // Otherwise the rule would be FREQ=WEEKLY with no BYDAY, which drifts
        // if the start date is later moved.
        assertEquals("FREQ=WEEKLY;BYDAY=WE", rruleFor(RepeatSpec(RepeatKind.Custom), wednesday))
    }

    @Test
    fun `times never enter the rule`() {
        // BYHOUR and BYMINUTE multiply out: 10:30 and 15:45 in one rule would
        // fire four times a day. Each time is saved as its own series instead.
        val rule = rruleFor(
            RepeatSpec(kind = RepeatKind.Custom, days = listOf(true, false, false, false, false, false, false)),
            wednesday,
        )

        assertFalse(rule!!.contains("BYHOUR"))
        assertFalse(rule.contains("BYMINUTE"))
    }

    @Test
    fun `a rule reads back as the words it was written with`() {
        assertEquals("Every weekday", describeRrule("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR"))
        assertEquals("Every week", describeRrule("FREQ=WEEKLY"))
        assertEquals("Every month", describeRrule("FREQ=MONTHLY"))
        assertEquals("Every day", describeRrule("FREQ=DAILY"))
        assertEquals(null, describeRrule(null))
    }

    @Test
    fun `the summary says what was actually configured`() {
        val spec = RepeatSpec(
            kind = RepeatKind.Custom,
            days = listOf(true, true, false, true, false, false, false),
        )

        val summary = scheduleSummary(
            spec = spec,
            date = wednesday,
            times = listOf(LocalTime.of(10, 30), LocalTime.of(15, 30)),
            today = wednesday,
        )

        assertEquals(
            "Every Monday, Tuesday and Thursday at 10:30 and 15:30, starting today. Doesn't end.",
            summary,
        )

        val summary12 = scheduleSummary(
            spec = spec,
            date = wednesday,
            times = listOf(LocalTime.of(10, 30), LocalTime.of(15, 30)),
            today = wednesday,
            is24Hour = false,
            locale = java.util.Locale.US,
        )

        assertEquals(
            "Every Monday, Tuesday and Thursday at 10:30 AM and 3:30 PM, starting today. Doesn't end.",
            summary12,
        )
        assertEquals("3:30 PM", AppViewModel.formatLocalTime(LocalTime.of(15, 30), is24Hour = false, locale = java.util.Locale.US))
        assertEquals("15:30", AppViewModel.formatLocalTime(LocalTime.of(15, 30), is24Hour = true, locale = java.util.Locale.US))
    }

    @Test
    fun `a repeat with no day chosen says so rather than saving nothing`() {
        val summary = scheduleSummary(
            spec = RepeatSpec(kind = RepeatKind.Custom),
            date = wednesday,
            times = listOf(LocalTime.of(9, 0)),
            today = wednesday,
        )

        assertEquals("Pick at least one day.", summary)
    }
}

class ContractTest {

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun `a server response with an unknown field still decodes`() {
        // Additive changes are not breaking, and clients must ignore what they
        // do not recognise (04 section 2).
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

class RecurrenceDescriptionTest {

    @Test
    fun `formats natural time in 12-hour and 24-hour clocks`() {
        assertEquals("2 pm", formatNaturalTime(LocalTime.of(14, 0), is24Hour = false))
        assertEquals("14:00", formatNaturalTime(LocalTime.of(14, 0), is24Hour = true))
        assertEquals("2:30 pm", formatNaturalTime(LocalTime.of(14, 30), is24Hour = false))
        assertEquals("14:30", formatNaturalTime(LocalTime.of(14, 30), is24Hour = true))
        assertEquals("12 am", formatNaturalTime(LocalTime.of(0, 0), is24Hour = false))
        assertEquals("00:00", formatNaturalTime(LocalTime.of(0, 0), is24Hour = true))
        assertEquals("12:10 am", formatNaturalTime(LocalTime.of(0, 10), is24Hour = false))
        assertEquals("00:10", formatNaturalTime(LocalTime.of(0, 10), is24Hour = true))
    }

    @Test
    fun `describes weekly, yearly, monthly, daily, and hourly recurrences naturally`() {
        val thursday = LocalDate.of(2026, 10, 8)
        val time2pm = LocalTime.of(14, 0)
        val time3pm = LocalTime.of(15, 0)

        // Weekly
        assertEquals(
            "Every Thursday at 2 pm",
            describeRecurrence("FREQ=WEEKLY;BYDAY=TH", thursday, time2pm, is24Hour = false)
        )
        assertEquals(
            "Every Thursday at 14:00",
            describeRecurrence("FREQ=WEEKLY;BYDAY=TH", thursday, time2pm, is24Hour = true)
        )
        assertEquals(
            "Every 2 weeks on Thursday at 2 pm",
            describeRecurrence("FREQ=WEEKLY;INTERVAL=2;BYDAY=TH", thursday, time2pm, is24Hour = false)
        )
        assertEquals(
            "Every weekday at 9 am",
            describeRecurrence("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", thursday, LocalTime.of(9, 0), is24Hour = false)
        )

        // Yearly
        assertEquals(
            "Every 8 October at 3 pm",
            describeRecurrence("FREQ=YEARLY", thursday, time3pm, is24Hour = false)
        )
        assertEquals(
            "Every 8 October at 15:00",
            describeRecurrence("FREQ=YEARLY", thursday, time3pm, is24Hour = true)
        )

        // Monthly
        assertEquals(
            "Every month on the 8th at 3 pm",
            describeRecurrence("FREQ=MONTHLY", thursday, time3pm, is24Hour = false)
        )
        assertEquals(
            "Every month on the 8th at 15:00",
            describeRecurrence("FREQ=MONTHLY", thursday, time3pm, is24Hour = true)
        )

        // Daily
        assertEquals(
            "Every day at 8 am",
            describeRecurrence("FREQ=DAILY", thursday, LocalTime.of(8, 0), is24Hour = false)
        )
        assertEquals(
            "Every 3 days at 8:30 am",
            describeRecurrence("FREQ=DAILY;INTERVAL=3", thursday, LocalTime.of(8, 30), is24Hour = false)
        )

        // Hourly
        assertEquals(
            "Every hour",
            describeRecurrence("FREQ=HOURLY", thursday, time2pm, is24Hour = false)
        )
        assertEquals(
            "Every 2 hours",
            describeRecurrence("FREQ=HOURLY;INTERVAL=2", thursday, time2pm, is24Hour = false)
        )
    }

    @Test
    fun `describes recurrence from dueAt string`() {
        assertEquals(
            "Every Thursday at 2 pm",
            describeRecurrence(
                rrule = "FREQ=WEEKLY;BYDAY=TH",
                dueAt = "2026-10-08T14:00:00Z",
                is24Hour = false,
                zone = java.time.ZoneOffset.UTC
            )
        )
    }

    @Test
    fun `deserializes reminder occurrence response`() {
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
    fun `serializes update reminder occurrence request`() {
        val req = UpdateReminderOccurrenceRequest(
            occursAt = "2026-10-08T14:00:00Z",
            status = "skipped",
            customBody = "Updated text"
        )
        val json = Json.encodeToString(UpdateReminderOccurrenceRequest.serializer(), req)
        assertTrue(json.contains("\"occursAt\":\"2026-10-08T14:00:00Z\""))
        assertTrue(json.contains("\"status\":\"skipped\""))
        assertTrue(json.contains("\"customBody\":\"Updated text\""))
    }

    @Test
    fun `serializes update reminder request omitting null clearDeviceIds and including true`() {
        val wireJson = Json { explicitNulls = false }

        val regular = uk.co.adamkhattab.pcconnect.data.UpdateReminderRequest(
            body = "Updated body",
            dueAt = "2026-10-08T14:00:00Z",
            timezone = "Europe/London",
            rrule = "",
        )
        val regularPayload = wireJson.encodeToString(
            uk.co.adamkhattab.pcconnect.data.UpdateReminderRequest.serializer(),
            regular,
        )
        assertFalse(regularPayload.contains("clearDeviceIds"))
        assertTrue(regularPayload.contains("\"rrule\":\"\""))

        val clearing = regular.copy(clearDeviceIds = true)
        val clearingPayload = wireJson.encodeToString(
            uk.co.adamkhattab.pcconnect.data.UpdateReminderRequest.serializer(),
            clearing,
        )
        assertTrue(clearingPayload.contains("\"clearDeviceIds\":true"))
    }

    @Test
    fun `active recurring reminders remain visible on device screen even when series is marked completed`() {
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

        val recurringEnded = recurringCompletedToday.copy(recurrenceUntil = "2026-10-31T23:59:59Z")
        assertFalse(recurringEnded.isActiveReminder(now))

        val oneTimeCompleted = recurringCompletedToday.copy(rrule = null, recurrenceUntil = null, isCompleted = true)
        assertFalse(oneTimeCompleted.isActiveReminder(now))

        val oneTimeOpen = oneTimeCompleted.copy(isCompleted = false)
        assertTrue(oneTimeOpen.isActiveReminder(now))
    }

    @Test
    fun `occurrences are sorted oldest to newest and hourly interval is respected`() {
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
            zone = ZoneId.of("UTC"),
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
    fun `desktop command preferences apply per PC and take priority over mobile settings`() {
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

        // Mobile turned off restart and turned on hibernate + lock:
        val mobileProtected = setOf("hibernate", "lock")

        // 1. Available commands strictly follow each desktop's own allowedCommands
        assertEquals(listOf("lock", "sleep", "restart", "shutdown"), CommandPolicy.availableCommands(officePc))
        assertEquals(CommandTypes.ALL, CommandPolicy.availableCommands(laptopPc))
        assertFalse(CommandPolicy.isCommandAllowed(officePc, "hibernate"))
        assertTrue(CommandPolicy.isCommandAllowed(laptopPc, "hibernate"))

        // 2. Desktop-disabled command cannot be protected or sent even if mobile protects it
        assertFalse(CommandPolicy.isCommandProtected(officePc, "hibernate", mobileProtected))

        // 3. Desktop-protected command stays protected on OFFICE-PC even when mobile turned restart OFF
        assertTrue(CommandPolicy.isCommandProtected(officePc, "restart", mobileProtected))
        // And OFFICE-PC's restart requirement does NOT leak onto LAPTOP
        assertFalse(CommandPolicy.isCommandProtected(laptopPc, "restart", mobileProtected))

        // 4. Mobile can still add phone-side confirmation for an allowed, desktop-unprotected command
        assertTrue(CommandPolicy.isCommandProtected(officePc, "lock", mobileProtected))
        assertFalse(CommandPolicy.isCommandProtected(officePc, "sleep", mobileProtected))
    }
}

class ReminderOfflineStoreTest {

    @Test
    fun `offline create coalesces edits and remaps local id across queued mutations on flush`() = runBlocking {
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
        store.enqueueCreate(
            initial,
            CreateReminderRequest(body = "Draft gift list", dueAt = dueIso, timezone = "Europe/London"),
        )
        assertEquals(1, store.pendingCount)

        // Editing while still offline coalesces into the single pending create
        val edited = initial.copy(body = "Final gift list", dueAt = "2026-12-25T11:30:00Z", dueLocalTime = "11:30")
        store.enqueueUpdate(
            localId,
            UpdateReminderRequest(body = "Final gift list", dueAt = "2026-12-25T11:30:00Z", timezone = "Europe/London"),
            edited,
        )
        assertEquals(1, store.pendingCount)

        // Completing while still offline queues a second mutation referencing localId
        val completed = edited.copy(isCompleted = true, completedAt = "2026-12-25T11:35:00Z")
        store.enqueueComplete(localId, completed = true, occurrenceAt = null, optimistic = completed)
        assertEquals(2, store.pendingCount)

        // Reloading from backing storage preserves cached reminders and outbox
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
                calls += "update:$reminderId"
                throw AssertionError("Coalesced edit should not emit separate update")
            }

            override suspend fun completeReminder(
                reminderId: String,
                completed: Boolean,
                occurrenceAt: String?,
            ): Reminder {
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
            ): ReminderOccurrenceResponse {
                calls += "occ:$reminderId"
                return ReminderOccurrenceResponse(
                    reminderId = reminderId,
                    occursAt = request.occursAt,
                    effectiveBody = request.customBody ?: "Final gift list",
                )
            }

            override suspend fun deleteReminderOccurrence(reminderId: String, occursAt: String) {
                calls += "delOcc:$reminderId"
            }
        }

        // Flushing while still offline pauses cleanly without losing queued operations
        assertFalse(reloaded.flush(executor))
        assertEquals(2, reloaded.pendingCount)

        // Once reconnected, create runs first and remaps localId -> server-uuid-99 for the queued completion
        isOffline = false
        val mapped = mutableListOf<Pair<String, String>>()
        assertTrue(reloaded.flush(executor) { fromId, created -> mapped += fromId to created.id })
        assertFalse(reloaded.hasPendingMutations)
        assertEquals(listOf(localId to "server-uuid-99"), mapped)
        assertEquals(
            listOf(
                "create:Final gift list:2026-12-25T11:30:00Z",
                "complete:server-uuid-99:true",
            ),
            calls,
        )
        assertEquals("server-uuid-99", reloaded.getReminders().single().id)
        assertTrue(reloaded.getReminders().single().isCompleted)
    }

    @Test
    fun `deleting an unsynced local reminder cancels its pending create`() {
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

    private val zone = ZoneId.of("UTC")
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
    fun `blank query returns all reminders`() {
        assertEquals(reminders, filterRemindersByQuery(reminders, "   ", devices, true, zone, now))
    }

    @Test
    fun `search matches body, target pc, recurrence, and status tokens`() {
        assertEquals(
            listOf("r1"),
            filterRemindersByQuery(reminders, "MILK office", devices, true, zone, now).map { it.id },
        )
        assertEquals(
            listOf("r2"),
            filterRemindersByQuery(reminders, "done vat", devices, true, zone, now).map { it.id },
        )
        assertEquals(
            listOf("r3"),
            filterRemindersByQuery(reminders, "every day recurring", devices, true, zone, now).map { it.id },
        )
        assertTrue(
            filterRemindersByQuery(reminders, "no-such-reminder", devices, true, zone, now).isEmpty(),
        )
    }
}

class AppLockPasswordVerifierTest {

    @Test
    fun `salted PBKDF2 verifier validates exact password and rejects wrong or tampered inputs`() {
        val v1 = PasswordVerifier.create("CorrectHorseBatteryStaple!")
        val v2 = PasswordVerifier.create("CorrectHorseBatteryStaple!")

        // Random salt guarantees two verifiers for the same password never collide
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

    private val zone = ZoneId.of("UTC")
    private val now = Instant.parse("2026-12-25T03:01:30Z")

    @Test
    fun `uncompleting a deleted past occurrence on an active series never drops it on reload`() {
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

        // Default endpoint omits past `pending` rows (< 02:56:30Z), returning only >= cutoff.
        val defaultServer = listOf(
            ReminderOccurrenceResponse(id = 43, reminderId = "rem-gi-active", occursAt = "2026-12-25T03:00:00+00:00", status = "completed", effectiveBody = "gi"),
            ReminderOccurrenceResponse(id = 0, reminderId = "rem-gi-active", occursAt = "2026-12-25T04:00:00Z", status = "pending", effectiveBody = "gi"),
        )

        // Range endpoint returns untouched virtual rows (id=0) plus the deleted+uncompleted 02:00 row (id=42, pending).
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
    fun `uncompleting an occurrence on a deleted ended recurring series preserves it online and offline`() {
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

        // At 03:01:30Z, 03:00 >= cutoff (02:56:30Z), so an unpatched default endpoint returns only [03:00]
        // once 02:00 is uncompleted to `pending`. The ended range query returns [02:00, 03:00].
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

        // Offline local fallback for ended series must also generate past occurrences up to recurrenceUntil
        val offlineFallback = AppViewModel.generateLocalOccurrencesFor(endedHourly, now = now, zone = zone)
        assertEquals(
            listOf("2026-12-25T02:00:00Z", "2026-12-25T03:00:00Z"),
            offlineFallback.map { it.occursAt },
        )

        // Offline outbox coalesces `+00:00` and `Z` variants of the same occurrence instant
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

    private val baseDate = LocalDate.of(2026, 12, 25)
    private val baseTime = LocalTime.of(10, 0)
    private val baseRepeat = RepeatSpec(kind = RepeatKind.Daily)

    @Test
    fun `draft guard returns false when unchanged and true on any edit`() {
        assertFalse(
            hasUnsavedReminderDraftChanges(
                body = "Take meds",
                initialBody = "Take meds",
                date = baseDate,
                initialDate = baseDate,
                times = listOf(baseTime),
                initialTimes = listOf(baseTime),
                repeat = baseRepeat,
                initialRepeat = baseRepeat,
                allPcs = true,
                initialAllPcs = true,
                chosen = emptySet(),
                initialChosen = emptySet(),
            ),
        )

        assertTrue(
            hasUnsavedReminderDraftChanges(
                body = "Take meds!",
                initialBody = "Take meds",
                date = baseDate,
                initialDate = baseDate,
                times = listOf(baseTime),
                initialTimes = listOf(baseTime),
                repeat = baseRepeat,
                initialRepeat = baseRepeat,
                allPcs = true,
                initialAllPcs = true,
                chosen = emptySet(),
                initialChosen = emptySet(),
            ),
        )

        assertTrue(
            hasUnsavedReminderDraftChanges(
                body = "Take meds",
                initialBody = "Take meds",
                date = baseDate.plusDays(1),
                initialDate = baseDate,
                times = listOf(baseTime),
                initialTimes = listOf(baseTime),
                repeat = baseRepeat,
                initialRepeat = baseRepeat,
                allPcs = true,
                initialAllPcs = true,
                chosen = emptySet(),
                initialChosen = emptySet(),
            ),
        )

        assertTrue(
            hasUnsavedReminderDraftChanges(
                body = "Take meds",
                initialBody = "Take meds",
                date = baseDate,
                initialDate = baseDate,
                times = listOf(baseTime, LocalTime.of(14, 0)),
                initialTimes = listOf(baseTime),
                repeat = baseRepeat,
                initialRepeat = baseRepeat,
                allPcs = true,
                initialAllPcs = true,
                chosen = emptySet(),
                initialChosen = emptySet(),
            ),
        )

        assertTrue(
            hasUnsavedReminderDraftChanges(
                body = "Take meds",
                initialBody = "Take meds",
                date = baseDate,
                initialDate = baseDate,
                times = listOf(baseTime),
                initialTimes = listOf(baseTime),
                repeat = RepeatSpec(kind = RepeatKind.Weekly),
                initialRepeat = baseRepeat,
                allPcs = true,
                initialAllPcs = true,
                chosen = emptySet(),
                initialChosen = emptySet(),
            ),
        )

        assertTrue(
            hasUnsavedReminderDraftChanges(
                body = "Take meds",
                initialBody = "Take meds",
                date = baseDate,
                initialDate = baseDate,
                times = listOf(baseTime),
                initialTimes = listOf(baseTime),
                repeat = baseRepeat,
                initialRepeat = baseRepeat,
                allPcs = false,
                initialAllPcs = true,
                chosen = setOf("pc-1"),
                initialChosen = emptySet(),
            ),
        )
    }

    @Test
    fun `offline store preserves entireSeries flag separately for cancel future and full delete`() = runBlocking {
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
            override suspend fun createReminder(request: CreateReminderRequest): Reminder = throw NotImplementedError()
            override suspend fun updateReminder(reminderId: String, request: UpdateReminderRequest): Reminder = throw NotImplementedError()
            override suspend fun completeReminder(reminderId: String, completed: Boolean, occurrenceAt: String?): Reminder = throw NotImplementedError()
            override suspend fun deleteReminder(reminderId: String, entireSeries: Boolean) {
                calls += "$reminderId:$entireSeries"
            }
            override suspend fun updateReminderOccurrence(reminderId: String, request: UpdateReminderOccurrenceRequest): ReminderOccurrenceResponse = throw NotImplementedError()
            override suspend fun deleteReminderOccurrence(reminderId: String, occursAt: String) = throw NotImplementedError()
        }

        assertTrue(store.flush(executor))
        assertEquals(listOf("rem-cancel:false", "rem-full:true"), calls)
    }
}

class ThemeModeTest {

    @Test
    fun `missing or invalid storage keys default to System`() {
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey(null))
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey(""))
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey("   "))
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey("invalid"))
    }

    @Test
    fun `storage keys parse case-insensitively with whitespace trimmed and round-trip`() {
        assertEquals(ThemeMode.System, ThemeMode.fromStorageKey("  SYSTEM "))
        assertEquals(ThemeMode.Light, ThemeMode.fromStorageKey("Light"))
        assertEquals(ThemeMode.Dark, ThemeMode.fromStorageKey(" DARK\n"))

        ThemeMode.entries.forEach { mode ->
            assertEquals(mode, ThemeMode.fromStorageKey(mode.storageKey))
        }
    }

    @Test
    fun `resolveIsDarkTheme handles all mode and system combinations`() {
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
        assertTrue("$label contrast ratio $ratio is below $minimum", ratio >= minimum)
    }

    @Test
    fun `light palette preserves exact original brand hex colours`() {
        assertEquals(Color(0xFFF8FAFC), LightPcPalette.bg)
        assertEquals(Color(0xFFFFFFFF), LightPcPalette.surface)
        assertEquals(Color(0xFF0F172A), LightPcPalette.ink)
        assertEquals(Color(0xFF2563EB), LightPcPalette.primary)
    }

    @Test
    fun `dark palette text and status pairs meet WCAG AA contrast`() {
        val p = DarkPcPalette

        // Ink tones on bg, surface, and track
        listOf("bg" to p.bg, "surface" to p.surface, "track" to p.track).forEach { (surfaceName, bg) ->
            assertContrastAtLeast("ink on $surfaceName", p.ink, bg, 4.5f)
            assertContrastAtLeast("inkSoft on $surfaceName", p.inkSoft, bg, 4.5f)
            assertContrastAtLeast("inkFaint on $surfaceName", p.inkFaint, bg, 4.5f)
        }

        assertContrastAtLeast("ink on surfaceElevated", p.ink, p.surfaceElevated, 4.5f)
        assertContrastAtLeast("onInk on ink", p.onInk, p.ink, 4.5f)

        // Primary on bg, surface, primaryTint, and track
        assertContrastAtLeast("primary on bg", p.primary, p.bg, 4.5f)
        assertContrastAtLeast("primary on surface", p.primary, p.surface, 4.5f)
        assertContrastAtLeast("primary on primaryTint", p.primary, p.primaryTint, 4.5f)
        assertContrastAtLeast("primary on track", p.primary, p.track, 4.5f)

        // Semantic status text
        assertContrastAtLeast("onlineInk on onlineBg", p.onlineInk, p.onlineBg, 4.5f)
        assertContrastAtLeast("onlineInk on surface", p.onlineInk, p.surface, 4.5f)
        assertContrastAtLeast("dangerInk on dangerBg", p.dangerInk, p.dangerBg, 4.5f)
        assertContrastAtLeast("dangerInk on surface", p.dangerInk, p.surface, 4.5f)
        assertContrastAtLeast("dangerInk on bg", p.dangerInk, p.bg, 4.5f)
        assertContrastAtLeast("warnInk on warnBg", p.warnInk, p.warnBg, 4.5f)
        assertContrastAtLeast("warnInk on surface", p.warnInk, p.surface, 4.5f)

        // Snackbar
        assertContrastAtLeast("snackbarInk on snackbarBg", p.snackbarInk, p.snackbarBg, 4.5f)
        assertContrastAtLeast("snackbarAction on snackbarBg", p.snackbarAction, p.snackbarBg, 4.5f)

        // White text/icons on filled primary and danger buttons (WCAG AA large/UI)
        assertContrastAtLeast("white on primary", Color.White, p.primary, 3.0f)
        assertContrastAtLeast("white on danger", Color.White, p.danger, 3.0f)
    }
}

class GoogleCalendarContractTest {

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun `decodes google calendar status and sync response and encodes update request`() {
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
}

class StepUpEscalationTest {

    @Test
    fun `escalates unconfirmed command to step-up prompt when server requires confirmation`() {
        val stepUpRequired = ApiException(
            statusCode = 403,
            code = uk.co.adamkhattab.pcconnect.data.ErrorCodes.STEP_UP_REQUIRED,
            message = "This action needs to be confirmed. Start a step-up challenge and try again.",
        )
        val stepUpInvalid = ApiException(
            statusCode = 403,
            code = uk.co.adamkhattab.pcconnect.data.ErrorCodes.STEP_UP_INVALID,
            message = "That confirmation is not valid.",
        )
        val forbidden = ApiException(
            statusCode = 403,
            code = uk.co.adamkhattab.pcconnect.data.ErrorCodes.COMMAND_TYPE_NOT_ALLOWED,
            message = "Disabled.",
        )

        assertTrue(stepUpRequired.isStepUpRequired)
        assertTrue(AppViewModel.shouldEscalateCommandToStepUp(stepUpRequired, attemptedToken = null))
        assertFalse(AppViewModel.shouldEscalateCommandToStepUp(stepUpRequired, attemptedToken = "tok-1"))
        assertFalse(AppViewModel.shouldEscalateCommandToStepUp(stepUpInvalid, attemptedToken = null))
        assertFalse(AppViewModel.shouldEscalateCommandToStepUp(forbidden, attemptedToken = null))
    }

    @Test
    fun `formatLogTime prefixes today yesterday and older dates`() {
        val zone = java.time.ZoneOffset.UTC
        val today = LocalDate.of(2026, 12, 25)

        assertEquals(
            "Today 15:32",
            AppViewModel.formatLogTime("2026-12-25T15:32:00Z", is24Hour = true, zone = zone, locale = java.util.Locale.UK, today = today),
        )
        assertEquals(
            "Today 3:32 PM",
            AppViewModel.formatLogTime("2026-12-25T15:32:00Z", is24Hour = false, zone = zone, locale = java.util.Locale.US, today = today),
        )
        assertEquals(
            "Yesterday 23:10",
            AppViewModel.formatLogTime("2026-12-24T23:10:00Z", is24Hour = true, zone = zone, locale = java.util.Locale.UK, today = today),
        )
        val older = AppViewModel.formatLogTime("2026-12-23T01:16:00Z", is24Hour = true, zone = zone, locale = java.util.Locale.UK, today = today)
        assertTrue("Expected older day format, got: $older", older.endsWith("01:16") && !older.startsWith("Today") && !older.startsWith("Yesterday"))
    }
}
