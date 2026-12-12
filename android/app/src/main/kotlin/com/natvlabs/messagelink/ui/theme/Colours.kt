package com.natvlabs.messagelink.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.geometry.center
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.LinearGradientShader
import androidx.compose.ui.graphics.Shader
import androidx.compose.ui.graphics.ShaderBrush
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.compositeOver
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.graphics.toArgb
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.sin
import com.natvlabs.messagelink.model.LabelColour
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Service

// The PC's colours, value for value, where Material leaves room for them: sent bubbles (BubbleColours.cs), label pills
// (LabelStore.cs). Initials avatars are Google's tonal circles (AvatarColours). Everything else comes from the wallpaper.

/**
 * Sent bubbles in the PC's default service colours: Google by the
 * route it went by, the others one colour each, so a merged thread shows each message's service at a glance. The PC's own choices in Settings
 * stay on the PC. Received bubbles sit one step above the thread, in Material's ink for that container.
 */
object BubbleColours {
    // The PC's defaults: deeper in dark, every one under white; between strong and pale in light, the blues set apart by
    // lightness and hue (RCS the darkest, Messenger sky, SMS the palest periwinkle).
    fun sent(service: Service, route: Route?, dark: Boolean): Color = Color(
        when (service) {
            Service.GoogleMessages -> when (route) {
                Route.Rcs -> if (dark) 0xFF073580 else 0xFF2C5BB0
                Route.Sms -> if (dark) 0xFF5A86CC else 0xFFC4D4F7
                else -> if (dark) 0xFF25426E else 0xFFDDE2EA
            }
            Service.Messenger -> if (dark) 0xFF0A72B8 else 0xFF7CCBF7
            Service.Instagram -> if (dark) 0xFF7A36AD else 0xFFD3B3EE
            Service.GoogleVoice -> if (dark) 0xFF106A2F else 0xFFA8DDB5
            // Hermes in amber, apart from every other service's blue, purple and green.
            Service.Hermes -> if (dark) 0xFF8A5A00 else 0xFFF2CF7E
        }
    )

    /**
     * White wherever it holds 3:1 on the fill, as Messenger's own app writes on its blue (the near-black that reads a little better there looks
     * wrong); otherwise the light theme's black at 89% laid over it, or white if that reads better still.
     */
    fun sentInk(fill: Color): Color {
        if (contrast(fill, Color.White) >= 3f) return Color.White
        val dark = Color.Black.copy(alpha = 0.89f).compositeOver(fill)
        return if (contrast(fill, Color.White) >= contrast(fill, dark)) Color.White else dark
    }

    /**
     * What a bubble is painted with: a received one its [fill]; a sent one its fill fading darker toward the bottom right, as the PC's
     * BubbleColours.Fade draws it: Messages for Web's RCS angle and stops, but only ever darker than the fill, about a twentieth
     * in dark and a thirtieth in light, so it can barely be told, and under the dark ink only as far as that ink still reads. [fill] stays the solid
     * for the send button, dots and badges, and decides the ink.
     */
    fun paint(fill: Color, outgoing: Boolean, dark: Boolean): Brush {
        if (!outgoing) return SolidColor(fill)
        val ink = sentInk(fill)
        var amount = if (dark) 0.05f else 0.03f
        var to = darker(fill, amount)
        while (ink != Color.White && amount > 0f && contrast(to, ink) < 4.5f) to = darker(fill, maxOf(0f, (amount - 0.01f).also { amount = it }))
        return Fade(fill, to)
    }

    // The fill moved toward black by [amount], channel by channel in sRGB, rounded to whole steps as the PC's CardTinting.Mix rounds them.
    private fun darker(fill: Color, amount: Float): Color {
        fun step(channel: Float) = Math.round(channel * 255f * (1f - amount)) / 255f
        return Color(step(fill.red), step(fill.green), step(fill.blue))
    }

    /** A CSS linear gradient at 130deg on whatever size it fills: the line runs through the centre and reaches the far corners, as a browser draws it. */
    private data class Fade(val from: Color, val to: Color) : ShaderBrush() {
        override fun createShader(size: Size): Shader {
            val radians = Math.toRadians(130.0)
            val dx = sin(radians).toFloat()
            val dy = -cos(radians).toFloat()
            val half = (abs(size.width * dx) + abs(size.height * dy)) / 2
            val centre = size.center
            return LinearGradientShader(
                Offset(centre.x - dx * half, centre.y - dy * half), Offset(centre.x + dx * half, centre.y + dy * half),
                listOf(from, from, to, to), listOf(0f, 0.30f, 0.95f, 1f),
            )
        }
    }

    val received: Color @Composable get() = MaterialTheme.colorScheme.surfaceContainerHigh
    val receivedInk: Color @Composable get() = MaterialTheme.colorScheme.onSurface

    /**
     * A reaction's round badge: the received bubble a tenth of the way to its ink, as the PC's BubbleColours.ReactionBadge, so it
     * stands a step past the bubble on either side's message, lighter in dark and darker in light. Google Messages' is tone 22 on its tone-12 bubble;
     * this app's is tone 17, so a fixed tone 22 (surfaceContainerHighest) would barely show where it overlaps one.
     */
    val reactionBadge: Color @Composable get() = receivedInk.copy(alpha = 0.1f).compositeOver(received)

    /**
     * A service's name written in its colour on [background] (Send's change-of-service card), as the PC's BubbleColours.TagInk: the sent colour where it
     * reads at 4.5:1, else its lightness moved toward the readable side in small steps, so the hue still says which service it is.
     */
    fun tagInk(service: Service, route: Route?, dark: Boolean, background: Color): Color {
        val fill = sent(service, route, dark)
        if (contrast(fill, background) >= 4.5f) return fill
        val darker = contrast(Color.Black, background) >= contrast(Color.White, background)
        val hsl = FloatArray(3)
        androidx.core.graphics.ColorUtils.colorToHSL(fill.toArgb(), hsl)
        for (step in 1..100) {
            val next = Color(androidx.core.graphics.ColorUtils.HSLToColor(floatArrayOf(hsl[0], hsl[1], (hsl[2] + (if (darker) -step else step) * 0.01f).coerceIn(0f, 1f))))
            if (contrast(next, background) >= 4.5f) return next
        }
        return if (darker) Color.Black else Color.White
    }

    private fun contrast(a: Color, b: Color): Float {
        val (x, y) = a.luminance() to b.luminance()
        return (maxOf(x, y) + 0.05f) / (minOf(x, y) + 0.05f)
    }
}

object LabelColours {
    private val light = mapOf(
        LabelColour.Red to (0xFFF9DADD to 0xFFA4262C), LabelColour.Orange to (0xFFFBDFCB to 0xFF8A3A0A),
        LabelColour.Yellow to (0xFFF8EBB5 to 0xFF6B5300), LabelColour.Green to (0xFFD3EDD1 to 0xFF1E6B22),
        LabelColour.Teal to (0xFFCCEBE9 to 0xFF0B6464), LabelColour.Blue to (0xFFD3E4F6 to 0xFF184F87),
        LabelColour.Purple to (0xFFE3D8F3 to 0xFF5B3494), LabelColour.Pink to (0xFFF6D7E7 to 0xFF98285E),
    )
    private val dark = mapOf(
        LabelColour.Red to (0xFF4A2426 to 0xFFF4B9BD), LabelColour.Orange to (0xFF4A2D1A to 0xFFF6C8A4),
        LabelColour.Yellow to (0xFF423814 to 0xFFEEDC98), LabelColour.Green to (0xFF1E3A20 to 0xFFA6DDA8),
        LabelColour.Teal to (0xFF173938 to 0xFF9CDCD8), LabelColour.Blue to (0xFF1C3250 to 0xFFAACDF2),
        LabelColour.Purple to (0xFF33284A to 0xFFD2C0F0), LabelColour.Pink to (0xFF45223A to 0xFFF1B7D5),
    )

    /** The pill's fill and its text. */
    fun of(colour: LabelColour, isDark: Boolean): Pair<Color, Color> =
        (if (isDark) dark else light).getValue(colour).let { Color(it.first) to Color(it.second) }
}

/**
 * A person without a photo: Google Messages' tonal circles rather than the PC's muted greys under white, which look heavy in light. Eight
 * hues, each a soft fill under a dark letter in light and a deep one under a pale letter in dark, so a person keeps one colour in both.
 */
object AvatarColours {
    // Blue, teal, green, amber, orange, rose, purple, slate: fill and letter.
    private val light = listOf(
        0xFFD3E3FD to 0xFF0B3E78, 0xFFC2EBE6 to 0xFF004F49, 0xFFCDEBCB to 0xFF1D5321, 0xFFF8E2B8 to 0xFF5C4200,
        0xFFFFDCC8 to 0xFF6E2F0A, 0xFFF9D7E2 to 0xFF7A1F43, 0xFFE5DBF6 to 0xFF4A2E7E, 0xFFDAE2EC to 0xFF2D3E52,
    )
    private val dark = listOf(
        0xFF284777 to 0xFFD3E3FD, 0xFF1C4B47 to 0xFFBFEDE7, 0xFF2A4B2C to 0xFFCDEBCB, 0xFF54401A to 0xFFF8E2B8,
        0xFF5A3322 to 0xFFFFDCC8, 0xFF5A2A3B to 0xFFF9D7E2, 0xFF433461 to 0xFFE5DBF6, 0xFF37475A to 0xFFDAE2EC,
    )

    /** The circle's fill and its letter's colour for a person's [tint]. */
    fun of(tint: Int, isDark: Boolean): Pair<Color, Color> =
        (if (isDark) dark else light)[Math.floorMod(tint, light.size)].let { Color(it.first) to Color(it.second) }
}

