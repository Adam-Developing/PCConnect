package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.foundation.layout.size
import androidx.compose.material3.Icon
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import org.jetbrains.compose.resources.DrawableResource
import org.jetbrains.compose.resources.painterResource
import uk.co.adamkhattab.pcconnect.resources.Res
import uk.co.adamkhattab.pcconnect.resources.ic_add_24
import uk.co.adamkhattab.pcconnect.resources.ic_add_alert_24
import uk.co.adamkhattab.pcconnect.resources.ic_arrow_back_24
import uk.co.adamkhattab.pcconnect.resources.ic_bedtime_24
import uk.co.adamkhattab.pcconnect.resources.ic_calendar_today_24
import uk.co.adamkhattab.pcconnect.resources.ic_check_24
import uk.co.adamkhattab.pcconnect.resources.ic_chevron_right_24
import uk.co.adamkhattab.pcconnect.resources.ic_close_24
import uk.co.adamkhattab.pcconnect.resources.ic_computer_24
import uk.co.adamkhattab.pcconnect.resources.ic_content_copy_24
import uk.co.adamkhattab.pcconnect.resources.ic_contrast_24
import uk.co.adamkhattab.pcconnect.resources.ic_delete_24
import uk.co.adamkhattab.pcconnect.resources.ic_devices_24
import uk.co.adamkhattab.pcconnect.resources.ic_edit_24
import uk.co.adamkhattab.pcconnect.resources.ic_event_available_24
import uk.co.adamkhattab.pcconnect.resources.ic_event_repeat_24
import uk.co.adamkhattab.pcconnect.resources.ic_expand_less_24
import uk.co.adamkhattab.pcconnect.resources.ic_expand_more_24
import uk.co.adamkhattab.pcconnect.resources.ic_fingerprint_24
import uk.co.adamkhattab.pcconnect.resources.ic_google_calendar_24
import uk.co.adamkhattab.pcconnect.resources.ic_history_24
import uk.co.adamkhattab.pcconnect.resources.ic_info_24
import uk.co.adamkhattab.pcconnect.resources.ic_ios_share_24
import uk.co.adamkhattab.pcconnect.resources.ic_key_24
import uk.co.adamkhattab.pcconnect.resources.ic_lock_24
import uk.co.adamkhattab.pcconnect.resources.ic_logout_24
import uk.co.adamkhattab.pcconnect.resources.ic_nights_stay_24
import uk.co.adamkhattab.pcconnect.resources.ic_notifications_24
import uk.co.adamkhattab.pcconnect.resources.ic_power_settings_new_24
import uk.co.adamkhattab.pcconnect.resources.ic_refresh_24
import uk.co.adamkhattab.pcconnect.resources.ic_restart_alt_24
import uk.co.adamkhattab.pcconnect.resources.ic_schedule_24
import uk.co.adamkhattab.pcconnect.resources.ic_search_24
import uk.co.adamkhattab.pcconnect.resources.ic_settings_24
import uk.co.adamkhattab.pcconnect.resources.ic_sync_24
import uk.co.adamkhattab.pcconnect.resources.ic_visibility_24
import uk.co.adamkhattab.pcconnect.resources.ic_visibility_off_24
import uk.co.adamkhattab.pcconnect.resources.pcconnect_logo

/**
 * The exact icons drawn by PCConnect, served from Compose Multiplatform
 * resources so Android and iOS render identical vector glyphs.
 */
object PcIcons {
    val Logo: DrawableResource = Res.drawable.pcconnect_logo
    val Add: DrawableResource = Res.drawable.ic_add_24
    val AddAlert: DrawableResource = Res.drawable.ic_add_alert_24
    val ArrowBack: DrawableResource = Res.drawable.ic_arrow_back_24
    val Bedtime: DrawableResource = Res.drawable.ic_bedtime_24
    val CalendarToday: DrawableResource = Res.drawable.ic_calendar_today_24
    val Check: DrawableResource = Res.drawable.ic_check_24
    val ChevronRight: DrawableResource = Res.drawable.ic_chevron_right_24
    val Close: DrawableResource = Res.drawable.ic_close_24
    val Computer: DrawableResource = Res.drawable.ic_computer_24
    val ContentCopy: DrawableResource = Res.drawable.ic_content_copy_24
    val Contrast: DrawableResource = Res.drawable.ic_contrast_24
    val Delete: DrawableResource = Res.drawable.ic_delete_24
    val Devices: DrawableResource = Res.drawable.ic_devices_24
    val Edit: DrawableResource = Res.drawable.ic_edit_24
    val EventAvailable: DrawableResource = Res.drawable.ic_event_available_24
    val EventRepeat: DrawableResource = Res.drawable.ic_event_repeat_24
    val ExpandLess: DrawableResource = Res.drawable.ic_expand_less_24
    val ExpandMore: DrawableResource = Res.drawable.ic_expand_more_24
    val Fingerprint: DrawableResource = Res.drawable.ic_fingerprint_24
    val GoogleCalendar: DrawableResource = Res.drawable.ic_google_calendar_24
    val History: DrawableResource = Res.drawable.ic_history_24
    val Info: DrawableResource = Res.drawable.ic_info_24
    val IosShare: DrawableResource = Res.drawable.ic_ios_share_24
    val Key: DrawableResource = Res.drawable.ic_key_24
    val Lock: DrawableResource = Res.drawable.ic_lock_24
    val Logout: DrawableResource = Res.drawable.ic_logout_24
    val NightsStay: DrawableResource = Res.drawable.ic_nights_stay_24
    val Notifications: DrawableResource = Res.drawable.ic_notifications_24
    val PowerSettingsNew: DrawableResource = Res.drawable.ic_power_settings_new_24
    val Refresh: DrawableResource = Res.drawable.ic_refresh_24
    val RestartAlt: DrawableResource = Res.drawable.ic_restart_alt_24
    val Schedule: DrawableResource = Res.drawable.ic_schedule_24
    val Search: DrawableResource = Res.drawable.ic_search_24
    val Settings: DrawableResource = Res.drawable.ic_settings_24
    val Sync: DrawableResource = Res.drawable.ic_sync_24
    val Visibility: DrawableResource = Res.drawable.ic_visibility_24
    val VisibilityOff: DrawableResource = Res.drawable.ic_visibility_off_24

    fun forCommand(type: String): DrawableResource = when (type) {
        "lock" -> Lock
        "sleep" -> Bedtime
        "signout" -> Logout
        "hibernate" -> NightsStay
        "restart" -> RestartAlt
        "shutdown" -> PowerSettingsNew
        else -> Computer
    }
}

@Composable
fun PcIcon(
    id: DrawableResource,
    contentDescription: String? = null,
    modifier: Modifier = Modifier,
    size: Dp = 20.dp,
    tint: Color = PcColors.InkSoft,
) {
    Icon(
        painter = painterResource(id),
        contentDescription = contentDescription,
        modifier = modifier.size(size),
        tint = tint,
    )
}
