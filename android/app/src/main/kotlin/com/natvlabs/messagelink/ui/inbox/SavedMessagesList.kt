package com.natvlabs.messagelink.ui.inbox

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.CustomAccessibilityAction
import androidx.compose.ui.semantics.customActions
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.tintOf
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.SavedItem
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.relativeTime
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * Saved Messages: every starred message, newest saved first, here and on the PC (its Saved Messages). Each row is the conversation's picture and the name
 * it was saved under, when the message was sent, and the message; a tap opens the conversation at it, the star unstars it. Reading the list opens nothing
 * and marks nothing read, as on the PC.
 */
@Composable
fun SavedMessagesList(store: InboxStore, onOpen: (SavedItem) -> Unit, modifier: Modifier = Modifier) {
    val query = store.query.trim()
    val matcher = com.natvlabs.messagelink.live.SearchText.Matcher(query)
    val items = store.saved.items.filter { item ->
        (store.service == null || item.message.service == store.service) &&
            (query.isEmpty() || matcher.matches(listOf(item.title, com.natvlabs.messagelink.live.SearchText.text(item.message.body), item.message.sender?.name)))
    }
    LazyColumn(
        contentPadding = PaddingValues(top = 8.dp, bottom = 24.dp + WindowInsets.navigationBars.asPaddingValues().calculateBottomPadding()),
        modifier = modifier.fillMaxSize(),
    ) {
        if (items.isEmpty()) item(key = "empty") {
            Text(
                if (store.saved.items.isEmpty()) "Star a message to keep it here. Touch and hold it, then Star." else "No saved messages match.",
                style = MaterialTheme.typography.bodyLarge,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(start = Grid.listTextStart, end = Grid.margin, top = 16.dp),
            )
        }
        items(items, key = { it.key }) { item -> SavedRow(store, item, onOpen = { onOpen(item) }, onUnstar = { store.unsave(item) }, Modifier.animateItem()) }
    }
}

@Composable
private fun SavedRow(store: InboxStore, item: SavedItem, onOpen: () -> Unit, onUnstar: () -> Unit, modifier: Modifier = Modifier) {
    val colours = MaterialTheme.colorScheme
    // The conversation as the list shows it now, for its picture (a merge's, with the badge of the service the message came by); one no longer listed is
    // drawn from the name it was saved under.
    val listed = store.listIdOf(item.chatId)?.let { store.chat(it) }
    val chat = listed?.let { c ->
        if (!c.merged) c else c.copy(members = c.members.filter { it.chatId == item.chatId }.ifEmpty { listOf(Member(item.message.service, chatId = item.chatId)) })
    } ?: standIn(item)
    Row(
        verticalAlignment = Alignment.Top,
        modifier = modifier
            .fillMaxWidth()
            .clickable(onClick = onOpen)
            .semantics { customActions = listOf(CustomAccessibilityAction("Unstar") { onUnstar(); true }) }
            .padding(start = Grid.margin, top = 12.dp, bottom = 12.dp)
            .testTag("saved.row"),
    ) {
        ChatAvatar(chat, Grid.listAvatar, ring = colours.surface)
        Spacer(Modifier.width(16.dp))
        Column(Modifier.weight(1f).padding(top = 2.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(item.title, style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f, fill = false))
                Spacer(Modifier.width(8.dp))
                Text(relativeTime(item.message.time, com.natvlabs.messagelink.ui.common.LocalMinute.current), style = MaterialTheme.typography.labelMedium, color = colours.onSurfaceVariant, maxLines = 1)
            }
            Text(
                com.natvlabs.messagelink.live.RowSummary.words(item.message, chat.group, members = emptyList()),
                style = MaterialTheme.typography.bodyMedium,
                color = colours.onSurfaceVariant,
                maxLines = 3,
                overflow = TextOverflow.Ellipsis,
            )
        }
        IconButton(onClick = onUnstar, modifier = Modifier.padding(end = 4.dp).testTag("saved.unstar")) {
            Icon(Symbols.Star, "Unstar", tint = colours.primary)
        }
    }
}

// The name the message was saved under, its first letter on its tint, and its service's badge.
private fun standIn(item: SavedItem) = Chat(
    id = item.chatId,
    title = item.title,
    people = listOf(Person(item.chatId, item.title, tintOf(item.chatId))),
    members = listOf(Member(item.message.service, chatId = item.chatId)),
    messages = emptyList(),
)
