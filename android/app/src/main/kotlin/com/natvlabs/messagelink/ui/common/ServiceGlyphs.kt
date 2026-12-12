package com.natvlabs.messagelink.ui.common

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathFillType
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Fill
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.foundation.background
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Service

// The PC's service marks (ServiceBadge.cs): each service's own mark in one colour, as the services' Android apps draw their
// notification and themed icons, from the same path data in the same 24-unit box, so the two apps mark a
// service the same way.

// Each mark's paths with the scale and offset that set it in the box's middle 17.6 units (Messenger's round bubble a little
// larger, Voice's handset from the older 20-unit drawing).
private class Glyph(
    val fills: List<Path>, val strokes: List<Path> = emptyList(), val dots: List<Pair<Offset, Float>> = emptyList(),
    val scale: Float = MARK / 24f, val offset: Float = 3.2f,
)

private const val MARK = 17.6f

private fun path(data: String, evenOdd: Boolean = false) =
    PathParser().parsePathString(data).toPath().apply { if (evenOdd) fillType = PathFillType.EvenOdd }

private val glyphs: Map<Service, Glyph> by lazy {
    mapOf(
        // Google Messages' own list badge: a wide bubble whose left side sweeps down into a tail just left of centre.
        Service.GoogleMessages to Glyph(
            fills = listOf(path("M9.6,3.8 H14.75 A6.25,6.25 0 0 1 14.75,16.3 H11.5 V20.5 Q11.5,21.3 10.9,20.8 L4.9,14.6 C3.7,13.4 3,11.8 3,10.1 C3,6.6 6,3.8 9.6,3.8 Z")),
        ),
        // The bubble with its bolt as a hole.
        Service.Messenger to Glyph(
            fills = listOf(path(
                "M12,2 C6.36,2 2,6.13 2,11.7 C2,14.61 3.19,17.14 5.14,18.87 C5.3,19.01 5.4,19.22 5.41,19.44 L5.46,21.22 C5.48,21.79 6.06,22.16 6.58,21.93 L8.56,21.06 C8.73,20.98 8.92,20.97 9.09,21.02 C10,21.27 10.97,21.4 12,21.4 C17.64,21.4 22,17.27 22,11.7 C22,6.13 17.64,2 12,2 Z " +
                    "M6,14.54 L8.94,9.88 A1.5,1.5 0 0 1 11.11,9.48 L13.45,11.23 A0.6,0.6 0 0 0 14.17,11.23 L17.33,8.83 C17.75,8.51 18.3,9.01 18.02,9.46 L15.08,14.12 A1.5,1.5 0 0 1 12.91,14.52 L10.57,12.77 A0.6,0.6 0 0 0 9.85,12.77 L6.69,15.17 C6.27,15.49 5.72,14.99 6,14.54 Z",
                evenOdd = true)),
            scale = MARK / 24f * 1.08f, offset = 3.2f - MARK / 24f * 0.96f,
        ),
        Service.GoogleVoice to Glyph(
            fills = listOf(
                path("M5.5,4 H7.2 L8.5,7.5 L6.9,9 C7.9,10.9 9.2,12.2 11,13 L12.5,11.4 L16,12.8 V14.4 Q16,16 14.3,16 C8.4,16 4,11.6 4,5.7 Q4,4 5.5,4 Z"),
                path("M11,4 V8.5 H15.5 C15.5,6 13.5,4 11,4 Z"),
            ),
            scale = MARK / 24f * 1.4f, offset = 3.2f - MARK / 24f * 2.4f,
        ),
        Service.Instagram to Glyph(
            fills = emptyList(),
            strokes = listOf(
                path("M8.4,3.2 H15.6 A5.2,5.2 0 0 1 20.8,8.4 V15.6 A5.2,5.2 0 0 1 15.6,20.8 H8.4 A5.2,5.2 0 0 1 3.2,15.6 V8.4 A5.2,5.2 0 0 1 8.4,3.2 Z"),
                path("M16.1,12 A4.1,4.1 0 1 1 7.9,12 A4.1,4.1 0 1 1 16.1,12 Z"),
            ),
            dots = listOf(Offset(17.1f, 6.9f) to 1.45f),
        ),
        // Hermes: the wing from Hermes Agent's own site, traced in a few curves. 20 units tall, so set in 17.6.
        Service.Hermes to Glyph(
            fills = listOf(path(
                "M17.94,2 C13,4.5 8.6,8 6.6,11.5 C5.25,13.5 5.52,15.5 6.47,17 L7.14,19.4 L6.06,19.9 L7.28,22 C8.63,20.5 10.11,18.5 10.79,16.6 " +
                    "C11.33,15.6 11.87,14.8 12.14,14.1 C14.43,12.8 16.86,11.3 17.94,9.4 C16.32,10.7 14.6,11.6 13.2,12 C15.51,9.8 17.81,7.8 18.62,5.9 " +
                    "C16.86,7.6 14.8,9 12.8,9.8 C15.65,7.2 17.67,4.8 17.94,2 Z")),
            scale = MARK / 20f, offset = 12f - 12f * MARK / 20f,
        ),
    )
}

/** The service's mark alone, in [ink], for menus, chips and avatar badges; the mark fills the middle 17.6 of [size]'s 24 units. */
@Composable
fun ServiceGlyph(service: Service, ink: Color, modifier: Modifier = Modifier, size: Dp = 18.dp) {
    val glyph = remember(service) { glyphs.getValue(service) }
    Canvas(modifier.size(size)) {
        val unit = this.size.minDimension / 24f
        scale(unit, unit, pivot = Offset.Zero) {
            translate(glyph.offset, glyph.offset) {
                scale(glyph.scale, glyph.scale, pivot = Offset.Zero) {
                    glyph.fills.forEach { drawPath(it, ink, style = Fill) }
                    glyph.strokes.forEach { drawPath(it, ink, style = Stroke(2.5f, join = StrokeJoin.Round)) }
                    glyph.dots.forEach { (centre, radius) -> drawCircle(ink, radius, centre) }
                }
            }
        }
    }
}

/** Whether conversations' pictures carry their service's badge (Settings, Appearance; the PC's Show service badges). */
val LocalServiceBadges = androidx.compose.runtime.compositionLocalOf { true }

/**
 * The badge at an avatar's corner, as the PC marks a service: the mark in the secondary text colour (the primary one is
 * brighter than the names) on a disc in [ring], the colour behind the avatar, which cuts it out of the
 * picture. A merged conversation shows the link mark.
 */
@Composable
fun ServiceBadge(service: Service?, ring: Color, modifier: Modifier = Modifier, size: Dp = 16.dp) {
    val ink = MaterialTheme.colorScheme.onSurfaceVariant
    val outer = size + 4.dp
    Box(modifier.size(outer).clip(CircleShape).background(ring), contentAlignment = Alignment.Center) {
        if (service == null) Icon(Symbols.Link, null, tint = ink, modifier = Modifier.size(outer * 0.74f))
        else ServiceGlyph(service, ink, size = outer)
    }
}
