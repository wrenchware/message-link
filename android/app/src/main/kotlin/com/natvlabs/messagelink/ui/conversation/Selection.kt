package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.border
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.protocol.MessageActionOptions
import com.natvlabs.messagelink.ui.common.Tip

/** The check beside a message picked in selection mode, as Google Messages marks one: a filled circle in the accent colour, ringed in the thread's. */
@Composable
fun PickMark(modifier: Modifier = Modifier, ring: Color = MaterialTheme.colorScheme.surface) {
    Box(
        contentAlignment = Alignment.Center,
        modifier = modifier
            .size(24.dp)
            .border(2.dp, ring, CircleShape)
            .padding(2.dp)
            .background(MaterialTheme.colorScheme.primary, CircleShape)
            .testTag("select.mark"),
    ) { Icon(Symbols.Check, "Selected", Modifier.size(16.dp), MaterialTheme.colorScheme.onPrimary) }
}

/** What every picked message allows together; a message whose options the server has not answered yet (or could not) allows nothing. */
class PickedAllow(val words: String?, val deleteForMe: Boolean, val deleteForEveryone: Boolean)

/**
 * The picked messages' words in thread order, one per line, each after its sender's name in a group (You for this account's), as Google Messages copies
 * several; null when none of them has any.
 */
fun pickedWords(chat: Chat, picked: Set<String>): String? {
    val lines = chat.messages.filter { it.id in picked }.mapNotNull { m ->
        val words = wordsOf(m) ?: return@mapNotNull null
        if (!chat.group) words else "${if (m.outgoing) "You" else m.sender?.name ?: "Unknown"}: $words"
    }
    return lines.takeIf { it.isNotEmpty() }?.joinToString("\n")
}

fun pickedAllow(chat: Chat, picked: Set<String>, options: Map<String, MessageActionOptions?>): PickedAllow {
    val answered = picked.map { options[it] }
    val all = picked.isNotEmpty() && answered.none { it == null }
    return PickedAllow(
        pickedWords(chat, picked),
        deleteForMe = all && answered.all { it!!.canDeleteForMe },
        deleteForEveryone = all && answered.all { it!!.canDeleteForEveryone },
    )
}

/**
 * The top bar while messages are picked (Google Messages' selection bar): Close, "N selected", and what every picked message allows: Copy and Forward where
 * any of them has words, and Delete, offering for me and for everyone only where every one of them allows it.
 */
@Composable
fun SelectionBar(count: Int, allow: PickedAllow, bar: Color, onClose: () -> Unit, onCopy: () -> Unit, onForward: () -> Unit, onDelete: (everyone: Boolean) -> Unit) {
    TopAppBar(
        title = { Text("$count selected", modifier = Modifier.testTag("select.count")) },
        navigationIcon = {
            Tip("Close", above = false) { IconButton(onClick = onClose, Modifier.testTag("select.close")) { Icon(Symbols.Close, "Close") } }
        },
        actions = {
            if (allow.words != null) {
                Tip("Copy", above = false) { IconButton(onClick = onCopy, Modifier.testTag("select.copy")) { Icon(Symbols.ContentCopy, "Copy") } }
                Tip("Forward", above = false) { IconButton(onClick = onForward, Modifier.testTag("select.forward")) { Icon(Symbols.Forward, "Forward") } }
            }
            if (allow.deleteForMe || allow.deleteForEveryone) Box {
                var open by remember { mutableStateOf(false) }
                Tip("Delete", above = false) { IconButton(onClick = { open = true }, Modifier.testTag("select.delete")) { Icon(Symbols.Delete, "Delete") } }
                DropdownMenu(open, onDismissRequest = { open = false }) {
                    if (allow.deleteForMe) DropdownMenuItem(text = { Text("Delete for me") }, onClick = { open = false; onDelete(false) },
                        modifier = Modifier.testTag("select.delete.me"))
                    if (allow.deleteForEveryone) DropdownMenuItem(text = { Text("Delete for everyone") }, onClick = { open = false; onDelete(true) },
                        modifier = Modifier.testTag("select.delete.all"))
                }
            }
        },
        colors = TopAppBarDefaults.topAppBarColors(containerColor = bar, scrolledContainerColor = bar),
    )
}
