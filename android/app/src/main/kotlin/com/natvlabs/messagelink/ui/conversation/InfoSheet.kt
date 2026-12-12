package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Icon
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemColors
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.common.SheetRowColours
import com.natvlabs.messagelink.ui.common.clockTime
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import com.natvlabs.messagelink.ui.common.statusWord
import com.natvlabs.messagelink.ui.theme.Grid
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

/**
 * Google Messages' Info for one message: when it was sent (or received), its service, whether its conversation is end-to-end encrypted, and for a sent
 * message how far it got, with the read time where the service gave one. In a group, who has read it, by name, and how many have it delivered: the
 * delivery data counts deliveries without naming them, so they are not named here. Whatever the phone was not told is left out rather than guessed.
 */
@Composable
fun MessageInfoSheet(chat: Chat, message: Message, onDismiss: () -> Unit) {
    val sheet = MaterialTheme.colorScheme.surfaceContainerLow
    val quiet = MaterialTheme.colorScheme.onSurfaceVariant
    val rows = SheetRowColours()
    val delivery = message.delivery
    val member = chat.members.firstOrNull { it.chatId != null && it.chatId == message.chatId } ?: chat.members.singleOrNull()
    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = sheet, sheetState = rememberWholeSheetState(), modifier = Modifier.testTag("message.info")) {
        Column(Modifier.verticalScroll(rememberScrollState()).padding(bottom = 24.dp)) {
            Text("Info", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(horizontal = Grid.margin, vertical = 8.dp))
            Line(
                headline = { Text(fullWhen(message.time)) },
                overlineContent = { Text(if (message.outgoing) "Sent" else "Received") },
                leadingContent = { Icon(Symbols.Schedule, null, tint = quiet) },
                colors = rows, modifier = Modifier.testTag("info.time"),
            )
            if (message.edited) Line(
                headline = { Text("Edited after it was sent") },
                leadingContent = { Icon(Symbols.Edit, null, tint = quiet) },
                colors = rows, modifier = Modifier.testTag("info.edited"),
            )
            if (!message.outgoing && chat.group) message.sender?.let { from ->
                Line(
                    headline = { Text(from.name) },
                    overlineContent = { Text("From") },
                    leadingContent = { PersonAvatar(from, 24.dp) },
                    colors = rows,
                )
            }
            Line(
                headline = { Text(serviceWords(message)) },
                overlineContent = { Text("Service") },
                leadingContent = { ServiceGlyph(message.service, quiet, size = 24.dp) },
                colors = rows, modifier = Modifier.testTag("info.service"),
            )
            // Only a conversation the server says is encrypted says so: false is also what an unanswered question looks like.
            if (member?.encrypted == true) Line(
                headline = { Text("End-to-end encrypted") },
                leadingContent = { Icon(Symbols.Lock, null, tint = quiet) },
                colors = rows, modifier = Modifier.testTag("info.encrypted"),
            )
            val status = message.status.takeIf { message.outgoing }
            if (status != null) {
                // A read time is the one reader's in a conversation with one person; a group's single time names nobody, so it is not shown.
                val readAt = delivery?.seenAt?.takeIf { status == Status.Read && !chat.group }?.let { LocalDateTime.ofInstant(it, ZoneId.systemDefault()) }
                Line(
                    headline = {
                        Text(
                            if (readAt != null) "${statusWord(status)} · ${fullWhen(readAt)}" else statusWord(status),
                            color = if (status.asksAttention()) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface,
                        )
                    },
                    overlineContent = { Text("Status") },
                    leadingContent = {
                        Box(Modifier.size(24.dp), contentAlignment = Alignment.Center) {
                            if (status.asksAttention()) Icon(Symbols.ErrorOutline, null, tint = MaterialTheme.colorScheme.error)
                            else ReceiptMark(status, Modifier.size(20.dp))
                        }
                    },
                    colors = rows, modifier = Modifier.testTag("info.status"),
                )
            }
            if (message.outgoing && chat.group && delivery != null) {
                val readers = chat.people.filter { delivery.seenBy[it.id] == true }
                // Everyone who has read it has it; the count is shown only where it says more than the readers do (the services count deliveries
                // their own way, and the sample server's 1 beside three readers reads as a contradiction).
                val delivered = delivery.deliveredParticipantCount?.takeIf { it > readers.size }
                if (readers.isNotEmpty()) {
                    Heading("Read by")
                    readers.forEach { person ->
                        Line(
                            headline = { Text(person.name) },
                            leadingContent = { PersonAvatar(person, 40.dp) },
                            colors = rows, modifier = Modifier.testTag("info.reader"),
                        )
                    }
                }
                if (delivered != null) {
                    Heading("Delivered")
                    Line(
                        headline = { Text(if (delivered == 1) "To 1 person" else "To $delivered people") },
                        leadingContent = { Box(Modifier.size(40.dp), contentAlignment = Alignment.Center) { Icon(Symbols.Person, null, tint = quiet) } },
                        colors = rows, modifier = Modifier.testTag("info.delivered"),
                    )
                }
            }
            Spacer(Modifier.height(8.dp))
        }
    }
}

@Composable
private fun Heading(text: String) {
    Text(text, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.padding(start = Grid.margin, end = Grid.margin, top = 16.dp, bottom = 4.dp))
}

/** "Google Messages · RCS" where the route it took is known, otherwise the service alone. */
private fun serviceWords(message: Message): String = when {
    message.service == Service.GoogleMessages && message.route == Route.Rcs -> "Google Messages · RCS"
    message.service == Service.GoogleMessages && message.route == Route.Sms -> "Google Messages · SMS"
    else -> message.service.title
}

private val longDate = DateTimeFormatter.ofLocalizedDate(FormatStyle.MEDIUM)

/** "Today · 5:40 PM", "Yesterday · 9:02 AM", otherwise the whole date: Info is where the exact day is read. */
private fun fullWhen(time: LocalDateTime, today: LocalDate = LocalDate.now()): String {
    val day = when (time.toLocalDate()) {
        today -> "Today"
        today.minusDays(1) -> "Yesterday"
        else -> time.format(longDate)
    }
    return "$day · ${clockTime(time)}"
}

/** One line of the sheet: an expressive list row on the sheet's own color, taking no taps. */
@Composable
private fun Line(
    headline: @Composable () -> Unit, colors: ListItemColors, modifier: Modifier = Modifier,
    overlineContent: (@Composable () -> Unit)? = null, leadingContent: (@Composable () -> Unit)? = null,
) = ListItem(modifier = modifier, overlineContent = overlineContent, leadingContent = leadingContent, colors = colors, content = headline)
