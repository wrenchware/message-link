package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.FilterChip
import androidx.compose.material3.ListItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.ReactionBy
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.SheetRowColours
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import com.natvlabs.messagelink.ui.theme.Grid

/** What a tap on a message's reactions opens, given the messages they are on; null where they can't be tapped (selecting messages, a copy being lifted). */
val LocalReactionsTap = staticCompositionLocalOf<((List<Message>) -> Unit)?> { null }

/**
 * Who reacted to [messages] with what, as the screen shows it: what the server named, with this account's reaction as it is being shown until the server's copy catches up.
 * A reaction taken away here leaves at once, and one just made is here at once, though the service has not answered yet. This account comes first.
 */
internal fun reactionRows(messages: List<Message>): List<ReactionBy> = reactionRowsOn(messages).map { it.second }

/**
 * [reactionRows] with the id of the message each is on, so taking one away goes to that message alone: a tile's photos behind "+N" can carry the same
 * emoji from someone else, and react() on one of those would add this account's to it rather than take one away.
 */
internal fun reactionRowsOn(messages: List<Message>): List<Pair<String, ReactionBy>> {
    val rows = messages.flatMap { message ->
        val named = message.reactedBy.toMutableList()
        val shown = message.reactions.groupingBy { it }.eachCount()
        for (emoji in (shown.keys + named.map { it.emoji }).distinct()) {
            val have = named.count { it.emoji == emoji }
            val want = shown[emoji] ?: 0
            if (want > have) repeat(want - have) { named += ReactionBy(emoji, null) }
            else repeat(have - want) { named.remove(named.firstOrNull { it.emoji == emoji && it.person == null } ?: named.last { it.emoji == emoji }) }
        }
        named.map { message.id to it }
    }
    return rows.sortedBy { it.second.person != null }
}

/** Whether this account's [row] on message [messageId] can be taken away: only where that message itself offers it ([removable], each message's own). */
internal fun canRemoveReaction(messageId: String, row: ReactionBy, removable: Map<String, Set<String>>): Boolean =
    row.person == null && row.emoji in removable[messageId].orEmpty()

/** One conversation's people as "All" and each emoji with its count, the commonest first, for the row of filters: nothing to choose between with one emoji. */
internal fun reactionFilters(rows: List<ReactionBy>): List<Pair<String, Int>> =
    rows.groupingBy { it.emoji }.eachCount().toList().sortedByDescending { it.second }

/**
 * What a tap on a message's reactions slides up, as Google Messages shows who reacted (support.google.com/messages/answer/9827088): each person with their emoji, this account first.
 * With several emoji, a row of them narrows the list. A reaction of this account's says it can be taken away where the service allows it ([removable]), and a tap does.
 */
@Composable
fun ReactionsSheet(messages: List<Message>, removable: Map<String, Set<String>>, onRemove: (messageId: String, emoji: String) -> Unit, onDismiss: () -> Unit) {
    val placed = reactionRowsOn(messages)
    val rows = placed.map { it.second }
    val filters = reactionFilters(rows)
    var only by rememberSaveable { mutableStateOf<String?>(null) }
    // The emoji chosen may have just gone, the last of it taken away.
    val chosen = only?.takeIf { emoji -> rows.any { it.emoji == emoji } }
    val colours = SheetRowColours()
    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = MaterialTheme.colorScheme.surfaceContainerLow, sheetState = rememberWholeSheetState(), modifier = Modifier.testTag("reactions.sheet")) {
        Column(Modifier.fillMaxWidth().padding(bottom = 24.dp)) {
            Text("Reactions", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(horizontal = Grid.margin, vertical = 8.dp))
            if (filters.size > 1) Row(
                Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = Grid.margin).testTag("reactions.filters"),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                FilterChip(selected = chosen == null, onClick = { only = null }, label = { Text("All ${rows.size}") })
                filters.forEach { (emoji, count) ->
                    FilterChip(selected = chosen == emoji, onClick = { only = emoji }, label = { Text("$emoji $count") })
                }
            }
            LazyColumn(Modifier.heightIn(max = 420.dp).padding(top = 4.dp)) {
                items(placed.filter { chosen == null || it.second.emoji == chosen }) { (messageId, row) ->
                    val canRemove = canRemoveReaction(messageId, row, removable)
                    ListItem(
                        headlineContent = { Text(row.person?.name ?: "You") },
                        supportingContent = if (canRemove) ({ Text("Tap to remove") }) else null,
                        leadingContent = { PersonAvatar(row.person ?: YOU, 40.dp) },
                        trailingContent = { Text(row.emoji, fontSize = 24.sp) },
                        colors = colours,
                        modifier = Modifier.testTag("reactions.row").let { if (canRemove) it.clickable(onClickLabel = "Remove your reaction") { onRemove(messageId, row.emoji) } else it },
                    )
                }
            }
        }
    }
}

private val YOU = Person("you", "You", com.natvlabs.messagelink.live.tintOf("you"))
