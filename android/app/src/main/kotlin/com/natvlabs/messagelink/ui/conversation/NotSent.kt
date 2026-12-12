package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.layout
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.SendNote
import com.natvlabs.messagelink.ui.common.SendNoteWords
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.Symbols

/**
 * What a Not sent row's buttons do, each with the send's id ([NotSent.sendId]): null in a thread drawn for show (the long-press menu's copy of a bubble),
 * where the row offers nothing.
 */
class NotSentActions(val retry: (String) -> Unit, val edit: (String) -> Unit, val remove: (String) -> Unit)

val LocalNotSentActions = staticCompositionLocalOf<NotSentActions?> { null }

/**
 * Under a send its service refused, the only place that says so: the error mark and Not sent in the error colour, the service's reason
 * after it, and Remove, Edit (words only) and Retry, as Send later's not-sent row offers its own. Retry sends it again from here; nothing goes back through
 * the message box, and nothing is sent again without the tap.
 */
@Composable
fun NotSentUnder(notSent: NotSent, maxBubble: Dp, modifier: Modifier = Modifier) {
    val error = MaterialTheme.colorScheme.error
    val quiet = MaterialTheme.colorScheme.onSurfaceVariant
    Column(horizontalAlignment = Alignment.End, modifier = modifier.testTag("notsent")) {
        Row(verticalAlignment = Alignment.Top, modifier = Modifier.padding(top = 6.dp, end = Grid.bubblePadH).widthIn(max = maxBubble)) {
            Icon(Symbols.ErrorOutline, null, Modifier.padding(top = 1.dp).size(14.dp), error)
            Spacer(Modifier.width(4.dp))
            Text(
                buildAnnotatedString {
                    withStyle(SpanStyle(color = error)) { append("Not sent") }
                    notSent.reason?.trim()?.ifEmpty { null }?.let { append(" · "); append(it) }
                },
                style = MaterialTheme.typography.labelSmall, color = quiet, modifier = Modifier.testTag("notsent.words"),
            )
        }
        val actions = LocalNotSentActions.current ?: return@Column
        // A text button's label sits 12 dp inside it; the row reaches out by that much so the last label ends on the margin like the bubble above it.
        Row(Modifier.layout { measurable, constraints ->
            val inset = 12.dp.roundToPx()
            val placeable = measurable.measure(constraints.copy(maxWidth = constraints.maxWidth + inset))
            layout(placeable.width - inset, placeable.height) { placeable.place(0, 0) }
        }) {
            TextButton(onClick = { actions.remove(notSent.sendId) }, Modifier.semantics { contentDescription = "Remove unsent message" }.testTag("notsent.remove")) { Text("Remove") }
            if (notSent.canEdit) TextButton(onClick = { actions.edit(notSent.sendId) }, Modifier.semantics { contentDescription = "Edit unsent message" }.testTag("notsent.edit")) { Text("Edit") }
            if (notSent.canRetry) TextButton(onClick = { actions.retry(notSent.sendId) }, Modifier.semantics { contentDescription = "Retry sending" }.testTag("notsent.retry")) { Text("Retry") }
        }
    }
}

/**
 * Over the message box: the server's records of sends from another device (or from before the app last started) that were turned down or may not have
 * gone, in the PC's words, with Dismiss, which takes them away for every device. Sends this phone shows on their own rows are never here.
 */
@Composable
fun SendNotesBanner(notes: List<SendNote>, onDismiss: () -> Unit, modifier: Modifier = Modifier) {
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerHigh,
        shape = RoundedCornerShape(16.dp),
        modifier = modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 6.dp).testTag("sendnotes"),
    ) {
        Column(Modifier.padding(start = 16.dp, top = 12.dp, end = 8.dp, bottom = 4.dp)) {
            Row(verticalAlignment = Alignment.Top, modifier = Modifier.padding(end = 8.dp)) {
                Icon(Symbols.ErrorOutline, null, Modifier.padding(top = 2.dp).size(20.dp), MaterialTheme.colorScheme.error)
                Spacer(Modifier.width(12.dp))
                Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    Text(SendNoteWords.title(notes), style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.onSurface)
                    Text(SendNoteWords.text(notes), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            TextButton(onClick = onDismiss, modifier = Modifier.align(Alignment.End).testTag("sendnotes.dismiss")) { Text("Dismiss") }
        }
    }
}
