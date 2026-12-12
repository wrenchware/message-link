package com.natvlabs.messagelink.ui.inbox

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.HistorySearch
import com.natvlabs.messagelink.live.SearchText
import com.natvlabs.messagelink.live.MessageMatch
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.LocalMinute
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.relativeTime
import com.natvlabs.messagelink.ui.theme.Grid
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

/**
 * Search's results, drawn as the list's rows are: the conversation's picture with its service, its name, and for a message the
 * list's short time and the words around the match, the matched words in bold. Nothing above them but a thin line while the server is still asked;
 * what the server could not search is said under the results, and that it keeps no history only when nothing was found.
 */
@Composable
internal fun SearchResultsList(store: InboxStore, state: LazyListState, onOpen: (Chat) -> Unit) {
    val conversations = store.visible()
    val messages = store.messageMatches()
    var reading by remember(store.query) { mutableStateOf<MessageMatch?>(null) }
    val searching = store.searchingHistory || store.searchingMessages
    val found = conversations.isNotEmpty() || messages.isNotEmpty()
    val ring = MaterialTheme.colorScheme.surface
    val now = LocalMinute.current
    LaunchedEffect(store.query.trim(), store.view, store.service) { state.scrollToItem(0) }
    LazyColumn(state = state, contentPadding = PaddingValues(top = 8.dp, bottom = 96.dp), modifier = Modifier.fillMaxSize().testTag("search.results")) {
        if (searching) item("loading") { LinearProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 4.dp).testTag("search.loading")) }
        if (conversations.isNotEmpty()) item("conversations") { SectionLabel("Conversations") }
        items(conversations, key = { "chat:${it.id}" }) { chat ->
            ResultRow(chat, ring, Modifier.clickable { onOpen(chat) }.testTag("search.chat"), title = chat.title,
                lines = 1, words = AnnotatedString(chat.services.joinToString(" · ") { it.title }))
        }
        if (messages.isNotEmpty()) item("messages") { SectionLabel("Messages") }
        items(messages, key = { "message:${it.key}" }) { match ->
            val words = snippet(SearchText.text(match.message.body), store.query)
            ResultRow(match.chat, ring, Modifier.clickable { reading = match }.testTag("search.message"), title = match.chat.title,
                time = relativeTime(match.message.time, now), lines = 2,
                words = highlighted(words, store.query, MaterialTheme.colorScheme.onSurface))
        }
        if (!found && !searching) item("empty") {
            Text("No results found.", modifier = Modifier.padding(horizontal = Grid.margin, vertical = 16.dp), color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        // A source that failed is worth saying beside results; that the server keeps no history is not, once something was found here.
        store.historyWarning?.takeIf { !(found && it == HistorySearch.NoHistory) }?.let { warning ->
            item("warning") {
                Column(Modifier.padding(horizontal = Grid.margin, vertical = 8.dp).testTag("search.warning")) {
                    Text(warning, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    if (warning != HistorySearch.NoHistory) TextButton(onClick = store::retryHistorySearch, modifier = Modifier.padding(top = 4.dp)) { Text("Try again") }
                }
            }
        }
        if (store.moreHistoryAvailable) item("more") {
            TextButton(onClick = store::loadMoreHistory, enabled = !store.loadingMoreHistory, modifier = Modifier.padding(horizontal = Grid.margin - 12.dp).testTag("search.more")) {
                Text(if (store.loadingMoreHistory) "Loading…" else "Load more messages")
            }
        }
    }
    reading?.let { match ->
        // A saved hit may be years older than the thread's newest page. Show the actual hit before offering to open that thread.
        AlertDialog(onDismissRequest = { reading = null }, title = { Text(match.chat.title) },
            text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                Text("${match.message.service.title} · ${match.message.time.format(DateTimeFormatter.ofLocalizedDateTime(FormatStyle.MEDIUM))}", style = MaterialTheme.typography.labelMedium)
                SelectionContainer { Text(SearchText.text(match.message.body), modifier = Modifier.padding(top = 12.dp)) }
            } },
            confirmButton = { TextButton(onClick = {
                val current = store.listIdOf(match.message.chatId ?: match.chat.id)?.let(store::chat)
                if (current != null) onOpen(current) else store.openSearchConversation(match)
                reading = null
            }) { Text("Open conversation") } },
            dismissButton = { TextButton(onClick = { reading = null }) { Text("Close") } })
    }
}

/** One result on the list's grid: the picture centred on its line, the name from the names' line, the time at the far edge. */
@Composable
private fun ResultRow(chat: Chat, ring: Color, modifier: Modifier, title: String, words: AnnotatedString, lines: Int, time: String? = null) {
    Row(verticalAlignment = Alignment.CenterVertically, modifier = modifier.fillMaxWidth().heightIn(min = Grid.listRow).padding(horizontal = Grid.margin, vertical = 8.dp)) {
        SafeAvatar(chat, Grid.listAvatar, ring)
        Spacer(Modifier.width(Grid.listTextStart - Grid.margin - Grid.listAvatar))
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.Center) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(title, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f))
                time?.let { Text(it, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1,
                    modifier = Modifier.padding(start = 8.dp)) }
            }
            Text(words, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = lines,
                overflow = TextOverflow.Ellipsis)
        }
    }
}

// A conversation found only in the server's history may come without its people; the person glyph stands in rather than nothing.
@Composable
private fun SafeAvatar(chat: Chat, size: Dp, ring: Color) {
    if (chat.people.isEmpty()) PersonAvatar(Person("", "", 0), size) else ChatAvatar(chat, size, ring)
}

@Composable private fun SectionLabel(text: String) = Text(text, style = MaterialTheme.typography.labelLarge,
    color = MaterialTheme.colorScheme.primary, modifier = Modifier.padding(horizontal = Grid.margin, vertical = 8.dp))

/** [text] with every word the search matched (each searched word starting it, as SearchText matches) in bold and [ink]. */
internal fun highlighted(text: String, query: String, ink: Color): AnnotatedString {
    val terms = SearchText.words(query)
    if (terms.isEmpty()) return AnnotatedString(text)
    return buildAnnotatedString {
        var at = 0
        for (word in Regex("[\\p{L}\\p{N}]+").findAll(text)) {
            val normal = SearchText.words(word.value).firstOrNull() ?: continue
            if (terms.none { normal.startsWith(it) }) continue
            append(text.substring(at, word.range.first))
            withStyle(SpanStyle(color = ink, fontWeight = FontWeight.SemiBold)) { append(word.value) }
            at = word.range.last + 1
        }
        append(text.substring(at))
    }
}

internal fun snippet(text: String, query: String): String {
    if (text.length <= 240) return text
    val term = SearchText.words(query).firstOrNull() ?: return text.take(240) + "…"
    // Find in the original text so accents cannot shift the character offset used for the displayed excerpt.
    val match = Regex("[\\p{L}\\p{N}]+").findAll(text).firstOrNull { SearchText.words(it.value).any { word -> word.startsWith(term) } }
    val start = ((match?.range?.first ?: 0) - 60).coerceAtLeast(0)
    return (if (start > 0) "…" else "") + text.drop(start).take(240) + if (start + 240 < text.length) "…" else ""
}
