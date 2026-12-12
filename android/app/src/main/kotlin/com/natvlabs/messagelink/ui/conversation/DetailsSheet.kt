package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.content.ClipData
import android.content.ClipboardManager
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.material3.CircularProgressIndicator
import com.natvlabs.messagelink.ui.common.MovingPicture
import com.natvlabs.messagelink.ui.common.moves
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.Menu
import com.natvlabs.messagelink.ui.common.MenuAction
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.RemotePicture
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.common.dayName
import com.natvlabs.messagelink.ui.common.sizeWords
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * A conversation's details, from a tap on its name: who it is with and on which services (with each one's number or handle), Call, Video call, Mute and
 * the rest of its actions, and the photos, clips and files shared in it, newest first. A photo opens in the viewer.
 *
 * Earlier pages of the conversation are read while the grid is short of a screen or scrolled near its end, as the PC's gallery reads them
 * (PhotoGalleryDialog.LoadEarlierAsync): drawn from what the thread has read alone, a conversation would show only its last few photos.
 */
@Composable
fun DetailsSheet(
    store: InboxStore, chat: Chat, preferred: com.natvlabs.messagelink.model.Member, onView: (String) -> Unit, onMore: () -> Unit, onDismiss: () -> Unit,
    /** Where each photo's tile is, for the viewer opened over the grid to grow out of and go back into; [viewing]'s tile is left empty meanwhile. */
    places: MutableMap<String, androidx.compose.ui.layout.LayoutCoordinates>? = null, viewing: String? = null,
) {
    val context = LocalContext.current
    val ways = remember(chat.members, chat.callOnly, chat.group, preferred.chatId) { callWays(context, chat, preferred) }
    val place = rememberPlaceCall()
    val photos = remember(chat.messages) { chat.messages.filter { it.scheduledFor == null && it.body is Body.Photo }.asReversed() }
    // A file deleted from the server's file store has nothing left to list; its message keeps the card that says so.
    val files = remember(chat.messages) { chat.messages.filter { it.scheduledFor == null && (it.body as? Body.File)?.deleted == false }.asReversed() }
    val grid = rememberLazyGridState()
    val latest by rememberUpdatedState(chat)
    val viewingNow by rememberUpdatedState(viewing)
    var reading by remember { mutableStateOf(false) }
    LaunchedEffect(chat.id) {
        // At most this many pages a look, so a long history of words alone is not read to its start for want of a photo.
        repeat(EARLIER_PAGES) {
            snapshotFlow {
                val info = grid.layoutInfo
                // Not while a photo is open over the grid: the grid is not being looked at then.
                viewingNow == null && latest.olderAvailable && (info.visibleItemsInfo.lastOrNull()?.index ?: 0) >= info.totalItemsCount - EARLIER_AHEAD
            }.first { it }
            val before = latest.messages.size
            reading = true
            store.loadOlder(chat.id)
            // A page that did not come (the read failed) ends the reading rather than asking again and again.
            val came = withTimeoutOrNull(15_000) { snapshotFlow { latest.messages.size != before || !latest.olderAvailable }.first { it } }
            reading = false
            if (came == null) return@LaunchedEffect
        }
    }
    val sheet = MaterialTheme.colorScheme.surfaceContainerLow
    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = sheet, sheetState = rememberWholeSheetState(),
        modifier = Modifier.testTag("details")) {
        LazyVerticalGrid(GridCells.Fixed(3), horizontalArrangement = Arrangement.spacedBy(4.dp), verticalArrangement = Arrangement.spacedBy(4.dp),
            modifier = Modifier.padding(horizontal = Grid.margin), state = grid) {
            item(span = { GridItemSpan(maxLineSpan) }) {
                Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.fillMaxWidth().padding(bottom = 16.dp)) {
                    ChatAvatar(chat, 96.dp, sheet)
                    Spacer(Modifier.height(12.dp))
                    Text(chat.title, style = MaterialTheme.typography.headlineSmall, textAlign = TextAlign.Center, maxLines = 2, overflow = TextOverflow.Ellipsis)
                    Text(
                        if (chat.group) "${chat.people.size + 1} people" else (chat.members + chat.callOnly).map { it.service }.distinct().joinToString(" · ") { it.title },
                        style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Spacer(Modifier.height(20.dp))
                    Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                        val calls = ways.filter { !it.video }
                        if (calls.isNotEmpty()) Box {
                            var choosing by remember { mutableStateOf(false) }
                            Round(Symbols.Call, "Call") { if (calls.size == 1) place(calls[0]) else choosing = true }
                            CallMenu(calls, choosing, { choosing = false }, place)
                        }
                        ways.firstOrNull { it.video }?.let { way -> Round(Symbols.Videocam, "Video") { place(way) } }
                        // A round button has one word under its icon, so the More menu's Unmute beside it names a timed mute's end.
                        if (chat.muted) Round(Symbols.NotificationsOff, "Unmute") { store.setMuted(chat.id, false, null) }
                        else Round(Symbols.Notifications, "Mute") { store.setMuted(chat.id, true, null) }
                        Round(Symbols.MoreHoriz, "More", onMore)
                    }
                }
            }
            // "Service" rather than "On", which reads as a switch that is on.
            item(span = { GridItemSpan(maxLineSpan) }) {
                Heading(when {
                    chat.merged -> "Merged from"
                    (chat.members + chat.callOnly).map { it.service }.distinct().size > 1 -> "Services"
                    else -> "Service"
                })
            }
            items(chat.members + chat.callOnly, span = { GridItemSpan(maxLineSpan) }) { member ->
                // A tap asks rather than dials: Call rings at once, too much for a row someone may only have wanted the number from.
                val number = member.phone?.takeIf(String::isNotBlank)
                var asking by remember { mutableStateOf(false) }
                Box {
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp))
                        .then(if (number != null) Modifier.clickable { asking = true }.testTag("details.number") else Modifier).padding(vertical = 8.dp)) {
                        ServiceGlyph(member.service, MaterialTheme.colorScheme.onSurfaceVariant, size = 24.dp)
                        Spacer(Modifier.width(16.dp))
                        Column(Modifier.weight(1f)) {
                            Text(if (member.service == Service.GoogleMessages) "Google Messages · ${member.routeName()}" else member.service.title,
                                style = MaterialTheme.typography.bodyLarge)
                            val reach = number?.let(::phoneText) ?: member.instagramName?.let { "@$it" }
                            listOfNotNull(member.title?.takeIf { chat.merged }, reach, member.blocked).joinToString(" · ").takeIf { it.isNotEmpty() }?.let {
                                Text(it, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
                            }
                        }
                        if (chat.pinnedRoute == member.chatId) Text("Always", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.primary)
                    }
                    if (number != null) Menu(expanded = asking, onDismiss = { asking = false }) {
                        val call = callWayTo(ways, number)
                        val count = if (call != null) 2 else 1
                        call?.let { way ->
                            MenuAction("Call", 0, count, onClick = { asking = false; place(way) }, leading = { Icon(Symbols.Call, null) })
                        }
                        MenuAction("Copy number", count - 1, count, onClick = {
                            asking = false
                            context.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Number", phoneText(number)))
                        }, leading = { Icon(Symbols.ContentCopy, null) })
                    }
                }
            }
            if (chat.group) {
                item(span = { GridItemSpan(maxLineSpan) }) { Heading("People") }
                // You first, as Google Messages lists a group: the count above includes you, so "4 people" never stands over three names.
                item(span = { GridItemSpan(maxLineSpan) }) {
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp).testTag("details.you")) {
                        PersonAvatar(com.natvlabs.messagelink.model.Person("you", "", 0), 40.dp)
                        Spacer(Modifier.width(16.dp))
                        Text("You", style = MaterialTheme.typography.bodyLarge)
                    }
                }
                items(chat.people, span = { GridItemSpan(maxLineSpan) }) { person ->
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp)) {
                        PersonAvatar(person, 40.dp)
                        Spacer(Modifier.width(16.dp))
                        Text(person.name, style = MaterialTheme.typography.bodyLarge)
                    }
                }
            }
            if (photos.isNotEmpty()) {
                item(span = { GridItemSpan(maxLineSpan) }) { Heading("Photos and videos") }
                items(photos, key = { "photo:" + it.id }) { message ->
                    val body = message.body as Body.Photo
                    Box(Modifier.aspectRatio(1f)
                        .then(if (places != null) Modifier.onPlaced { places[message.id] = it } else Modifier)
                        .graphicsLayer { alpha = if (message.id == viewing) 0f else 1f }
                        .clip(RoundedCornerShape(8.dp)).clickable { onView(message.id) }.testTag("details.photo")) {
                        body.picture?.let { if (it.moves) MovingPicture(it, Modifier.fillMaxSize()) else RemotePicture(it, Modifier.fillMaxSize()) } ?: PhotoArt(body.art, Modifier.fillMaxSize())
                        if (body.video && body.picture?.moves != true) Icon(Symbols.PlayArrow, "Video", tint = Color.White, modifier = Modifier.align(Alignment.Center).size(32.dp))
                    }
                }
            }
            if (files.isNotEmpty()) {
                item(span = { GridItemSpan(maxLineSpan) }) { Heading("Files") }
                items(files, key = { "file:" + it.id }, span = { GridItemSpan(maxLineSpan) }) { message ->
                    val body = message.body as Body.File
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp)) {
                        Icon(Symbols.InsertDriveFile, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
                        Spacer(Modifier.width(16.dp))
                        Column(Modifier.weight(1f)) {
                            Text(body.name, style = MaterialTheme.typography.bodyLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
                            Text(listOfNotNull(body.size?.let { sizeWords(it) }, dayName(message.time.toLocalDate())).joinToString(" · "),
                                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                }
            }
            if (reading) item(span = { GridItemSpan(maxLineSpan) }) {
                Box(Modifier.fillMaxWidth().padding(vertical = 16.dp), contentAlignment = Alignment.Center) { CircularProgressIndicator(Modifier.size(24.dp), strokeWidth = 2.dp) }
            }
            if (photos.isEmpty() && files.isEmpty() && !reading && !chat.olderAvailable) item(span = { GridItemSpan(maxLineSpan) }) {
                Text("Photos and files shared here show up here.", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(vertical = 16.dp))
            }
            item(span = { GridItemSpan(maxLineSpan) }) { Spacer(Modifier.height(24.dp)) }
        }
    }
}

@Composable
private fun Heading(text: String) {
    Text(text, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary, modifier = Modifier.padding(top = 16.dp, bottom = 4.dp))
}

@Composable
private fun Round(icon: ImageVector, label: String, onClick: () -> Unit) {
    Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.width(72.dp)) {
        Surface(shape = CircleShape, color = MaterialTheme.colorScheme.secondaryContainer, onClick = onClick, modifier = Modifier.size(52.dp).testTag("details.${label.lowercase()}")) {
            Box(contentAlignment = Alignment.Center) { Icon(icon, label, tint = MaterialTheme.colorScheme.onSecondaryContainer) }
        }
        Spacer(Modifier.height(6.dp))
        Text(label, style = MaterialTheme.typography.labelMedium)
    }
}
/**
 * Hands [number] to the phone's own Contacts app, which opens the contact that has it or offers to make one, so Message Link needs no contacts
 * permission. A contact saved to the Google account reaches Google Messages and Google Voice, and the PC with them. With no contact to show, the
 * form opens at once (no "Add to contacts?" first), with [name] filled in: one given in Message Link (contactOffers), never the bare number. A phone
 * whose Contacts app does not answer that request is given the new-contact form instead, which does not look for the number first.
 */
internal fun addToContacts(context: android.content.Context, number: String, name: String?) {
    val named = name?.takeIf(String::isNotBlank)
    fun android.content.Intent.filled() = apply { named?.let { putExtra(android.provider.ContactsContract.Intents.Insert.NAME, it) } }
    val show = android.content.Intent(android.provider.ContactsContract.Intents.SHOW_OR_CREATE_CONTACT, android.net.Uri.fromParts("tel", number, null))
        .putExtra(android.provider.ContactsContract.Intents.EXTRA_FORCE_CREATE, true).filled()
    val insert = android.content.Intent(android.provider.ContactsContract.Intents.Insert.ACTION).apply {
        type = android.provider.ContactsContract.RawContacts.CONTENT_TYPE
        putExtra(android.provider.ContactsContract.Intents.Insert.PHONE, number)
    }.filled()
    for (intent in listOf(show, insert)) {
        try { context.startActivity(intent); return } catch (_: android.content.ActivityNotFoundException) {}
    }
}

// Pages of earlier history read at most for one look at the details, and how many tiles before the grid's end the next is asked for.
private const val EARLIER_PAGES = 40
private const val EARLIER_AHEAD = 9
