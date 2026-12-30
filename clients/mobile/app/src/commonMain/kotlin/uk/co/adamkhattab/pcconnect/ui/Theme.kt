package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.ReadOnlyComposable
import androidx.compose.runtime.remember
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import uk.co.adamkhattab.pcconnect.data.ThemeMode

/**
 * Resolves whether the app should render in dark mode for the chosen [ThemeMode]
 * and current system appearance.
 */
fun resolveIsDarkTheme(themeMode: ThemeMode, systemInDarkTheme: Boolean): Boolean = when (themeMode) {
    ThemeMode.System -> systemInDarkTheme
    ThemeMode.Light -> false
    ThemeMode.Dark -> true
}

internal val GoogleCalendarDefaultColor = Color(0xFF4285F4)

internal fun parseHexColorOrNull(hex: String?): Color? {
    val raw = hex?.trim()?.removePrefix("#") ?: return null
    val normalized = when (raw.length) {
        3 -> buildString(6) { raw.forEach { c -> append(c); append(c) } }
        6 -> raw
        else -> return null
    }
    val rgb = normalized.toLongOrNull(16) ?: return null
    return Color(0xFF000000L or rgb)
}

@Immutable
internal data class PcPalette(
    val isDark: Boolean,
    val bg: Color,
    val surface: Color,
    val surfaceElevated: Color,
    val border: Color,
    val divider: Color,
    val track: Color,
    val ink: Color,
    val onInk: Color,
    val inkSoft: Color,
    val inkFaint: Color,
    val inkDisabled: Color,
    val primary: Color,
    val primaryTint: Color,
    val accent: Color,
    val onlineDot: Color,
    val onlineInk: Color,
    val onlineBg: Color,
    val offlineDot: Color,
    val danger: Color,
    val dangerInk: Color,
    val dangerBg: Color,
    val warnDot: Color,
    val warnInk: Color,
    val warnBg: Color,
    val snackbarBg: Color,
    val snackbarInk: Color,
    val snackbarAction: Color,
    val snackbarDismiss: Color,
)

internal val LightPcPalette = PcPalette(
    isDark = false,
    bg = Color(0xFFF8FAFC),
    surface = Color(0xFFFFFFFF),
    surfaceElevated = Color(0xFFFFFFFF),
    border = Color(0xFFE2E8F0),
    divider = Color(0xFFF1F5F9),
    track = Color(0xFFF1F5F9),
    ink = Color(0xFF0F172A),
    onInk = Color.White,
    inkSoft = Color(0xFF64748B),
    inkFaint = Color(0xFF94A3B8),
    inkDisabled = Color(0xFFCBD5E1),
    primary = Color(0xFF2563EB),
    primaryTint = Color(0xFFEFF6FF),
    accent = Color(0xFF06B6D4),
    onlineDot = Color(0xFF22C55E),
    onlineInk = Color(0xFF15803D),
    onlineBg = Color(0xFFDCFCE7),
    offlineDot = Color(0xFFEF4444),
    danger = Color(0xFFEF4444),
    dangerInk = Color(0xFFB91C1C),
    dangerBg = Color(0xFFFEE2E2),
    warnDot = Color(0xFFF59E0B),
    warnInk = Color(0xFFB45309),
    warnBg = Color(0xFFFEF3C7),
    snackbarBg = Color(0xFF0F172A),
    snackbarInk = Color.White,
    snackbarAction = Color(0xFF60A5FA),
    snackbarDismiss = Color(0xFFCBD5E1),
)

internal val DarkPcPalette = PcPalette(
    isDark = true,
    bg = Color(0xFF0B1120),
    surface = Color(0xFF121A2B),
    surfaceElevated = Color(0xFF283753),
    border = Color(0xFF263449),
    divider = Color(0xFF1E293B),
    track = Color(0xFF1C273B),
    ink = Color(0xFFF1F5F9),
    onInk = Color(0xFF0F172A),
    inkSoft = Color(0xFFB4C2D4),
    inkFaint = Color(0xFF8B9BB4),
    inkDisabled = Color(0xFF3E4E68),
    primary = Color(0xFF478CFA),
    primaryTint = Color(0xFF14203D),
    accent = Color(0xFF22D3EE),
    onlineDot = Color(0xFF22C55E),
    onlineInk = Color(0xFF4ADE80),
    onlineBg = Color(0xFF0F291E),
    offlineDot = Color(0xFFEF4444),
    danger = Color(0xFFEF4444),
    dangerInk = Color(0xFFF87171),
    dangerBg = Color(0xFF2D1219),
    warnDot = Color(0xFFF59E0B),
    warnInk = Color(0xFFFBBF24),
    warnBg = Color(0xFF2B1E0B),
    snackbarBg = Color(0xFF243247),
    snackbarInk = Color(0xFFF8FAFC),
    snackbarAction = Color(0xFF60A5FA),
    snackbarDismiss = Color(0xFFB4C2D4),
)

internal val LocalPcPalette = staticCompositionLocalOf { LightPcPalette }
val LocalIsLandscape = staticCompositionLocalOf { false }
val LocalIsWideScreen = staticCompositionLocalOf { false }

/**
 * The PCConnect palette.
 *
 * Supports matching Light and Dark schemes. Blue is the primary — buttons, the
 * active tab, selection — cyan marks a reminder occurrence, and destructive
 * actions have a red of their own so "shut down" never looks like "lock".
 */
object PcColors {
    val IsDark: Boolean @Composable @ReadOnlyComposable get() = LocalPcPalette.current.isDark

    /** Page behind the cards. */
    val Bg: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.bg
    val Surface: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.surface
    val SurfaceElevated: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.surfaceElevated
    val Border: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.border
    val Divider: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.divider
    val Track: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.track

    val Ink: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.ink
    val OnInk: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.onInk
    val InkSoft: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.inkSoft
    val InkFaint: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.inkFaint
    val InkDisabled: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.inkDisabled

    val Primary: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.primary
    val PrimaryTint: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.primaryTint
    val Accent: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.accent

    // Status. The dot, the icon and a filled button use the vivid value; the
    // 12px pill *text* uses the contrast-checked shade against its tint.
    val OnlineDot: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.onlineDot
    val OnlineInk: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.onlineInk
    val OnlineBg: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.onlineBg

    val OfflineDot: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.offlineDot

    val Danger: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.danger
    val DangerInk: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.dangerInk
    val DangerBg: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.dangerBg

    val WarnDot: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.warnDot
    val WarnInk: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.warnInk
    val WarnBg: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.warnBg

    val SnackbarBg: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.snackbarBg
    val SnackbarInk: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.snackbarInk
    val SnackbarAction: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.snackbarAction
    val SnackbarDismiss: Color @Composable @ReadOnlyComposable get() = LocalPcPalette.current.snackbarDismiss
}

/** Corner radii, named for what they are on rather than by size. */
object PcShapes {
    val Card = RoundedCornerShape(14.dp)
    val Control = RoundedCornerShape(12.dp)
    val SmallControl = RoundedCornerShape(10.dp)
    val Tile = RoundedCornerShape(16.dp)
    val Sheet = RoundedCornerShape(topStart = 22.dp, topEnd = 22.dp)
    val Dialog = RoundedCornerShape(22.dp)
    val Pill = RoundedCornerShape(999.dp)
}

/**
 * The design is set in IBM Plex Sans with IBM Plex Mono for times and codes.
 * Neither ships with Android, and a downloadable-font provider is a network
 * dependency on the sign-in screen, so the platform families carry the same
 * scale: sizes, weights and tracking are the design's.
 */
private val Sans = FontFamily.SansSerif
internal val Mono = FontFamily.Monospace

/** Sizes lifted from the design rather than from the Material defaults. */
object PcType {
    /** "Sign in" — the one display-sized thing in the app. */
    val Display = TextStyle(fontFamily = Sans, fontSize = 30.sp, lineHeight = 34.sp, fontWeight = FontWeight.SemiBold, letterSpacing = (-0.6).sp)

    /** A screen's own name in the top bar. */
    val Screen = TextStyle(fontFamily = Sans, fontSize = 22.sp, lineHeight = 28.sp, fontWeight = FontWeight.SemiBold, letterSpacing = (-0.2).sp)

    /** A dialog or sheet heading. */
    val Heading = TextStyle(fontFamily = Sans, fontSize = 20.sp, lineHeight = 24.sp, fontWeight = FontWeight.SemiBold, letterSpacing = (-0.2).sp)

    /** A card's own title. */
    val CardTitle = TextStyle(fontFamily = Sans, fontSize = 17.sp, lineHeight = 22.sp, fontWeight = FontWeight.SemiBold)

    val Body = TextStyle(fontFamily = Sans, fontSize = 15.sp, lineHeight = 21.sp)
    val BodyStrong = TextStyle(fontFamily = Sans, fontSize = 15.sp, lineHeight = 21.sp, fontWeight = FontWeight.SemiBold)
    val BodySmall = TextStyle(fontFamily = Sans, fontSize = 14.sp, lineHeight = 21.sp)

    /** Secondary lines under a title. Always paired with InkFaint or InkSoft. */
    val Caption = TextStyle(fontFamily = Sans, fontSize = 12.5f.sp, lineHeight = 17.sp)

    /** A field's label, and the small strong labels inside cards. */
    val Label = TextStyle(fontFamily = Sans, fontSize = 12.5f.sp, lineHeight = 16.sp, fontWeight = FontWeight.Medium)

    /** "CONTROLS", "REMINDERS ON THIS PC". */
    val Section = TextStyle(fontFamily = Sans, fontSize = 13.sp, lineHeight = 16.sp, fontWeight = FontWeight.SemiBold, letterSpacing = 0.8.sp)

    val Chip = TextStyle(fontFamily = Sans, fontSize = 13.5f.sp, lineHeight = 18.sp, fontWeight = FontWeight.Medium)
    val Button = TextStyle(fontFamily = Sans, fontSize = 15.5f.sp, lineHeight = 20.sp, fontWeight = FontWeight.SemiBold)
    val NavLabel = TextStyle(fontFamily = Sans, fontSize = 12.sp, lineHeight = 15.sp, fontWeight = FontWeight.Medium)

    /** Times and log lines line up under each other. */
    val TimeLabel = TextStyle(fontFamily = Sans, fontSize = 13.sp, lineHeight = 17.sp, fontWeight = FontWeight.SemiBold, fontFeatureSettings = "tnum")
    val MonoTime = TextStyle(fontFamily = Mono, fontSize = 13.5f.sp, lineHeight = 18.sp)
    val MonoSmall = TextStyle(fontFamily = Mono, fontSize = 12.sp, lineHeight = 16.sp)
}

private fun materialColorSchemeFor(palette: PcPalette): ColorScheme =
    if (palette.isDark) {
        darkColorScheme(
            primary = palette.primary,
            onPrimary = Color.White,
            primaryContainer = palette.primaryTint,
            onPrimaryContainer = palette.primary,
            secondary = palette.inkSoft,
            onSecondary = palette.bg,
            tertiary = palette.accent,
            background = palette.bg,
            onBackground = palette.ink,
            surface = palette.surface,
            onSurface = palette.ink,
            surfaceVariant = palette.track,
            onSurfaceVariant = palette.inkSoft,
            surfaceContainerLowest = palette.bg,
            surfaceContainerLow = palette.surface,
            surfaceContainer = palette.surface,
            surfaceContainerHigh = palette.surface,
            surfaceContainerHighest = palette.track,
            outline = palette.border,
            outlineVariant = palette.divider,
            error = palette.danger,
            onError = Color.White,
            errorContainer = palette.dangerBg,
            onErrorContainer = palette.dangerInk,
            scrim = Color(0xFF020617),
        )
    } else {
        lightColorScheme(
            primary = palette.primary,
            onPrimary = Color.White,
            primaryContainer = palette.primaryTint,
            onPrimaryContainer = palette.primary,
            secondary = palette.inkSoft,
            onSecondary = Color.White,
            tertiary = palette.accent,
            background = palette.bg,
            onBackground = palette.ink,
            surface = palette.surface,
            onSurface = palette.ink,
            surfaceVariant = palette.track,
            onSurfaceVariant = palette.inkSoft,
            surfaceContainerLowest = palette.bg,
            surfaceContainerLow = palette.surface,
            surfaceContainer = palette.surface,
            surfaceContainerHigh = palette.surface,
            surfaceContainerHighest = palette.track,
            outline = palette.border,
            outlineVariant = palette.divider,
            error = palette.danger,
            onError = Color.White,
            errorContainer = palette.dangerBg,
            onErrorContainer = palette.dangerInk,
            scrim = Color(0xFF0F172A),
        )
    }

/**
 * Material's own type scale, restated in the design's sizes, so the few places
 * that fall through to `MaterialTheme.typography` land on the same scale as the
 * places that name a [PcType] style.
 */
private val PcTypography = Typography(
    headlineLarge = PcType.Display,
    headlineMedium = PcType.Screen,
    headlineSmall = PcType.Heading,
    titleLarge = PcType.Heading,
    titleMedium = PcType.CardTitle,
    titleSmall = PcType.BodyStrong,
    bodyLarge = PcType.Body,
    bodyMedium = PcType.BodySmall,
    bodySmall = PcType.Caption,
    labelLarge = PcType.Chip,
    labelMedium = PcType.Label,
    labelSmall = PcType.MonoSmall,
)

@Composable
fun PcConnectTheme(
    themeMode: ThemeMode = ThemeMode.System,
    darkTheme: Boolean = resolveIsDarkTheme(themeMode, isSystemInDarkTheme()),
    content: @Composable () -> Unit,
) {
    val palette = if (darkTheme) DarkPcPalette else LightPcPalette
    val scheme = remember(palette) { materialColorSchemeFor(palette) }
    CompositionLocalProvider(LocalPcPalette provides palette) {
        MaterialTheme(colorScheme = scheme, typography = PcTypography) {
            // Surface is what makes LocalContentColor follow the scheme. Without it
            // every heading outside a Scaffold keeps Compose's default black.
            Surface(color = palette.bg, contentColor = palette.ink, content = content)
        }
    }
}
