package com.natvlabs.messagelink.ui.conversation

import androidx.compose.animation.Crossfade
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.size
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.ui.common.statusWord
import com.natvlabs.messagelink.ui.theme.Symbols

/** The statuses that ask for attention: they stay words, in the error colour, below the message they belong to. */
fun Status.asksAttention() = this == Status.Failed || this == Status.Unknown || this == Status.Unconfirmed

/** The message is known to have reached the other side: the newest one's receipt goes once an answer comes after it. */
fun Status?.arrived() = this == Status.Delivered || this == Status.Read

/** Below the bubble (or its reactions). */
val ReceiptGap = 5.5.dp

/**
 * The receipt as an icon, with Delivery status as text off: the app's own checks rather than Google Messages' overlapping circles, which claimed Google's
 * look under every service's messages. Sending is a clock, Sent one check, Delivered two, all in [ReceiptInk]'s quiet grey, and Read
 * two in its full ink; a failure the error outline. Drawn at weight 600: 400's strokes are too thin at this size. The same shapes and colours as
 * the PC's ReceiptIcon. TalkBack reads the PC's word for the status.
 */
@Composable
fun ReceiptMark(status: Status, modifier: Modifier = Modifier) {
    val words = statusWord(status)
    val ink = ReceiptInk.of(MaterialTheme.colorScheme.surface.luminance() < .5f)
    val error = MaterialTheme.colorScheme.error
    // One status gives way to the next by crossfading in place (Sending to Sent to Delivered to Read) rather than swapping in a frame.
    Crossfade(
        status, modifier.size(ReceiptSize).semantics { contentDescription = words }.testTag("status"),
        MaterialTheme.motionScheme.fastEffectsSpec(), label = "receipt",
    ) { status ->
        val (symbol, tint) = when (status) {
            Status.Sending, Status.Unconfirmed -> Symbols.ReceiptSending to ink.quiet
            Status.Sent -> Symbols.ReceiptSent to ink.quiet
            Status.Delivered -> Symbols.ReceiptDelivered to ink.quiet
            Status.Read -> Symbols.ReceiptDelivered to ink.read
            Status.Failed, Status.Unknown -> Symbols.ErrorOutline to error
        }
        Icon(symbol, null, Modifier.fillMaxSize(), tint = tint)
    }
}

/**
 * The receipt's two inks, the same on every phone and the PC: a quiet grey until read, then the theme's full ink (white in dark, near-black in light). No
 * colour: the wallpaper's (as the PC's Windows accent) can be a pale teal that jars in a dark theme, and Google's blue is Google's look alone. Grey
 * then white says read without guessing only with the grey well below white.
 */
data class ReceiptInk(val quiet: Color, val read: Color) {
    companion object {
        private val Dark = ReceiptInk(Color.White.copy(alpha = .42f), Color.White)
        private val Light = ReceiptInk(Color.Black.copy(alpha = .38f), Color(0xFF1A1A1A))
        fun of(dark: Boolean) = if (dark) Dark else Light
    }
}

/** The receipt's size, whatever it shows, so a status changing in place never moves it. */
val ReceiptSize = 16.dp
