package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.snapshotFlow
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Status

/**
 * Star in the long-press menu (Google Messages' Star), kept in the PC's Saved Messages: Unstar on a message already saved, here or on the PC. Offered for
 * any message the server holds that is not taken back, as the PC's Save is; a send still on its way has no server copy to save yet.
 */
internal fun starAction(store: InboxStore, chatId: String, message: Message, act: (() -> Unit) -> Unit): MessageAction? {
    val saved = store.isSaved(chatId, message)
    if (!saved && (message.note || message.scheduledFor != null || message.status == Status.Sending || message.status == Status.Failed)) return null
    return if (saved) MessageAction(Symbols.Star, "Unstar", "message.unstar") { act { store.setSaved(chatId, message, false) } }
    else MessageAction(Symbols.StarOutline, "Star", "message.star") { act { store.setSaved(chatId, message, true) } }
}

private const val OPEN_AT_PAGES = 10
private const val OPEN_AT_PAGES_INSTAGRAM = 3

/**
 * A message asked for from Saved Messages or a search result: once its row is in the thread it is scrolled to and lit, as a tapped quote is. One
 * older than what is loaded is read back to, at most [OPEN_AT_PAGES] tries. Further back than that it says so, and the conversation stays as it opens.
 */
@Composable
internal fun OpenAtSaved(store: InboxStore, chat: Chat, listState: LazyListState, indexOf: (String) -> Int, light: (String) -> Unit, onTooFar: () -> Unit = {}) {
    val asked = store.openAt?.takeIf { it.first == chat.id }
    val latest by rememberUpdatedState(chat)
    val find by rememberUpdatedState(indexOf)
    LaunchedEffect(asked) {
        val id = asked?.second ?: return@LaunchedEffect
        // Instagram's reads are kept few on purpose, and each of its pages can be a request. A person asked for this, but not for all of them.
        val limit = if (latest.members.any { it.service == com.natvlabs.messagelink.model.Service.Instagram }) OPEN_AT_PAGES_INSTAGRAM else OPEN_AT_PAGES
        var pages = 0
        while (true) {
            snapshotFlow { latest.loaded && latest.fresh }.first { it }
            val index = find(id)
            if (index >= 0) {
                store.openAt = null
                listState.scrollToItem(index)
                light(id)
                return@LaunchedEffect
            }
            if (!latest.olderAvailable || pages >= limit) {
                store.openAt = null
                if (latest.olderAvailable) onTooFar()
                return@LaunchedEffect
            }
            pages++
            store.loadOlderAndWait(latest.id)
            // The rows are drawn from what that read, a frame or so after it answers.
            delay(100)
        }
    }
}
