package com.natvlabs.messagelink.ui

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * Sharing into Message Link: which conversation it goes to, newest first, with a search; what was shared then waits in that conversation's composer until
 * Send. Nothing is sent from here.
 */
@Composable
fun ShareSheet(store: InboxStore, shared: InboxStore.Shared, onPick: (String) -> Unit, onDismiss: () -> Unit) {
    var query by remember { mutableStateOf("") }
    val sheet = MaterialTheme.colorScheme.surfaceContainerLow
    val words = query.trim()
    // Never a Hermes thread: nothing shared or forwarded reaches Hermes, so a share never hands what came from elsewhere to an assistant.
    val chats = store.chats.filter { !it.archived && !it.hermes && it.members.any { member -> member.blocked == null } && (words.isEmpty() || it.title.contains(words, true)) }
        .sortedByDescending { it.lastActivity ?: java.time.Instant.MAX }
    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = sheet, sheetState = rememberWholeSheetState()) {
        Text("Send to", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(start = Grid.margin + 8.dp))
        Text(
            what(shared), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2,
            overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(start = Grid.margin + 8.dp, end = Grid.margin, top = 4.dp, bottom = 16.dp),
        )
        Surface(
            color = MaterialTheme.colorScheme.surfaceContainerHighest, shape = CircleShape,
            modifier = Modifier.padding(horizontal = Grid.margin).fillMaxWidth().height(Grid.search),
        ) {
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(horizontal = Grid.margin)) {
                Icon(Symbols.Search, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
                Spacer(Modifier.width(Grid.margin))
                Box(Modifier.weight(1f)) {
                    if (query.isEmpty()) Text("Search conversations", color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodyLarge)
                    BasicTextField(
                        value = query, onValueChange = { query = it }, singleLine = true,
                        textStyle = MaterialTheme.typography.bodyLarge.copy(color = MaterialTheme.colorScheme.onSurface),
                        cursorBrush = SolidColor(MaterialTheme.colorScheme.primary), modifier = Modifier.fillMaxWidth().testTag("share.search"),
                    )
                }
            }
        }
        Spacer(Modifier.height(8.dp))
        LazyColumn(Modifier.padding(bottom = 16.dp).imePadding()) {
            items(chats, key = { it.id }) { chat ->
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.fillMaxWidth().clickable { onPick(chat.id) }.height(Grid.row).padding(horizontal = Grid.margin),
                ) {
                    ChatAvatar(chat, Grid.avatar, ring = sheet)
                    Spacer(Modifier.width(Grid.textStart - Grid.margin - Grid.avatar))
                    Column(Modifier.weight(1f)) {
                        Text(chat.title, style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(chat.services.joinToString(" · ") { it.title }, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            }
        }
    }
}

// "2 photos and some words", "A link", "notes.pdf".
private fun what(shared: InboxStore.Shared): String {
    val files = shared.files
    val pictures = files.count { it.isPicture }
    val things = when {
        files.isEmpty() -> null
        files.size == 1 -> if (pictures == 1) "A photo" else files[0].name
        pictures == files.size -> "${files.size} photos"
        else -> "${files.size} files"
    }
    val text = shared.text.takeIf { it.isNotBlank() }?.let { if (it.startsWith("http")) "a link" else "some words" }
    return listOfNotNull(things, text).joinToString(" and ").replaceFirstChar { it.uppercase() }.ifEmpty { "Nothing could be read." }
}
