package com.natvlabs.messagelink.ui

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.InputChip
import androidx.compose.material3.InputChipDefaults
import androidx.compose.material3.LinearWavyProgressIndicator
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SegmentedListItem
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ContactPerson
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.theme.Grid
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/** How long typing must stop before a service is searched over the network (RemoteSearchRules.Idle); the conversations here are matched at once. */
private const val QUIET_MS = 700L

/**
 * New chat: the PC's people search ("Search people, phone numbers, or handles") in a sheet, on the list's grid. Before anything is typed it offers New
 * group, the people the phone ranks first, and the conversations here; typing matches those at once and, once typing stops, asks each service for the
 * people it knows (sparingly: RemoteSearchRules). Picking somebody opens the conversation with them, the one already here or a new one; Instagram, which
 * opens a conversation only by sending, asks for the first message, which the person writes and sends themselves.
 */
@Composable
fun NewChatSheet(store: InboxStore, onPick: (String) -> Unit, onDismiss: () -> Unit, typed: String = "") {
    val state = rememberSaveable(saver = NewChatState.Saver) { NewChatState(typed) }
    val query = state.query
    val group = state.group
    val directories = remember { mutableStateListOf<InboxStore.Directory>() }
    var directoriesLoaded by remember { mutableStateOf(false) }
    val frequent = remember { mutableStateListOf<ContactPerson>() }
    val found = remember { mutableStateMapOf<String, List<ContactPerson>>() }
    var searching by remember { mutableStateOf(false) }
    var busy by remember { mutableStateOf(false) }
    var problem by remember { mutableStateOf<String?>(null) }
    val list = rememberLazyListState()
    val scope = rememberCoroutineScope()
    // Asked once the phone is connected (it may still be reconnecting as the sheet opens), and again if it reconnects with nothing loaded.
    val connected = store.link is com.natvlabs.messagelink.protocol.Link.Connected
    LaunchedEffect(connected) {
        if (!connected || directories.isNotEmpty()) return@LaunchedEffect
        directories.addAll(store.directories())
        directoriesLoaded = true
        directories.filter { it.service == Service.GoogleMessages }.forEach { frequent.addAll(store.frequentPeople(it.accountId).take(5)) }
        // They arrive above the conversations, which the list would otherwise keep in place at the top.
        list.scrollToItem(0)
    }
    // Each service is asked only once typing has stopped, and only for words long enough to mean something.
    LaunchedEffect(query, directories.size, group) {
        found.clear()
        val words = query.trim()
        if (words.length < 3 || group) { searching = false; return@LaunchedEffect }
        delay(QUIET_MS)
        searching = true
        for (directory in directories.filter { it.contacts?.canSearch == true }) found[directory.accountId] = store.findPeople(directory.accountId, words)
        searching = false
    }
    val sheet = MaterialTheme.colorScheme.surfaceContainerLow
    fun start(contact: ContactPerson) {
        if (busy) return
        busy = true; problem = null
        scope.launch {
            when (val started = store.startChat(contact)) {
                is LiveInbox.Started.Opened -> onPick(started.id)
                is LiveInbox.Started.NeedsFirstMessage -> state.firstMessageFor(contact)
                is LiveInbox.Started.Failed -> problem = started.words
                is LiveInbox.Started.Unsure -> problem = started.words
            }
            busy = false
        }
    }
    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = sheet, sheetState = rememberWholeSheetState()) {
        if (group) {
            NewGroup(store, state, directories.filter { it.groups?.allowed == true }, directoriesLoaded, sheet, onBack = { state.group = false }, onMade = onPick)
            return@ModalBottomSheet
        }
        Text("New chat", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(start = Grid.margin + 8.dp, bottom = 16.dp))
        // Short enough to show whole on a phone: the PC's "Search people, phone numbers, or handles" is cut off.
        SearchPill(query, "Name, number or username") { state.query = it; state.firstContact = null; problem = null }
        // The wavy line is 10 dp tall: with its padding it takes the 16 dp the space keeps, so nothing moves when it comes and goes.
        if (busy || searching) LinearWavyProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 3.dp)) else Spacer(Modifier.height(16.dp))
        problem?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 4.dp)) }
        state.firstContact?.let { contact ->
            FirstMessage(store, state, contact, onSent = onPick, onCancel = { state.firstContact = null })
            return@ModalBottomSheet
        }
        val words = query.trim()
        // Somebody frequent who already has a conversation shows as it, with its picture and service, and is not listed again under Conversations:
        // otherwise the same person shows twice, with their photo in one row and only an initial in the other.
        val known = if (words.isEmpty()) frequent.associate { person -> person.id to conversationWith(store.chats, person) } else emptyMap()
        val shown = known.values.mapNotNull { it?.id }.toSet()
        val conversations = store.chats.filter { !it.archived && !it.hermes && it.id !in shown && (words.isEmpty() || it.title.contains(words, true)) }.sortedBy { it.title }
        LazyColumn(Modifier.padding(bottom = 16.dp).imePadding(), state = list) {
            if (words.isEmpty() && directories.any { it.groups?.allowed == true }) item(key = "group") {
                PersonRow(title = "New group", subtitle = null, onClick = { state.group = true }) {
                    Box(
                        Modifier.size(Grid.avatar).clip(CircleShape).background(MaterialTheme.colorScheme.secondaryContainer),
                        contentAlignment = Alignment.Center,
                    ) { Icon(Symbols.GroupAdd, null, tint = MaterialTheme.colorScheme.onSecondaryContainer) }
                }
            }
            if (words.isEmpty() && frequent.isNotEmpty()) {
                item(key = "frequent") { Header("Frequent") }
                items(frequent, key = { "frequent:" + it.id }) { person ->
                    val chat = known[person.id]
                    if (chat != null) PersonRow(person.name, detailOf(person, Service.GoogleMessages), { start(person) }) { ChatAvatar(chat, Grid.avatar, ring = sheet) }
                    else ContactRow(person, Service.GoogleMessages, sheet) { start(person) }
                }
            }
            if (conversations.isNotEmpty()) {
                item(key = "conversations") { Header("Conversations") }
                items(conversations, key = { it.id }) { chat ->
                    PersonRow(chat.title, chat.services.joinToString(" · ") { it.title }, { onPick(chat.id) }) { ChatAvatar(chat, Grid.avatar, ring = sheet) }
                }
            }
            for (directory in directories) {
                val people = found[directory.accountId].orEmpty()
                if (people.isEmpty()) continue
                item(key = "header:" + directory.accountId) { Header(directory.title) }
                items(people, key = { directory.accountId + ":" + it.id }) { person -> ContactRow(person, directory.service, sheet) { start(person) } }
            }
        }
    }
}

/** The first message of an Instagram conversation, written and sent by the person: it is a real message to a real person, sent once. */
@Composable
private fun FirstMessage(store: InboxStore, state: NewChatState, contact: ContactPerson, onSent: (String) -> Unit, onCancel: () -> Unit) {
    val text = state.firstText
    var sending by remember { mutableStateOf(false) }
    val problem = state.firstProblem
    val settled = state.firstAttempted
    val scope = rememberCoroutineScope()
    val limit = store.firstMessageLimit
    // In UTF-8 bytes, as the server and Instagram's helper count it (TextLimit), and trimmed, as it is sent.
    val tooLong = limit > 0 && text.trim().encodeToByteArray().size > limit
    Column(Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 8.dp).imePadding()) {
        Text("Instagram opens a conversation with its first message. Write it to ${contact.name}:", style = MaterialTheme.typography.bodyLarge)
        Spacer(Modifier.height(12.dp))
        OutlinedTextField(
            value = text, onValueChange = { state.firstText = it; state.firstProblem = null }, enabled = !sending && !settled,
            label = { Text("First message") }, modifier = Modifier.fillMaxWidth().testTag("newchat.first"),
            keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Sentences, autoCorrectEnabled = true),
            supportingText = if (tooLong) ({ Text("That message is longer than Instagram allows.") }) else null,
            isError = tooLong,
        )
        problem?.takeIf { !sending }?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium) }
        Row(Modifier.fillMaxWidth().padding(top = 8.dp, bottom = 16.dp), horizontalArrangement = Arrangement.End) {
            TextButton(onClick = onCancel, enabled = !sending) { Text(if (settled) "Close" else "Cancel") }
            Spacer(Modifier.width(8.dp))
            Button(
                onClick = {
                    sending = true; state.beginFirstMessage()
                    scope.launch {
                        val started = store.startChatWithMessage(contact, text)
                        state.finishFirstMessage(started)
                        if (started is LiveInbox.Started.Opened) onSent(started.id)
                        sending = false
                    }
                },
                enabled = !sending && !settled && text.isNotBlank() && limit > 0 && !tooLong && problem == null,
            ) { Text("Send") }
        }
    }
}

/**
 * New group: a service, its people (found on that service only), and a name where it takes one. Creating it is seen by everybody in it at once and cannot be
 * taken back from here, so it is confirmed, and never tried twice.
 */
@Composable
private fun NewGroup(store: InboxStore, state: NewChatState, directories: List<InboxStore.Directory>, directoriesLoaded: Boolean, sheet: androidx.compose.ui.graphics.Color, onBack: () -> Unit, onMade: (String) -> Unit) {
    val query = state.groupQuery
    val title = state.groupTitle
    val people = state.groupPeople
    val results = remember { mutableStateListOf<ContactPerson>() }
    var making by remember { mutableStateOf(false) }
    val problem = state.groupProblem
    val settled = state.groupAttempted
    val scope = rememberCoroutineScope()
    val directory = if (state.groupAccountId == null) directories.firstOrNull() else directories.firstOrNull { it.accountId == state.groupAccountId }
    LaunchedEffect(directory?.accountId) { if (state.groupAccountId == null) state.groupAccountId = directory?.accountId }
    LaunchedEffect(query, directory?.accountId) {
        results.clear()
        val words = query.trim()
        if (directory == null || words.length < 3) return@LaunchedEffect
        delay(QUIET_MS)
        results.addAll(store.findPeople(directory.accountId, words).filter { !it.isSelf })
    }
    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = 4.dp, bottom = 8.dp)) {
        IconButton(onClick = onBack) { Icon(Symbols.ArrowBack, "Back") }
        Text("New group", style = MaterialTheme.typography.titleLarge)
    }
    if (directory == null) {
        if (!directoriesLoaded) return
        Text(
            if (state.groupAccountId != null) "The account you selected is no longer available." else "None of your services makes groups from here.",
            modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 16.dp),
        )
        if (!settled && directories.isNotEmpty()) TextButton(
            onClick = { state.chooseGroupAccount(directories.first().accountId) },
            modifier = Modifier.padding(horizontal = Grid.margin),
        ) { Text("Choose another account") }
        if (settled) problem?.let { Text(it, modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 8.dp)) }
        return
    }
    // The service: changing it starts the group again, since people are found per service.
    Row(Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = Grid.margin), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        directories.forEach { option ->
            FilterChip(
                selected = option.accountId == directory.accountId,
                onClick = { state.chooseGroupAccount(option.accountId) },
                enabled = !settled,
                label = { Text(option.title) },
                leadingIcon = { ServiceGlyph(option.service, MaterialTheme.colorScheme.onSurfaceVariant, size = 18.dp) },
            )
        }
    }
    val options = directory.groups!!
    // The people picked so far as pills with their faces, as Google Messages' To field shows them.
    if (people.isNotEmpty()) Row(
        Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = Grid.margin, vertical = 4.dp),
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        people.forEach { person ->
            InputChip(
                selected = true, onClick = { people.remove(person) }, enabled = !settled, label = { Text(person.name, maxLines = 1) },
                shapes = InputChipDefaults.shapes(selectedShape = CircleShape),
                avatar = { PersonAvatar(personOf(person), InputChipDefaults.AvatarSize) },
                trailingIcon = { Icon(Symbols.Close, "Remove ${person.name}", Modifier.size(InputChipDefaults.IconSize)) },
            )
        }
    }
    if (options.nameAllowed) OutlinedTextField(
        value = title, onValueChange = { state.groupTitle = it; state.groupProblem = null }, enabled = !settled, singleLine = true,
        label = { Text(if (options.nameRequired) "Group name" else "Group name (optional)") },
        keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Words),
        modifier = Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 4.dp),
    )
    Spacer(Modifier.height(8.dp))
    SearchPill(query, "Add people on ${directory.title}") { state.groupQuery = it }
    val refusal = options.refusal(people, directory.accountId, title.trim())
    (problem?.takeIf { !making } ?: refusal?.takeIf { people.isNotEmpty() })?.let {
        Text(it, color = if (problem != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
            style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 6.dp))
    }
    // The words stay after a pick, so the row is seen turning into a pill and more people can be picked from the same answer.
    LazyColumn(
        Modifier.heightIn(max = 360.dp).imePadding(),
        contentPadding = PaddingValues(horizontal = Grid.margin),
        verticalArrangement = Arrangement.spacedBy(ListItemDefaults.SegmentedGap),
    ) {
        itemsIndexed(results, key = { _, person -> person.id }) { index, person ->
            val picked = people.any { it.id == person.id }
            PickRow(person, directory.service, picked, index, results.size) {
                if (settled) return@PickRow
                if (picked) people.removeAll { it.id == person.id }
                else if (people.size < options.maximum) people.add(person)
            }
        }
    }
    Row(Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 12.dp), horizontalArrangement = Arrangement.End) {
        Button(onClick = { state.confirmingGroup = true }, enabled = refusal == null && !making && !settled, modifier = Modifier.testTag("newgroup.create")) { Text("Create group") }
    }
    if (state.confirmingGroup) AlertDialog(
        onDismissRequest = { state.confirmingGroup = false },
        title = { Text("Create this group?") },
        text = { Text("${namesOf(people)} will see it in their conversations right away. It can't be undone from here.") },
        confirmButton = {
            TextButton(onClick = {
                making = true; state.beginGroup()
                scope.launch {
                    val made = store.createGroup(directory.accountId, people.toList(), title)
                    state.finishGroup(made)
                    if (made is LiveInbox.Started.Opened) onMade(made.id)
                    making = false
                }
            }) { Text("Create") }
        },
        dismissButton = { TextButton(onClick = { state.confirmingGroup = false }) { Text("Cancel") } },
    )
}

@Composable
private fun SearchPill(query: String, hint: String, onQuery: (String) -> Unit) {
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerHighest,
        shape = CircleShape,
        modifier = Modifier.padding(horizontal = Grid.margin).fillMaxWidth().height(Grid.search),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = Grid.margin, end = Grid.margin)) {
            Icon(Symbols.Search, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
            Spacer(Modifier.width(Grid.margin))
            Box(Modifier.weight(1f)) {
                if (query.isEmpty()) Text(hint, color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodyLarge, maxLines = 1,
                    overflow = TextOverflow.Ellipsis)
                BasicTextField(
                    value = query, onValueChange = onQuery, singleLine = true,
                    textStyle = MaterialTheme.typography.bodyLarge.copy(color = MaterialTheme.colorScheme.onSurface),
                    cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                    modifier = Modifier.fillMaxWidth().testTag("newchat.search"),
                )
            }
        }
    }
}

@Composable
private fun Header(title: String) {
    Text(title, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.padding(start = Grid.margin + 8.dp, top = 12.dp, bottom = 4.dp))
}

// Somebody found on a service: their initial (no picture is read for somebody not yet written to), name, and how the service knows them.
// With the service's badge, as every conversation's picture beside it has one.
@Composable
private fun ContactRow(person: ContactPerson, service: Service, ring: androidx.compose.ui.graphics.Color, onClick: () -> Unit) {
    PersonRow(person.name, detailOf(person, service), onClick) {
        Box(Modifier.size(Grid.avatar)) {
            PersonAvatar(personOf(person), Grid.avatar)
            // Where ChatAvatar puts it: centered on the circle at 45 degrees.
            val outer = 16.dp + 4.dp
            val at = Grid.avatar * 0.8536f - outer / 2
            if (com.natvlabs.messagelink.ui.common.LocalServiceBadges.current) com.natvlabs.messagelink.ui.common.ServiceBadge(service, ring, Modifier.offset(at, at), size = 16.dp)
        }
    }
}

/**
 * A one-to-one conversation on Google Messages with [person]'s number, compared by its last ten digits, or null. A merged one keeps the number among
 * its people's ([Chat.searchPhones]) rather than on its member.
 */
private fun conversationWith(chats: List<com.natvlabs.messagelink.model.Chat>, person: ContactPerson): com.natvlabs.messagelink.model.Chat? {
    fun digits(number: String?) = number?.filter(Char::isDigit)?.takeLast(10)?.takeIf { it.length >= 7 }
    val number = digits(person.phone) ?: return null
    return chats.firstOrNull { chat ->
        // Archived ones too: the face is theirs, and starting the chat opens that conversation all the same.
        !chat.group && Service.GoogleMessages in chat.services &&
            (chat.members.any { it.service == Service.GoogleMessages && digits(it.phone) == number } || chat.searchPhones.any { digits(it) == number })
    }
}

/**
 * Somebody found for a new group, as Google Messages' Start chat lists them since 2025: a segment of one rounded group that turns into a tinted pill
 * with a tick when picked (the list item's own shape morph, from its rounded rectangle) and back when picked again.
 */
@Composable
private fun PickRow(person: ContactPerson, service: Service, picked: Boolean, index: Int, count: Int, onPick: () -> Unit) {
    val haptics = LocalHapticFeedback.current
    val colours = MaterialTheme.colorScheme
    SegmentedListItem(
        checked = picked,
        onCheckedChange = { on -> haptics.performHapticFeedback(if (on) HapticFeedbackType.ToggleOn else HapticFeedbackType.ToggleOff); onPick() },
        shapes = ListItemDefaults.segmentedShapes(index, count, ListItemDefaults.shapes(selectedShape = CircleShape)),
        // Segments in the search field's tone; a picked one in the tone the picked chips above share.
        colors = ListItemDefaults.segmentedColors(containerColor = colours.surfaceContainerHighest, selectedContainerColor = colours.secondaryContainer),
        enabled = !person.cannotMessage,
        leadingContent = { PersonAvatar(personOf(person), Grid.avatar) },
        supportingContent = { Text(detailOf(person, service), maxLines = 1, overflow = TextOverflow.Ellipsis) },
        trailingContent = {
            // The row says whether it is picked to TalkBack itself, as a toggle.
            if (picked) Icon(Symbols.CheckCircle, null, tint = colours.primary)
            else Icon(Symbols.RadioButtonUnchecked, null, tint = colours.onSurfaceVariant)
        },
        modifier = Modifier.testTag("newgroup.person"),
    ) { Text(person.name, maxLines = 1, overflow = TextOverflow.Ellipsis) }
}

private fun personOf(person: ContactPerson) = Person(person.id, person.name, Math.floorMod(person.id.hashCode(), 8))

private fun detailOf(person: ContactPerson, service: Service): String {
    val number = person.phone?.let { android.telephony.PhoneNumberUtils.formatNumber(it, java.util.Locale.getDefault().country) ?: it }
    return listOfNotNull(number ?: person.username?.let { "@$it" } ?: person.email, service.title, "Can't message".takeIf { person.cannotMessage }).joinToString(" · ")
}

@Composable
private fun PersonRow(title: String, subtitle: String?, onClick: () -> Unit, leading: @Composable () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().clickable(onClick = onClick).height(if (subtitle == null) 56.dp else Grid.row)
            .padding(horizontal = Grid.margin),
    ) {
        leading()
        Spacer(Modifier.width(Grid.textStart - Grid.margin - Grid.avatar))
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
            subtitle?.let {
                Text(it, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }
    }
}


// "Sam", "Sam and Ben", "Sam, Ben and Kim".
private fun namesOf(people: List<ContactPerson>): String {
    val names = people.map { it.name }
    return if (names.size <= 1) names.joinToString() else names.dropLast(1).joinToString(", ") + " and " + names.last()
}
