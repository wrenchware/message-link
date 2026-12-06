package com.wrenchware.messages.ui

import com.wrenchware.messages.ui.theme.Symbols
import com.wrenchware.messages.ui.conversation.addToContacts
import com.wrenchware.messages.ui.conversation.phoneText
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Checkbox
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.wrenchware.messages.InboxStore
import com.wrenchware.messages.LabelChoice
import com.wrenchware.messages.live.LabelEdits
import com.wrenchware.messages.live.MergeEdits
import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.LabelColour
import com.wrenchware.messages.model.Service
import com.wrenchware.messages.ui.common.SheetRowColours
import com.wrenchware.messages.ui.common.unmuteWords
import com.wrenchware.messages.ui.common.rememberWholeSheetState
import com.wrenchware.messages.ui.theme.Grid
import com.wrenchware.messages.ui.theme.LabelColours
import kotlinx.coroutines.launch
import java.time.Instant
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

// What a conversation offers, as the PC's conversation menu has it (MainWindow.ChatMenu.cs), in its order and words: the merge's own actions, then Pin,
// Mute, Labels, Remind me later, Mark as unread and Archive. Each is the person's own setting, kept on the server's shared rows so the PC shows it too,
// and nothing is sent to a contact. One sheet, from a long press in the list and the conversation's More.

private sealed interface Page {
    data object Main : Page
    data object Mute : Page
    data object Remind : Page
    data object Labels : Page
    data object NewLabel : Page
    data class EditLabel(val label: com.wrenchware.messages.LabelChoice) : Page
    /** [refused]: conversations whose Google Voice history a merge holds already, asked as the page opens (MergeEdits.mergedVoiceHistories). */
    data class Merge(val refused: Set<String>) : Page
    data object Remove : Page
    // Which of the conversation's numbers to add, when it has more than one.
    data class Contact(val offers: List<ContactOffer>) : Page
    data object Name : Page
}

/** The actions of [chat]. [onLeave] is asked to leave the conversation first when it is marked unread (reading it would undo the mark at once). */
@Composable
fun ChatActionsSheet(store: InboxStore, chat: Chat, onDismiss: () -> Unit, onLeave: (() -> Unit)? = null, onRepeats: (() -> Unit)? = null) {
    var page by remember { mutableStateOf<Page>(Page.Main) }
    var confirmUnmerge by remember { mutableStateOf(false) }
    var confirmDelete by remember { mutableStateOf(false) }
    var confirmBlock by remember { mutableStateOf(false) }
    val sheet = rememberWholeSheetState()
    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = sheet, modifier = Modifier.testTag("chat.actions")) {
        Text(chat.title, style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis,
            // In line with the icons below it.
            modifier = Modifier.padding(start = Grid.margin, end = Grid.margin, bottom = 8.dp))
        AnimatedContent(page, label = "actions") { now ->
            Column {
                when (now) {
                    Page.Main -> MainPage(store, chat, onDismiss, onLeave, go = { page = it }, unmerge = { confirmUnmerge = true }, delete = { confirmDelete = true }, block = { confirmBlock = true }, repeats = onRepeats)
                    Page.Mute -> SubPage("Mute", back = { page = Page.Main }) {
                        // The PC's lengths (MainWindow.TimedMute), counted from the tap.
                        listOf("For 1 hour" to 3_600L, "For 8 hours" to 28_800L, "For 1 week" to 604_800L, "Until I unmute" to null).forEach { (words, seconds) ->
                            Action(null, words, "mute.$words") { store.setMuted(chat.id, true, seconds?.let { Instant.now().plusSeconds(it) }); onDismiss() }
                        }
                    }
                    Page.Remind -> SubPage("Remind me later", back = { page = Page.Main }) {
                        remindChoices().forEach { (words, moment) -> Action(null, words, "remind.$words") { store.snooze(chat.id, moment); onDismiss() } }
                    }
                    Page.Labels -> LabelsPage(store, chat, back = { page = Page.Main }, newLabel = { page = Page.NewLabel }, edit = { page = Page.EditLabel(it) })
                    is Page.EditLabel -> EditLabelPage(store, now.label, back = { page = Page.Labels })
                    Page.NewLabel -> NewLabelPage(store, chat, back = { page = Page.Labels })
                    is Page.Merge -> MergePage(store, chat, now.refused, back = { page = Page.Main }, done = onDismiss)
                    Page.Name -> NamePage(store, chat, back = { page = Page.Main }, done = onDismiss)
                    is Page.Contact -> SubPage("Add to contacts", back = { page = Page.Main }) {
                        val context = androidx.compose.ui.platform.LocalContext.current
                        now.offers.forEach { offer ->
                            Action(null, phoneText(offer.number), "contact.${offer.number}") { addToContacts(context, offer.number, offer.name); onDismiss() }
                        }
                    }
                    Page.Remove -> SubPage("Remove a conversation", back = { page = Page.Main }) {
                        // Two must stay, so a merge of two offers Unmerge alone.
                        chat.members.forEach { member ->
                            val id = member.chatId ?: return@forEach
                            Action(Symbols.Remove, listOfNotNull(member.title, member.service.title).joinToString(" · "), "remove.$id") { store.removeFromMerge(chat.id, id); onDismiss() }
                        }
                    }
                }
            }
        }
        Spacer(Modifier.height(16.dp))
    }
    if (confirmUnmerge) AlertDialog(
        onDismissRequest = { confirmUnmerge = false },
        title = { Text("Unmerge this conversation?") },
        text = { Text("Its conversations are listed on their own again, each with this conversation's labels. Nothing is sent to anyone.") },
        confirmButton = { TextButton(onClick = { store.unmerge(chat.id); confirmUnmerge = false; onLeave?.invoke(); onDismiss() }) { Text("Unmerge") } },
        dismissButton = { TextButton(onClick = { confirmUnmerge = false }) { Text("Cancel") } },
    )
    if (confirmBlock) AlertDialog(
        onDismissRequest = { confirmBlock = false },
        title = { Text("Block and report spam?") },
        text = { Text("Your phone blocks this number, Google gets a spam report, and the conversation moves to Spam. Not spam moves it back and unblocks the number.") },
        confirmButton = {
            TextButton(
                onClick = { confirmBlock = false; store.setSpamSoon(chat.id, true); onDismiss() },
                modifier = Modifier.testTag("block.confirm"),
            ) { Text("Block", color = MaterialTheme.colorScheme.error) }
        },
        dismissButton = { TextButton(onClick = { confirmBlock = false }) { Text("Cancel") } },
    )
    // Asked as the PC asks, Cancel the default; the conversation leaves the screen first if it is open, as it is about to be gone.
    if (confirmDelete) AlertDialog(
        onDismissRequest = { confirmDelete = false },
        title = { Text("Delete this conversation?") },
        text = { Text(deleteQuestion(chat)) },
        confirmButton = {
            TextButton(
                onClick = {
                    confirmDelete = false
                    onLeave?.invoke()
                    val id = chat.id
                    store.deleteSoon(id)
                    onDismiss()
                },
                modifier = Modifier.testTag("delete.confirm"),
            ) { Text("Delete", color = MaterialTheme.colorScheme.error) }
        },
        dismissButton = { TextButton(onClick = { confirmDelete = false }) { Text("Cancel") } },
    )
}

@Composable
private fun MainPage(store: InboxStore, chat: Chat, dismiss: () -> Unit, leave: (() -> Unit)?, go: (Page) -> Unit, unmerge: () -> Unit, delete: () -> Unit, block: () -> Unit,
    repeats: (() -> Unit)? = null) {
    // The merge page opens once the server's list has said which Google Voice histories are merged already, so nothing it offers then goes.
    val scope = rememberCoroutineScope()
    val opening = remember { BooleanArray(1) }
    val toMerge = {
        if (!opening[0]) {
            opening[0] = true
            scope.launch { try { go(Page.Merge(store.mergedVoiceHistories())) } finally { opening[0] = false } }
        }
    }
    // A Hermes thread starts over on a fresh Hermes session, keeping what was said; its repeats are where the server keeps them.
    if (chat.hermes) {
        Action(Symbols.AddComment, "New conversation", "actions.hermes.new") { store.newHermesConversation(chat.members.single().chatId ?: chat.id); dismiss() }
        repeats?.let { Action(Symbols.Schedule, "Repeats", "actions.hermes.repeats", it) }
        HorizontalDivider(Modifier.padding(vertical = 4.dp))
    }
    if (chat.merged) {
        if (chat.members.size < 8) Action(Symbols.Add, "Add a conversation…", "actions.add", toMerge)
        if (chat.members.size >= 3) Action(Symbols.Remove, "Remove a conversation…", "actions.remove") { go(Page.Remove) }
        Action(Symbols.Merge, "Unmerge conversations…", "actions.unmerge", unmerge)
        HorizontalDivider(Modifier.padding(vertical = 4.dp))
    } else if (chat.canMerge) {
        Action(Symbols.Merge, "Merge with another conversation…", "actions.merge", toMerge)
        HorizontalDivider(Modifier.padding(vertical = 4.dp))
    }
    Action(Symbols.PushPin, if (chat.pinned) "Unpin" else "Pin", "actions.pin") { store.setPinned(chat.id, !chat.pinned); dismiss() }
    if (chat.muted) Action(Symbols.Notifications, unmuteWords(chat.mutedUntil), "actions.unmute") { store.setMuted(chat.id, false); dismiss() }
    else Action(Symbols.NotificationsOff, "Mute", "actions.mute") { go(Page.Mute) }
    Action(Symbols.Label, "Labels", "actions.labels") { go(Page.Labels) }
    // Facebook's own page for a Messenger conversation, with what this app cannot do there (a Marketplace chat's Mark as sold and Rate buyer); the PC's
    // MessengerWebLink.
    messengerPage(chat)?.let { page ->
        val links = androidx.compose.ui.platform.LocalUriHandler.current
        Action(Symbols.OpenInNew, "Open in Messenger", "actions.messenger") { runCatching { links.openUri(page) }; dismiss() }
    }
    if (chat.snoozed) Action(Symbols.Snooze, "Cancel reminder", "actions.unremind") { store.snooze(chat.id, null); dismiss() }
    else Action(Symbols.Snooze, "Remind me later", "actions.remind") { go(Page.Remind) }
    // Marked unread, it can be taken off without opening it, as the PC's Mark as read; otherwise, with nothing unread, it can be put on.
    if (chat.markedUnread) Action(Symbols.MarkChatRead, "Mark as read", "actions.read") { store.setMarkedUnread(chat.id, false); dismiss() }
    else if (chat.unread == 0) Action(Symbols.MarkChatUnread, "Mark as unread", "actions.unread") {
        leave?.invoke()
        store.setMarkedUnread(chat.id, true)
        dismiss()
    }
    // A number no contact has, saved in the phone's own Contacts app (contactOffers): a new contact, or added to an existing one with its Add to existing
    // (where a photo can be added too), asking which when there are several.
    val context = androidx.compose.ui.platform.LocalContext.current
    val offers = remember(chat.members, chat.callOnly, chat.group, chat.title) { contactOffers(chat) }
    when (offers.size) {
        0 -> Unit
        1 -> Action(Symbols.PersonAdd, "Add to contacts", "actions.contact") { addToContacts(context, offers[0].number, offers[0].name); dismiss() }
        else -> Action(Symbols.PersonAdd, "Add to contacts…", "actions.contact") { go(Page.Contact(offers)) }
    }
    // A name for the person, or for a group the conversation's, shown on every device, a Google Messages one-to-one too (never in the phone's contacts); in the PC's
    // words (ConversationMenu). A merge always has a name of its own, the merge's, so it offers Change alone, with no service name to go back to.
    if (chat.merged) Action(Symbols.Edit, "Change custom name…", "actions.name") { go(Page.Name) }
    else if (chat.nameId != null) {
        Action(Symbols.Edit, if (chat.customName) "Change custom name…" else "Set custom name…", "actions.name") { go(Page.Name) }
        if (chat.customName) Action(Symbols.Close, "Remove custom name", "actions.unname") { store.setName(chat, null); dismiss() }
    }
    // A photo for the person, or for a group or a merge the conversation's, shown on every device; in the PC's words. The sheet stays until the
    // picker answers, so what was picked has somewhere to go.
    chat.photoId?.let { id ->
        val pick = rememberLauncherForActivityResult(ActivityResultContracts.PickVisualMedia()) { uri -> if (uri != null) store.setPhoto(chat, uri); dismiss() }
        Action(Symbols.Image, if (id.startsWith("contact:")) "Choose contact photo…" else "Choose conversation photo…", "actions.photo") {
            pick.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly))
        }
        if (chat.customPhoto) Action(Symbols.AccountCircle, "Remove custom photo", "actions.unphoto") { store.setPhoto(chat, null); dismiss() }
    }
    // Instagram doesn't archive from Message Link, so its conversation alone is archived on the person's devices only. Hermes is never archived.
    val service = if (chat.merged) null else chat.members.singleOrNull()?.service
    if (chat.canArchive) Action(
        if (chat.archived) Symbols.Unarchive else Symbols.Archive,
        if (chat.archived) "Unarchive" else if (service?.archivesHere == true) "Archive on your devices" else "Archive", "actions.archive",
    ) { store.setArchived(chat.id, !chat.archived); dismiss() }
    // Out of the service's spam, as the PC's Not spam; neither Instagram's spam nor Hermes's is changed from here.
    if (chat.spam && service != Service.Instagram && service != Service.Hermes) Action(Symbols.Report, "Not spam", "actions.notspam") {
        store.setSpamSoon(chat.id, false)
        dismiss()
    }
    if (store.canBlock(chat)) Action(Symbols.Report, "Block and report spam…", "actions.block", block)
    if (store.canDelete(chat)) {
        HorizontalDivider(Modifier.padding(vertical = 4.dp))
        Action(Symbols.Delete, "Delete…", "actions.delete", delete)
    }
}

/** What Delete… asks, as the PC words it for each service (DeleteChatQuestion). */
private fun deleteQuestion(chat: Chat): String = when (chat.members.singleOrNull()?.service) {
    Service.Messenger -> "“${chat.title}” will be deleted from Messenger, along with its history in Message Link. This can't be undone."
    Service.GoogleVoice -> "“${chat.title}” will be deleted from your Google Voice account. The people in it keep their copy. This can't be undone."
    else -> "“${chat.title}” will be deleted from Google Messages on your phone. This can't be undone."
}

@Composable
private fun LabelsPage(store: InboxStore, chat: Chat, back: () -> Unit, newLabel: () -> Unit, edit: (com.wrenchware.messages.LabelChoice) -> Unit) {
    val labels = remember { store.labels() }
    val on = remember { mutableStateListOf<String>().apply { addAll(store.labelsOn(chat.id)) } }
    SubPage("Labels", back) {
        labels.forEach { label ->
            val checked = label.id in on
            ListItem(
                onClick = {
                    if (checked) on.remove(label.id) else on.add(label.id)
                    store.setLabel(chat.id, label.id, !checked)
                },
                leadingContent = { LabelDot(label.colour) },
                trailingContent = {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        // Renaming, recoloring or deleting it, for every conversation that wears it.
                        IconButton(onClick = { edit(label) }, Modifier.testTag("label.edit.${label.name}")) { Icon(Symbols.Edit, "Edit ${label.name}") }
                        Checkbox(checked = checked, onCheckedChange = null)
                    }
                },
                colors = SheetRowColours(),
                modifier = Modifier.testTag("label.${label.name}"),
            ) { Text(label.name) }
        }
        Action(Symbols.Add, "New label…", "labels.new", newLabel)
    }
}

@Composable
private fun NewLabelPage(store: InboxStore, chat: Chat, back: () -> Unit) {
    var name by remember { mutableStateOf("") }
    var colour by remember { mutableStateOf(LabelColour.Blue) }
    val others = remember { store.labels() }
    val taken = nameTaken(others, name, except = null)
    SubPage("New label", back) {
        LabelName(name, { name = it }, taken, "labels.name")
        ColourChoice(colour) { colour = it }
        Row(Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f)) {
            Spacer(Modifier.weight(1f))
            Button(
                onClick = { store.createLabel(name, colour, chat.id); back() }, enabled = name.isNotBlank() && !taken, modifier = Modifier.testTag("labels.create"),
            ) { Text("Create") }
        }
    }
}

/**
 * A name for the conversation, kept on every device and nowhere else; in the PC's words (ConversationMenu, MainWindow.ConversationNames). A merge's is the
 * merge's own, starting from the one it has; Save stays off while the box is blank, as there is no service name to go back to.
 */
@Composable
private fun NamePage(store: InboxStore, chat: Chat, back: () -> Unit, done: () -> Unit) {
    val named = chat.merged || chat.customName
    var name by remember { mutableStateOf(if (named) chat.title else "") }
    SubPage(if (named) "Change custom name" else "Set custom name", back) {
        OutlinedTextField(
            value = name, onValueChange = { name = it.take(com.wrenchware.messages.live.NameRows.MAX) }, label = { Text("Name") }, singleLine = true,
            supportingText = { Text("Kept in Message Link only. It isn't saved to your ${if (chat.merged) "accounts" else "account"} or sent to anyone.") },
            keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Words),
            modifier = Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f).testTag("name.field"),
        )
        Row(Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f)) {
            Spacer(Modifier.weight(1f))
            Button(onClick = { store.setName(chat, name); done() }, enabled = name.isNotBlank(), modifier = Modifier.testTag("name.save")) { Text("Save") }
        }
    }
}

/** A label's name and color, changed for every conversation that wears it, here and on the PC; or the label deleted, after asking as the PC asks. */
@Composable
private fun EditLabelPage(store: InboxStore, label: LabelChoice, back: () -> Unit, changed: (LabelChoice?) -> Unit = {}) {
    var name by remember { mutableStateOf(label.name) }
    var colour by remember { mutableStateOf(label.colour) }
    var deleting by remember { mutableStateOf(false) }
    val others = remember { store.labels() }
    val taken = nameTaken(others, name, except = label.id)
    SubPage("Edit label", back) {
        LabelName(name, { name = it }, taken, "labels.rename")
        ColourChoice(colour) { colour = it }
        Row(Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f), verticalAlignment = Alignment.CenterVertically) {
            TextButton(onClick = { deleting = true }, modifier = Modifier.testTag("labels.delete")) {
                Text("Delete", color = MaterialTheme.colorScheme.error)
            }
            Spacer(Modifier.weight(1f))
            Button(
                onClick = {
                    if (name.trim() != label.name) store.renameLabel(label.id, name)
                    if (colour != label.colour) store.recolourLabel(label.id, colour)
                    changed(label.copy(name = LabelEdits.cleanName(name) ?: label.name, colour = colour))
                    back()
                },
                enabled = name.isNotBlank() && !taken && (name.trim() != label.name || colour != label.colour),
                modifier = Modifier.testTag("labels.save"),
            ) { Text("Save") }
        }
    }
    if (deleting) {
        // How many lose it, counted as the PC counts them as it asks (LabelStore.DeleteQuestion).
        val wearing = remember { store.labelUses(label.id) }
        AlertDialog(
            onDismissRequest = { deleting = false },
            title = { Text("Delete “${label.name}”?") },
            text = {
                Text(when (wearing) {
                    0 -> "No conversations have this label."
                    1 -> "1 conversation will lose this label."
                    else -> "$wearing conversations will lose this label."
                })
            },
            confirmButton = {
                TextButton(
                    onClick = { deleting = false; store.deleteLabel(label.id); changed(null); back() }, modifier = Modifier.testTag("labels.delete.confirm"),
                ) { Text("Delete") }
            },
            dismissButton = { TextButton(onClick = { deleting = false }) { Text("Cancel") } },
        )
    }
}

// Two labels that read the same cannot be told apart, so a name another label has is refused as it is typed, in the PC's words (LabelStore.NameTaken).
private fun nameTaken(labels: List<LabelChoice>, name: String, except: String?): Boolean {
    val clean = LabelEdits.cleanName(name) ?: return false
    return labels.any { it.id != except && it.name.equals(clean, ignoreCase = true) }
}

@Composable
private fun LabelName(name: String, onName: (String) -> Unit, taken: Boolean, tag: String) = OutlinedTextField(
    value = name, onValueChange = { onName(it.take(LabelEdits.MAX_NAME)) }, label = { Text("Name") }, singleLine = true,
    isError = taken, supportingText = if (taken) ({ Text("A label with this name already exists.") }) else null,
    keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Words),
    modifier = Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f).testTag(tag),
)

@Composable
private fun ColourChoice(colour: LabelColour, onColour: (LabelColour) -> Unit) {
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(horizontal = Grid.margin * 1.5f, vertical = 16.dp)) {
        LabelColour.entries.forEach { c ->
            Box(
                Modifier.size(32.dp).background(LabelColours.of(c, isSystemInDarkTheme()).second, CircleShape).clickable { onColour(c) },
                contentAlignment = Alignment.Center,
            ) { if (c == colour) Icon(Symbols.Check, null, Modifier.size(18.dp), tint = MaterialTheme.colorScheme.surface) }
        }
    }
}

/**
 * Settings' labels, as the PC's Manage labels (behind its Labels menus): every label there is, each tapped to rename, recolor or delete it for every
 * conversation that wears it, here and on the PC. A label is made, and put on or taken off, from a conversation's own Labels.
 */
@Composable
fun ManageLabelsSheet(store: InboxStore, onDismiss: () -> Unit) {
    var editing by remember { mutableStateOf<LabelChoice?>(null) }
    // Read once, and changed here as each edit is made: the edit reaches the shared rows a moment later, on the inbox's own thread.
    val labels = remember { mutableStateListOf<LabelChoice>().apply { addAll(store.labels()) } }
    val sheet = rememberWholeSheetState()
    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = sheet, modifier = Modifier.testTag("labels.manage")) {
        Text("Labels", style = MaterialTheme.typography.titleMedium, modifier = Modifier.padding(start = Grid.margin, end = Grid.margin, bottom = 8.dp))
        AnimatedContent(editing, label = "labels") { now ->
            Column {
                if (now != null) EditLabelPage(store, now, back = { editing = null }, changed = { next ->
                    val at = labels.indexOfFirst { it.id == now.id }
                    if (at >= 0) { if (next == null) labels.removeAt(at) else labels[at] = next }
                })
                else {
                    if (labels.isEmpty()) Text(
                        "No labels yet.", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(horizontal = Grid.margin, vertical = 8.dp),
                    )
                    labels.forEach { label ->
                        ListItem(
                            onClick = { editing = label },
                            leadingContent = { LabelDot(label.colour) },
                            colors = SheetRowColours(),
                            modifier = Modifier.testTag("labels.manage.${label.name}"),
                        ) { Text(label.name, maxLines = 1, overflow = TextOverflow.Ellipsis) }
                    }
                }
            }
        }
        Spacer(Modifier.height(16.dp))
    }
}

/**
 * Merge with, or add to a merge: the conversations that can be merged, chosen by tapping; the title stays this conversation's. A Google Voice history a merge
 * holds already ([refused]) is offered to no other, and one opened here says so, as the PC refuses it (MergedConversations.Conflict).
 */
@Composable
private fun MergePage(store: InboxStore, chat: Chat, refused: Set<String>, back: () -> Unit, done: () -> Unit) {
    val room = 8 - chat.members.size
    var options by remember(chat.id) { mutableStateOf<List<com.wrenchware.messages.live.MergeOption>>(emptyList()) }
    var together by remember(chat.id) { mutableStateOf<List<com.wrenchware.messages.protocol.ChatSummary>>(emptyList()) }
    var loading by remember(chat.id) { mutableStateOf(true) }
    var query by remember(chat.id) { mutableStateOf("") }
    val chosen = remember(chat.id) { mutableStateListOf<String>() }
    // Worked out again when conversations come or go, not on every change to the list (each message, read and typing note).
    val listed by remember { androidx.compose.runtime.derivedStateOf { store.chats.mapTo(HashSet()) { it.id } } }
    LaunchedEffect(chat.id, listed) {
        val choices = store.mergeOptions(chat.id)
        together = choices.merge
        options = choices.options.filter { it.chat.id !in refused }
        val available = options.map { it.chat.id }.toSet()
        chosen.removeAll { it !in available }
        loading = false
    }
    val candidates = remember(options, query) {
        val matcher = com.wrenchware.messages.live.SearchText.Matcher(query)
        options.filter { matcher.names(it.chat) }
    }
    SubPage(if (chat.merged) "Add a conversation" else "Merge with", back) {
        if (chat.id in refused) {
            Text(
                MergeEdits.VOICE_MERGED,
                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = Grid.margin * 1.5f, vertical = 4.dp).testTag("merge.refused"),
            )
            return@SubPage
        }
        Text(
            "Merged conversations show as one, here and on your PC. Nothing is sent to anyone.",
            style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = Grid.margin * 1.5f, vertical = 4.dp),
        )
        OutlinedTextField(query, { query = it }, label = { Text("Find a conversation") }, singleLine = true,
            modifier = Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f).testTag("merge.search"))
        // Every choice held against what is together already and the other choices, as the PC's picker cautions (MergeSuggestions.phonesCaution).
        val caution = remember(options, together, chosen.toList()) {
            com.wrenchware.messages.live.MergeSuggestions.phonesCaution(together, options.filter { it.chat.id in chosen }.map { it.summary })
        }
        if (caution) Text(
            "These conversations have different phone numbers. Check they belong to the same person before merging.",
            style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.error,
            modifier = Modifier.padding(horizontal = Grid.margin * 1.5f, vertical = 8.dp).testTag("merge.numbers"),
        )
        LazyColumn(Modifier.heightIn(max = 360.dp)) {
            if (candidates.isEmpty()) item {
                Text(if (loading) "Finding conversations…" else "No conversations found.", modifier = Modifier.padding(Grid.margin))
            }
            val suggested = candidates.filter { it.reason != null }
            val others = candidates.filter { it.reason == null }
            listOf("Suggested" to suggested, "Other conversations" to others).forEach { (heading, rows) ->
                if (rows.isNotEmpty()) item(key = heading) { Text(heading, style = MaterialTheme.typography.labelLarge, modifier = Modifier.padding(horizontal = Grid.margin, vertical = 8.dp)) }
                items(rows, key = { it.chat.id }) { option ->
                    val other = option.chat
                    val checked = other.id in chosen
                    ListItem(
                        onClick = { if (checked) chosen.remove(other.id) else chosen.add(other.id) },
                        enabled = checked || chosen.size < room,
                        supportingContent = { Text(listOfNotNull(option.reason, other.services.joinToString(" · ") { it.title }, "Archived".takeIf { other.archived }).joinToString(" · ")) },
                        trailingContent = { Checkbox(checked = checked, onCheckedChange = null) },
                        colors = SheetRowColours(),
                        modifier = Modifier.testTag("merge.option.${other.id}"),
                    ) { Text(other.title, maxLines = 1, overflow = TextOverflow.Ellipsis) }
                }
            }
        }
        Row(Modifier.fillMaxWidth().padding(horizontal = Grid.margin * 1.5f, vertical = 8.dp)) {
            Spacer(Modifier.weight(1f))
            Button(
                onClick = {
                    if (chat.merged) store.addToMerge(chat.id, chosen.toList()) else store.merge(listOf(chat.id) + chosen, chat.title)
                    done()
                },
                enabled = chosen.isNotEmpty(), modifier = Modifier.testTag("merge.done"),
            ) { Text(if (chat.merged) "Add" else "Merge") }
        }
    }
}

@Composable
private fun SubPage(title: String, back: () -> Unit, content: @Composable () -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = 4.dp, end = Grid.margin)) {
        IconButton(onClick = back) { Icon(Symbols.ArrowBack, "Back") }
        Text(title, style = MaterialTheme.typography.titleSmall)
    }
    content()
}

/** Material's expressive list row: pressed, its highlight rounds into a pill. */
@Composable
private fun Action(icon: ImageVector?, words: String, tag: String, onClick: () -> Unit) = ListItem(
    onClick = onClick,
    leadingContent = icon?.let { { Icon(it, null) } },
    colors = SheetRowColours(),
    modifier = Modifier.testTag(tag),
) { Text(words) }

@Composable
private fun LabelDot(colour: LabelColour) {
    // In an icon's 24 dp, so the names line up with the other rows' words.
    Box(Modifier.size(24.dp), contentAlignment = Alignment.Center) {
        Box(Modifier.size(12.dp).background(LabelColours.of(colour, isSystemInDarkTheme()).second, CircleShape))
    }
}

/** The PC's choices (SnoozeOptions): 30 minutes, an hour, three hours, and this evening at six or tomorrow at eight. */
private fun remindChoices(now: LocalDateTime = LocalDateTime.now()): List<Pair<String, Instant>> {
    val zone = ZoneId.systemDefault()
    val evening = now.toLocalDate().atTime(18, 0)
    val moment = if (java.time.Duration.between(now, evening) > java.time.Duration.ofMinutes(30)) evening else now.toLocalDate().plusDays(1).atTime(8, 0)
    val clock = moment.format(DateTimeFormatter.ofLocalizedTime(FormatStyle.SHORT))
    return listOf(
        "In 30 minutes" to now.plusMinutes(30),
        "In 1 hour" to now.plusHours(1),
        "In 3 hours" to now.plusHours(3),
        ("At $clock" + if (moment.toLocalDate() == LocalDate.now()) "" else " tomorrow") to moment,
    ).map { (words, at) -> words to at.atZone(zone).toInstant() }
}

/** Facebook's page for one Messenger conversation: its number is the last part of the server's id ("messenger:" and the number, or an account slot between). */
internal fun messengerPage(chat: Chat): String? {
    if (chat.merged || !chat.id.startsWith("messenger:")) return null
    val number = chat.id.substringAfterLast(':')
    return if (number.length in 1..20 && number.all { it in '0'..'9' }) "https://www.facebook.com/messages/t/$number/" else null
}
