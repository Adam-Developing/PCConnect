package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import org.jetbrains.compose.resources.DrawableResource

// ── clock preference ─────────────────────────────────────────────────────────

internal val LocalIs24HourFormat = compositionLocalOf<Boolean?> { null }

@Composable
internal fun rememberIs24HourFormat(): Boolean =
    LocalIs24HourFormat.current ?: uk.co.adamkhattab.pcconnect.rememberIs24HourFormat()

// ── text ─────────────────────────────────────────────────────────────────────

@Composable
fun ScreenTitle(text: String, modifier: Modifier = Modifier) {
    Text(text, modifier, color = PcColors.Ink, style = PcType.Screen)
}

@Composable
fun SectionLabel(text: String, modifier: Modifier = Modifier) {
    Text(text.uppercase(), modifier, color = PcColors.InkSoft, style = PcType.Section)
}

@Composable
fun Caption(text: String, modifier: Modifier = Modifier, color: Color = PcColors.InkFaint) {
    Text(text, modifier, color = color, style = PcType.Caption)
}

@Composable
fun FieldLabel(text: String, modifier: Modifier = Modifier) {
    Text(text, modifier, color = PcColors.InkSoft, style = PcType.Label)
}

// ── containers ───────────────────────────────────────────────────────────────

@Composable
fun PcCard(
    modifier: Modifier = Modifier,
    shape: RoundedCornerShape = PcShapes.Card,
    onClick: (() -> Unit)? = null,
    content: @Composable ColumnScope.() -> Unit,
) {
    Column(
        modifier
            .clip(shape)
            .background(PcColors.Surface)
            .border(1.dp, PcColors.Border, shape)
            .then(if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier),
        content = content,
    )
}

@Composable
fun RowDivider(startIndent: Dp = 0.dp) {
    Box(
        Modifier
            .padding(start = startIndent)
            .fillMaxWidth()
            .height(1.dp)
            .background(PcColors.Divider),
    )
}

@Composable
fun InfoNote(
    text: String,
    modifier: Modifier = Modifier,
    icon: DrawableResource = PcIcons.Info,
    background: Color = PcColors.PrimaryTint,
    iconTint: Color = PcColors.Primary,
) {
    Row(
        modifier
            .clip(PcShapes.Control)
            .background(background)
            .padding(14.dp),
        horizontalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        PcIcon(icon, null, size = 22.dp, tint = iconTint)
        Text(text, color = PcColors.Ink, style = PcType.Caption.copy(fontSize = 13.sp, lineHeight = 19.5.sp))
    }
}

// ── status ───────────────────────────────────────────────────────────────────

@Composable
fun ConnectionPill(connected: Boolean, modifier: Modifier = Modifier) {
    AnimatedContent(
        targetState = connected,
        transitionSpec = { fadeIn(tween(150)) togetherWith fadeOut(tween(120)) },
        label = "ConnectionPillTransition",
    ) { isConnected ->
        StatusPill(
            text = if (isConnected) "Connected" else "Reconnecting",
            ink = if (isConnected) PcColors.OnlineInk else PcColors.WarnInk,
            background = if (isConnected) PcColors.OnlineBg else PcColors.WarnBg,
            modifier = modifier,
            dot = if (isConnected) PcColors.OnlineDot else PcColors.WarnDot,
        )
    }
}

@Composable
fun StatusPill(
    text: String,
    ink: Color,
    background: Color,
    modifier: Modifier = Modifier,
    dot: Color? = null,
) {
    Row(
        modifier
            .height(28.dp)
            .clip(PcShapes.Pill)
            .background(background)
            .padding(start = if (dot == null) 10.dp else 8.dp, end = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        if (dot != null) Dot(dot)
        Text(text, color = ink, style = PcType.Label, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

enum class Tone { Good, Bad, Neutral }

@Composable
fun OutcomeBadge(text: String, tone: Tone, modifier: Modifier = Modifier) {
    val ink = when (tone) {
        Tone.Good -> PcColors.OnlineInk
        Tone.Bad -> PcColors.DangerInk
        Tone.Neutral -> PcColors.InkSoft
    }
    val background = when (tone) {
        Tone.Good -> PcColors.OnlineBg
        Tone.Bad -> PcColors.DangerBg
        Tone.Neutral -> PcColors.Track
    }

    Text(
        text,
        modifier
            .clip(PcShapes.Pill)
            .background(background)
            .padding(horizontal = 8.dp, vertical = 3.dp),
        color = ink,
        style = PcType.Label,
        maxLines = 1,
        overflow = TextOverflow.Ellipsis,
    )
}

@Composable
fun Dot(color: Color, size: Dp = 7.dp, modifier: Modifier = Modifier) {
    Box(modifier.size(size).clip(CircleShape).background(color))
}

// ── buttons ──────────────────────────────────────────────────────────────────

@Composable
fun PrimaryButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    loading: Boolean = false,
    height: Dp = 50.dp,
    container: Color = PcColors.Primary,
) {
    val effectiveEnabled = enabled && !loading
    val interactionSource = remember { MutableInteractionSource() }
    val isPressed by interactionSource.collectIsPressedAsState()
    val scale by animateFloatAsState(
        targetValue = if (isPressed && effectiveEnabled) 0.97f else 1.0f,
        animationSpec = spring(dampingRatio = 0.6f, stiffness = 600f),
        label = "primaryBtnScale",
    )
    val bgColor by animateColorAsState(
        targetValue = if (effectiveEnabled || loading) container else PcColors.InkDisabled,
        animationSpec = tween(150),
        label = "primaryBtnBg",
    )

    Box(
        modifier
            .graphicsLayer {
                scaleX = scale
                scaleY = scale
            }
            .fillMaxWidth()
            .height(height)
            .clip(PcShapes.Control)
            .background(bgColor)
            .clickable(enabled = effectiveEnabled, interactionSource = interactionSource, indication = null, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        if (loading) {
            CircularProgressIndicator(
                modifier = Modifier.size(20.dp),
                color = Color.White,
                strokeWidth = 2.dp,
            )
        } else {
            AnimatedContent(
                targetState = text,
                transitionSpec = { fadeIn(tween(140)) togetherWith fadeOut(tween(100)) },
                label = "primaryBtnText",
            ) { labelText ->
                Text(labelText, color = Color.White, style = PcType.Button)
            }
        }
    }
}

@Composable
fun QuietButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    icon: DrawableResource? = null,
    enabled: Boolean = true,
    height: Dp = 46.dp,
    contentColour: Color = PcColors.Ink,
    iconTint: Color = PcColors.InkSoft,
) {
    val interactionSource = remember { MutableInteractionSource() }
    val isPressed by interactionSource.collectIsPressedAsState()
    val scale by animateFloatAsState(
        targetValue = if (isPressed && enabled) 0.97f else 1.0f,
        animationSpec = spring(dampingRatio = 0.6f, stiffness = 600f),
        label = "quietBtnScale",
    )
    val alpha by animateFloatAsState(
        targetValue = if (enabled) 1f else 0.5f,
        animationSpec = tween(150),
        label = "quietBtnAlpha",
    )

    Row(
        modifier
            .graphicsLayer {
                scaleX = scale
                scaleY = scale
            }
            .fillMaxWidth()
            .height(height)
            .clip(PcShapes.Control)
            .background(PcColors.Surface)
            .border(1.dp, PcColors.Border, PcShapes.Control)
            .clickable(enabled = enabled, interactionSource = interactionSource, indication = null, onClick = onClick)
            .alpha(alpha),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.Center,
    ) {
        if (icon != null) {
            PcIcon(icon, null, size = 20.dp, tint = iconTint)
            Spacer(Modifier.width(8.dp))
        }
        Text(text, color = contentColour, style = PcType.BodySmall.copy(fontWeight = FontWeight.Medium))
    }
}

@Composable
fun TextLink(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    colour: Color = PcColors.Primary,
    style: TextStyle = PcType.Label,
) {
    Text(text, modifier.clickable(onClick = onClick), color = colour, style = style)
}

// ── chips ────────────────────────────────────────────────────────────────────

enum class ChipStyle { Outline, Tinted, Selected, Disabled }

@Composable
fun PcChip(
    text: String,
    modifier: Modifier = Modifier,
    icon: DrawableResource? = null,
    style: ChipStyle = ChipStyle.Outline,
    onClick: (() -> Unit)? = null,
) {
    val background = when (style) {
        ChipStyle.Tinted -> PcColors.PrimaryTint
        ChipStyle.Selected -> PcColors.Ink
        else -> Color.Transparent
    }
    val ink = when (style) {
        ChipStyle.Tinted -> PcColors.Primary
        ChipStyle.Selected -> PcColors.OnInk
        ChipStyle.Disabled -> PcColors.InkDisabled
        ChipStyle.Outline -> PcColors.Ink
    }
    val iconTint = when (style) {
        ChipStyle.Tinted -> PcColors.Primary
        ChipStyle.Selected -> PcColors.OnInk
        ChipStyle.Disabled -> PcColors.InkDisabled
        ChipStyle.Outline -> PcColors.InkSoft
    }
    val bordered = style == ChipStyle.Outline || style == ChipStyle.Disabled

    Row(
        modifier
            .height(34.dp)
            .clip(PcShapes.Pill)
            .background(background)
            .then(if (bordered) Modifier.border(1.dp, PcColors.Border, PcShapes.Pill) else Modifier)
            .then(
                if (onClick != null && style != ChipStyle.Disabled) {
                    Modifier.clickable(onClick = onClick)
                } else {
                    Modifier
                },
            )
            .padding(start = if (icon == null) 14.dp else 10.dp, end = 14.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        if (icon != null) PcIcon(icon, null, size = 18.dp, tint = iconTint)
        Text(text, color = ink, style = PcType.Chip, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

// ── inputs ───────────────────────────────────────────────────────────────────

@Composable
fun PcTextField(
    value: String,
    onValueChange: (String) -> Unit,
    modifier: Modifier = Modifier,
    label: String? = null,
    placeholder: String? = null,
    height: Dp = 52.dp,
    singleLine: Boolean = true,
    enabled: Boolean = true,
    isError: Boolean = false,
    textStyle: TextStyle = PcType.Body.copy(fontSize = 15.5.sp),
    keyboardOptions: KeyboardOptions = KeyboardOptions.Default,
    keyboardActions: KeyboardActions = KeyboardActions.Default,
    visualTransformation: VisualTransformation = VisualTransformation.None,
    trailing: @Composable (RowScope.() -> Unit)? = null,
    labelTrailing: @Composable (() -> Unit)? = null,
) {
    Column(modifier) {
        if (label != null || labelTrailing != null) {
            Row(
                Modifier.fillMaxWidth().padding(bottom = 6.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.Bottom,
            ) {
                FieldLabel(label.orEmpty(), Modifier.weight(1f))
                labelTrailing?.invoke()
            }
        }

        BasicTextField(
            value = value,
            onValueChange = onValueChange,
            enabled = enabled,
            singleLine = singleLine,
            textStyle = textStyle.copy(color = PcColors.Ink),
            cursorBrush = SolidColor(PcColors.Primary),
            keyboardOptions = keyboardOptions,
            keyboardActions = keyboardActions,
            visualTransformation = visualTransformation,
            modifier = Modifier.fillMaxWidth(),
            decorationBox = { inner ->
                Row(
                    Modifier
                        .fillMaxWidth()
                        .then(if (singleLine) Modifier.height(height) else Modifier.heightIn(min = height))
                        .clip(PcShapes.Control)
                        .background(PcColors.Surface)
                        .border(1.dp, if (isError) PcColors.Danger else PcColors.Border, PcShapes.Control)
                        .padding(horizontal = 14.dp, vertical = if (singleLine) 0.dp else 12.dp),
                    verticalAlignment = if (singleLine) Alignment.CenterVertically else Alignment.Top,
                ) {
                    Box(Modifier.weight(1f)) {
                        if (value.isEmpty() && placeholder != null) {
                            Text(placeholder, color = PcColors.InkFaint, style = textStyle)
                        }
                        inner()
                    }
                    trailing?.invoke(this)
                }
            },
        )
    }
}

@Composable
fun PickerField(
    value: String,
    icon: DrawableResource,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    label: String? = null,
    mono: Boolean = false,
) {
    Column(modifier) {
        if (label != null) {
            FieldLabel(label)
            Spacer(Modifier.height(6.dp))
        }

        Row(
            Modifier
                .fillMaxWidth()
                .height(48.dp)
                .clip(PcShapes.Control)
                .background(PcColors.Surface)
                .border(1.dp, PcColors.Border, PcShapes.Control)
                .clickable(onClick = onClick)
                .padding(horizontal = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            Text(
                value,
                modifier = Modifier.weight(1f).padding(end = 6.dp),
                color = PcColors.Ink,
                style = if (mono) PcType.MonoTime.copy(fontSize = 15.sp) else PcType.Body,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            PcIcon(icon, null, size = 20.dp, tint = PcColors.InkFaint)
        }
    }
}

@Composable
fun PcSwitch(
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
) {
    val interaction = remember { MutableInteractionSource() }
    val isPressed by interaction.collectIsPressedAsState()
    val track by animateColorAsState(
        if (checked) PcColors.Primary else PcColors.InkDisabled,
        animationSpec = tween(durationMillis = 180, easing = FastOutSlowInEasing),
        label = "switchTrack",
    )
    val knobWidth by animateDpAsState(
        targetValue = if (isPressed) 26.dp else 22.dp,
        animationSpec = spring(dampingRatio = 0.75f, stiffness = 600f),
        label = "switchKnobWidth",
    )
    val targetOffset = when {
        checked && isPressed -> 19.dp
        checked -> 23.dp
        else -> 3.dp
    }
    val offset by animateDpAsState(
        targetValue = targetOffset,
        animationSpec = spring(dampingRatio = 0.75f, stiffness = 600f),
        label = "switchKnob",
    )

    Box(
        modifier
            .size(width = 48.dp, height = 28.dp)
            .clip(PcShapes.Pill)
            .background(track)
            .alpha(if (enabled) 1f else 0.55f)
            .clickable(
                interactionSource = interaction,
                indication = null,
                enabled = enabled,
            ) { onCheckedChange(!checked) },
    ) {
        Box(
            Modifier
                .padding(start = offset, top = 3.dp)
                .size(width = knobWidth, height = 22.dp)
                .clip(PcShapes.Pill)
                .background(Color.White),
        )
    }
}

@Composable
fun PcCheck(
    checked: Boolean,
    modifier: Modifier = Modifier,
    round: Boolean = false,
    size: Dp = 22.dp,
    onClick: (() -> Unit)? = null,
) {
    val shape = if (round) CircleShape else RoundedCornerShape(6.dp)
    val targetBg = if (checked) (if (round) PcColors.OnlineDot else PcColors.Primary) else Color.Transparent
    val bg by animateColorAsState(targetBg, animationSpec = tween(140), label = "checkBg")
    val borderCol by animateColorAsState(
        if (checked) Color.Transparent else PcColors.InkDisabled,
        animationSpec = tween(140),
        label = "checkBorder",
    )
    val checkScale by animateFloatAsState(
        targetValue = if (checked) 1f else 0f,
        animationSpec = spring(dampingRatio = 0.6f, stiffness = 500f),
        label = "checkScale",
    )

    Box(
        modifier
            .size(size)
            .clip(shape)
            .background(bg)
            .border(1.5.dp, borderCol, shape)
            .then(if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier),
        contentAlignment = Alignment.Center,
    ) {
        if (checkScale > 0f) {
            Box(Modifier.graphicsLayer {
                scaleX = checkScale
                scaleY = checkScale
            }) {
                PcIcon(PcIcons.Check, null, size = size * 0.7f, tint = Color.White)
            }
        }
    }
}

@Composable
fun SegmentedPair(
    options: List<String>,
    selectedIndex: Int,
    onSelect: (Int) -> Unit,
    modifier: Modifier = Modifier,
    compact: Boolean = false,
) {
    Row(
        modifier
            .fillMaxWidth()
            .clip(PcShapes.Control)
            .background(PcColors.Track)
            .padding(if (compact) 3.dp else 4.dp),
        horizontalArrangement = Arrangement.spacedBy(if (compact) 3.dp else 4.dp),
    ) {
        options.forEachIndexed { index, label ->
            val selected = index == selectedIndex
            val bg by animateColorAsState(
                targetValue = if (selected) PcColors.SurfaceElevated else Color.Transparent,
                animationSpec = tween(150),
                label = "segBg",
            )
            val textColor by animateColorAsState(
                targetValue = if (selected) PcColors.Ink else PcColors.InkSoft,
                animationSpec = tween(150),
                label = "segText",
            )

            Box(
                Modifier
                    .weight(1f)
                    .height(if (compact) 34.dp else 38.dp)
                    .clip(RoundedCornerShape(9.dp))
                    .background(bg)
                    .clickable { onSelect(index) },
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    label,
                    color = textColor,
                    style = PcType.BodySmall.copy(
                        fontSize = if (compact) 13.sp else 14.sp,
                        fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Medium,
                    ),
                    maxLines = 1,
                )
            }
        }
    }
}

// ── chrome ───────────────────────────────────────────────────────────────────

@Composable
fun PcTopBar(
    title: String,
    modifier: Modifier = Modifier,
    compact: Boolean = false,
    trailing: @Composable (RowScope.() -> Unit)? = null,
) {
    Row(
        modifier
            .fillMaxWidth()
            .height(if (compact) 46.dp else 56.dp)
            .padding(start = if (compact) 16.dp else 20.dp, end = if (compact) 12.dp else 16.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        AnimatedContent(
            targetState = title,
            transitionSpec = {
                fadeIn(tween(180, easing = FastOutSlowInEasing)) togetherWith
                    fadeOut(tween(130, easing = FastOutSlowInEasing))
            },
            label = "PcTopBarTitle",
            modifier = Modifier.weight(1f),
        ) { titleText ->
            if (compact) {
                Text(
                    titleText,
                    color = PcColors.Ink,
                    style = PcType.Screen.copy(fontSize = 19.sp, lineHeight = 23.sp),
                )
            } else {
                ScreenTitle(titleText)
            }
        }
        trailing?.invoke(this)
    }
}

@Composable
fun IconAction(
    icon: DrawableResource,
    contentDescription: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    tint: Color = PcColors.InkSoft,
) {
    Box(
        modifier
            .size(44.dp)
            .clip(CircleShape)
            .clickable(onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        PcIcon(icon, contentDescription, size = 22.dp, tint = tint)
    }
}
