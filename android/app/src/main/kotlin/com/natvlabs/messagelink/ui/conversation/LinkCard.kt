package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.LinkSite
import com.natvlabs.messagelink.model.SharedLinks
import com.natvlabs.messagelink.ui.common.RemotePicture
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.LocalDark
import com.natvlabs.messagelink.ui.theme.Symbols

/**
 * A shared link as Google Messages draws one: the page's picture across the card's whole width in its own shape, a play button on it when the link is a clip, the title in up to three lines, the description only when it adds to the title, and
 * the site's mark and host on the last line. The card is the size its picture's shape says from its first frame, so nothing moves when the picture arrives.
 */
@Composable
internal fun LinkCard(body: Body.Link, shape: Shape, maxWidth: Dp, onOpen: (() -> Unit)?, onLongPress: () -> Unit, modifier: Modifier = Modifier) {
    val width = minOf(maxWidth, Grid.linkCard)
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerHighest, shape = shape,
        modifier = modifier.width(width).clip(shape)
            .then(if (onOpen == null) Modifier else Modifier.combinedClickable(onClick = onOpen, onLongClick = onLongPress)),
    ) {
        Column {
            if (body.picture != null || body.art != 0) {
                val tall = width / linkAspect(body)
                Box(Modifier.fillMaxWidth().height(tall), contentAlignment = Alignment.Center) {
                    val fill = Modifier.fillMaxWidth().height(tall)
                    body.picture?.let { RemotePicture(it, fill) } ?: PhotoArt(body.art, fill)
                    if (body.video) Surface(shape = CircleShape, color = Color.Black.copy(alpha = 0.5f), modifier = Modifier.size(56.dp)) {
                        Box(contentAlignment = Alignment.Center) { Icon(Symbols.PlayArrow, "Video", tint = Color.White, modifier = Modifier.size(36.dp)) }
                    }
                }
            }
            Column(
                verticalArrangement = Arrangement.spacedBy(4.dp),
                modifier = Modifier.padding(start = Grid.bubblePadH, end = Grid.bubblePadH, top = 12.dp, bottom = 12.dp),
            ) {
                Text(body.title, style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Medium, color = MaterialTheme.colorScheme.onSurface,
                    maxLines = 3, overflow = TextOverflow.Ellipsis)
                body.description?.let {
                    Text(it, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
                }
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(top = 4.dp)) {
                    SiteMark(body.url?.let(SharedLinks::siteOf) ?: LinkSite.Other, Modifier.size(16.dp))
                    Text(body.site, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1,
                        overflow = TextOverflow.Ellipsis)
                }
                // The service's own button, as its app draws it. The whole card follows the link, so this is only drawn.
                body.action?.let { action ->
                    Surface(
                        color = MaterialTheme.colorScheme.onSurface.copy(alpha = 0.1f), shape = RoundedCornerShape(12.dp),
                        modifier = Modifier.padding(top = 8.dp).fillMaxWidth().testTag("link.action"),
                    ) {
                        Text(action, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurface, textAlign = TextAlign.Center,
                            maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp))
                    }
                }
            }
        }
    }
}

/**
 * The card's picture's width over its height: its own when the server knows it, else the shape such a link's picture usually has (upright for a reel or a
 * short, Open Graph's 1.91:1 otherwise). Kept between upright 9:16 and 2:1 wide, and never taller than [Grid.linkMediaMax], so one link never fills a screen.
 */
internal fun linkAspect(body: Body.Link): Float {
    val guess = body.aspect ?: if (body.url?.let(SharedLinks::upright) == true) 9f / 16f else 1.91f
    return guess.coerceIn(Grid.linkCard / Grid.linkMediaMax, 2f)
}

/** The site's mark on a card's last line, drawn here rather than read from the site: nothing is fetched from the phone. */
@Composable
private fun SiteMark(site: LinkSite, modifier: Modifier) {
    if (site == LinkSite.Other) {
        Icon(Symbols.Link, null, tint = MaterialTheme.colorScheme.onSurfaceVariant, modifier = modifier)
        return
    }
    val dark = LocalDark.current
    Canvas(modifier) {
        scale(size.minDimension / 24f, pivot = Offset.Zero) { drawMark(site, dark) }
    }
}

private fun path(data: String) = PathParser().parsePathString(data).toPath()

private val facebookF by lazy {
    path("M10.2,24 V13.2 H8.3 V10.4 H10.2 V8.6 C10.2,6.2 11.6,4.9 13.8,4.9 C14.6,4.9 15.4,5 15.8,5.1 V7.6 H14.5 C13.8,7.6 13.6,8 13.6,8.6 V10.4 H15.7 L15.3,13.2 H13.6 V24 Z")
}
private val tiktokNote by lazy {
    path("M13,5 H15.4 C15.6,6.8 16.8,8 18.6,8.2 V10.6 C17.4,10.6 16.3,10.2 15.4,9.6 V14.6 C15.4,17.1 13.4,19 11,19 C8.6,19 6.6,17.1 6.6,14.7 C6.6,12.3 8.6,10.4 11,10.4 C11.2,10.4 11.4,10.4 11.6,10.5 V12.9 C11.4,12.8 11.2,12.8 11,12.8 C9.9,12.8 9,13.6 9,14.7 C9,15.8 9.9,16.6 11,16.6 C12.1,16.6 13,15.7 13,14.6 Z")
}
private val xStroke by lazy { path("M6.3,6 H9.7 L17.7,18 H14.3 Z") }
private val youtubePlay by lazy { path("M10,9 L15.5,12 L10,15 Z") }

private fun DrawScope.drawMark(site: LinkSite, dark: Boolean) {
    val whole = Size(24f, 24f)
    when (site) {
        LinkSite.Facebook -> {
            drawCircle(Color(0xFF0866FF), 12f, Offset(12f, 12f))
            clipPath(Path().apply { addOval(androidx.compose.ui.geometry.Rect(0f, 0f, 24f, 24f)) }) { drawPath(facebookF, Color.White) }
        }
        LinkSite.Instagram -> {
            drawRoundRect(
                Brush.linearGradient(listOf(Color(0xFFFEDA75), Color(0xFFFA7E1E), Color(0xFFD62976), Color(0xFF962FBF), Color(0xFF4F5BD5)), Offset(0f, 24f), Offset(24f, 0f)),
                size = whole, cornerRadius = CornerRadius(6.5f),
            )
            drawRoundRect(Color.White, Offset(5f, 5f), Size(14f, 14f), CornerRadius(4.2f), style = Stroke(1.8f))
            drawCircle(Color.White, 3.3f, Offset(12f, 12f), style = Stroke(1.8f))
            drawCircle(Color.White, 1.1f, Offset(16.2f, 7.8f))
        }
        LinkSite.YouTube -> {
            drawRoundRect(Color(0xFFFF0000), Offset(0f, 4.5f), Size(24f, 15f), CornerRadius(4.5f))
            drawPath(youtubePlay, Color.White)
        }
        LinkSite.TikTok -> {
            drawRoundRect(Color.Black, size = whole, cornerRadius = CornerRadius(6.5f))
            translate(-0.7f, -0.7f) { drawPath(tiktokNote, Color(0xFF25F4EE)) }
            translate(0.7f, 0.7f) { drawPath(tiktokNote, Color(0xFFFE2C55)) }
            drawPath(tiktokNote, Color.White)
        }
        LinkSite.X -> {
            // Black on a dark card would vanish, as X's own mark turns white there.
            val disc = if (dark) Color.White else Color.Black
            val ink = if (dark) Color.Black else Color.White
            drawCircle(disc, 12f, Offset(12f, 12f))
            drawPath(xStroke, ink)
            drawLine(ink, Offset(16.6f, 6.2f), Offset(7.4f, 17.8f), strokeWidth = 1.4f, cap = StrokeCap.Round)
        }
        LinkSite.Reddit -> {
            val orange = Color(0xFFFF4500)
            drawCircle(orange, 12f, Offset(12f, 12f))
            drawLine(Color.White, Offset(12f, 9.5f), Offset(13.1f, 5.6f), strokeWidth = 1f, cap = StrokeCap.Round)
            drawLine(Color.White, Offset(13.1f, 5.6f), Offset(16.2f, 6.3f), strokeWidth = 1f, cap = StrokeCap.Round)
            drawCircle(Color.White, 1.2f, Offset(16.8f, 6.4f))
            drawCircle(Color.White, 1.5f, Offset(6.4f, 11f))
            drawCircle(Color.White, 1.5f, Offset(17.6f, 11f))
            drawOval(Color.White, Offset(5.8f, 9.4f), Size(12.4f, 8.6f))
            drawCircle(orange, 1.1f, Offset(9.6f, 13f))
            drawCircle(orange, 1.1f, Offset(14.4f, 13f))
            drawArc(orange, 30f, 120f, false, Offset(9.4f, 13.2f), Size(5.2f, 2.8f), style = Stroke(0.8f, cap = StrokeCap.Round))
        }
        LinkSite.Other -> Unit
    }
}
