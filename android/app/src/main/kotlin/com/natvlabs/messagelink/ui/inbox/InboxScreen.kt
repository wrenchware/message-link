package com.natvlabs.messagelink.ui.inbox

import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.foundation.Canvas
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.material3.PlainTooltip
import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.activity.compose.BackHandler
import androidx.compose.animation.expandVertically
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.material3.LocalContentColor
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.foundation.clickable
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.ExtendedFloatingActionButton
import androidx.compose.material3.animateFloatingActionButton
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalWideNavigationRail
import androidx.compose.material3.WideNavigationRailItem
import androidx.compose.material3.WideNavigationRailState
import androidx.compose.material3.WideNavigationRailValue
import androidx.compose.material3.rememberWideNavigationRailState
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.SnackbarResult
import androidx.compose.material3.SnackbarDuration
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.draw.clip
import androidx.compose.ui.zIndex
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.ui.ChatActionsSheet
import com.natvlabs.messagelink.Mode
import com.natvlabs.messagelink.protocol.Link
import com.natvlabs.messagelink.protocol.OpenFailure
import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.tailnetReason
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.model.Label
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.servicesShown
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.voicemail.VoicemailList
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.LabelColours
import com.natvlabs.messagelink.ui.theme.LocalDark
import kotlinx.coroutines.launch
import kotlinx.coroutines.async

/** The PC's view names, as its View menu words them, in sentence case ("Saved messages"). */
fun InboxView.title(): String = when (this) {
    InboxView.All -> "Messages"
    InboxView.Unread -> "Unread"
    InboxView.Voicemail -> "Voicemail"
    InboxView.Reminders -> "Remind me later"
    InboxView.Scheduled -> "Scheduled"
    InboxView.Drafts -> "Drafts"
    InboxView.Saved -> "Saved messages"
    InboxView.Archive -> "Archive"
    InboxView.Spam -> "Spam"
    is InboxView.OfLabel -> label.name
}

/**
 * The conversation list, laid out as Google Messages lays out its home since 2025: a top layer holding Gmail's search bar (the views, services and
 * labels behind its menu) and, while one is applied, the view's and service's chips; under it the rows, in one container with large rounded top
 * corners, so the top reads as its own layer. The ground is a container tone and the list the plain surface, which is lighter than the top in
 * light mode and darker in dark, as Google's own.
 */
@Composable
fun InboxScreen(store: InboxStore, selectedId: String?, onOpen: (Chat) -> Unit, onNewChat: () -> Unit, onClose: () -> Unit = {}, onSettings: () -> Unit = {}) {
    val rail = rememberWideNavigationRailState()
    val scope = rememberCoroutineScope()
    val snackbars = remember { SnackbarHostState() }
    // A long-pressed conversation's settings (ChatActionsSheet), by id so the sheet follows the row as it changes.
    var actionsFor by remember { mutableStateOf<String?>(null) }
    // Marking the open conversation unread (beside the list) closes it first, as the PC leaves it: reading it would undo the mark at once.
    actionsFor?.let { id ->
        store.chat(id)?.let { chat -> ChatActionsSheet(store, chat, onDismiss = { actionsFor = null }, onLeave = { if (id == selectedId) onClose() }) } ?: run { actionsFor = null }
    }
    // Words about a change that did not go as asked ("Changed on another device.").
    LaunchedEffect(store) { store.notices.collect { snackbars.showSnackbar(it) } }
    // Beside the rows' own lines in the diary (RowLines): when the list was drawn anew, as on coming back from a conversation.
    LaunchedEffect(Unit) { kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { com.natvlabs.messagelink.push.PhoneDiary.write("list shown") } }
    // Whether a search blank could be seen, for the diary (InboxStore.listsDrawn).
    androidx.compose.runtime.DisposableEffect(store) { store.listsDrawn++; onDispose { store.listsDrawn-- } }
    val listState = rememberLazyListState()
    val top = remember { arrayOfNulls<String>(1) }
    val scrolled by remember { derivedStateOf { listState.firstVisibleItemIndex > 0 || listState.firstVisibleItemScrollOffset > 0 } }

    // Back from a filtered view returns to every conversation before it leaves the app, as Gmail's labels do.
    BackHandler(enabled = (store.query.isNotEmpty() || store.view != InboxView.All || store.service != null) && rail.targetValue != WideNavigationRailValue.Expanded) {
        if (store.query.isNotEmpty()) store.query = ""
        else { store.view = InboxView.All; store.service = null }
    }

    // Run on the list's own scope, not the row's: the row leaves the list as the archive lands, and its scope with it, which could cut the move short
    // before Undo was offered.
    suspend fun archive(chat: Chat): Boolean = scope.async {
        val wasArchived = chat.archived
        // Said only once the service took it; one that did not says why instead, and its row comes back.
        if (!store.archive(chat.id, !wasArchived)) return@async false
        scope.launch {
            val result = snackbars.showSnackbar(if (wasArchived) "Moved back to Messages" else "Archived", "Undo", duration = SnackbarDuration.Long)
            if (result == SnackbarResult.ActionPerformed) store.setArchived(chat.id, wasArchived)
        }
        true
    }.await()

    Box(Modifier.fillMaxSize()) {
        Scaffold(
            // The top layer's tone, behind the status bar too, so the bar and the search bar read as one layer above the list.
            containerColor = MaterialTheme.colorScheme.surfaceContainer,
            contentWindowInsets = WindowInsets(0),
            // Above the navigation bar, as Material places them: the screen draws behind the bar, so its insets are not
            // applied for them.
            snackbarHost = { SnackbarHost(snackbars, Modifier.navigationBarsPadding()) },
            floatingActionButton = {
                // Voicemail and Saved Messages have nothing to start; the button shrinks into its corner there rather than covering a card (Material's own animation for it).
                ExtendedFloatingActionButton(
                    text = { Text("New chat") },
                    icon = { Icon(Symbols.AddComment, null) },
                    onClick = onNewChat,
                    expanded = !scrolled,
                    modifier = Modifier.navigationBarsPadding()
                        .animateFloatingActionButton(visible = store.view != InboxView.Voicemail && store.view != InboxView.Saved, alignment = Alignment.BottomEnd)
                        .testTag("fab"),
                )
            },
        ) { padding ->
            Column(Modifier.fillMaxSize().padding(padding).windowInsetsPadding(WindowInsets.statusBars)) {
                SearchBar(store, onMenu = { scope.launch { rail.expand() } })
                // The search bar sits in the middle of its layer: as far from the container below as from the status bar above.
                Spacer(Modifier.height(8.dp))
                ListHeader(store, onPanel = { scope.launch { rail.expand() } })
                LinkLine(store)
                val list = store.visible()
                // A row that comes to the top (pinned here or on the PC, or a new message) stays in view while the list is at the top: the list keeps its
                // first row in place by key, so a row put above it lands above the edge. Asked for during composition, as the conversation does, so the
                // scroll is made in the same frame and nothing jumps.
                val topKey = list.firstOrNull()?.id
                if (topKey != top[0]) {
                    val atTop = androidx.compose.runtime.snapshots.Snapshot.withoutReadObservation {
                        listState.firstVisibleItemIndex == 0 && listState.firstVisibleItemScrollOffset < 64 && !listState.isScrollInProgress
                    }
                    if (top[0] != null && atTop) listState.requestScrollToItem(0)
                    top[0] = topKey
                }
                // The newest conversation that is not pinned: where one a message moves up lands.
                val risen = remember(list) { list.firstOrNull { !it.pinned }?.id }
                // Measured once for the list rather than by each row as it is drawn.
                val slot = timeSlot()
                // One container for the whole list, clipped to its rounded top, so rows (and a row swiped away) scroll under the corners and the
                // top layer stays still. It runs on behind the navigation bar.
                Surface(
                    color = MaterialTheme.colorScheme.surface,
                    shape = RoundedCornerShape(topStart = Grid.container, topEnd = Grid.container),
                    modifier = Modifier.fillMaxSize().testTag("list.container"),
                ) {
                    if (store.view == InboxView.Voicemail) VoicemailList(store, onOpen = { id -> store.chat(id)?.let(onOpen) }, Modifier.padding(top = 8.dp))
                    // A tap opens the conversation at the message, where the thread holds it.
                    else if (store.view == InboxView.Saved) SavedMessagesList(store, onOpen = { item ->
                        val chat = store.listIdOf(item.chatId)?.let { store.chat(it) }
                        if (chat == null) scope.launch { snackbars.showSnackbar(SAVED_UNLISTED) }
                        else { store.openAt = chat.id to item.message.id; onOpen(chat) }
                    })
                    // The first row starts a little below the corners, as Google's; the last clears the button, itself above the navigation bar.
                    else if (store.query.isNotBlank()) SearchResultsList(store, listState, onOpen)
                    else LazyColumn(
                        state = listState,
                        contentPadding = PaddingValues(top = 8.dp, bottom = 88.dp + WindowInsets.navigationBars.asPaddingValues().calculateBottomPadding()),
                        modifier = Modifier.fillMaxSize(),
                    ) {
                        if (list.isEmpty()) item(key = "empty") {
                            Text(
                                if (store.loading) "Getting your conversations…" else "No conversations in this view.",
                                style = MaterialTheme.typography.bodyLarge,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.padding(start = Grid.listTextStart, top = 16.dp),
                            )
                        }
                        items(list, key = { it.id }) { chat ->
                            // The conversation a message just brought to the top glides over the rows it passes; drawn in
                            // list order it would slide under them and vanish for the whole way up.
                            ChatRow(chat, store.view, chat.id == selectedId, { onOpen(chat) }, { archive(chat) },
                                Modifier.animateItem().then(if (chat.id == risen) Modifier.zIndex(1f) else Modifier), onActions = { actionsFor = chat.id }, timeSlot = slot)
                        }
                    }
                }
            }
        }
        ViewsPanel(
            store, rail,
            onPick = { store.view = it; scope.launch { rail.collapse() } },
            onService = { store.service = it; scope.launch { rail.collapse() } },
            onSettings = { scope.launch { rail.collapse() }; onSettings() },
        )
    }
}

/**
 * The menu button, Material's search bar, and the connection's dot, as Gmail sets its menu and picture either side of
 * its bar, both outside it: the menu's icon centred over the photos' centres (16 + 26 = 42) and the dot as far in from
 * the other edge, the bar between them, led by a magnifier. On the top layer the bar takes the brightest surface, as
 * Settings' rows do on theirs: white on the light ground, a step lighter than it in dark. The menu opens the views; Clear
 * sits at the bar's end while there are words.
 */
@Composable
private fun SearchBar(store: InboxStore, onMenu: () -> Unit) {
    val side = Grid.listLeadCentre - Grid.control / 2
    Row(Modifier.padding(top = 8.dp).fillMaxWidth().height(Grid.search), verticalAlignment = Alignment.CenterVertically) {
        Box(
            Modifier.padding(start = side).size(Grid.control).clip(CircleShape).clickable(onClick = onMenu).testTag("search.lead"),
            contentAlignment = Alignment.Center,
        ) { Icon(Symbols.Menu, "Menu") }
        Surface(
            color = MaterialTheme.colorScheme.surfaceBright,
            shape = CircleShape,
            modifier = Modifier.padding(horizontal = 4.dp).weight(1f).fillMaxHeight().testTag("search"),
        ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            // The magnifier leads, as Material's search bar has it, so the bar reads as search before its word is read.
            Icon(Symbols.Search, null, Modifier.padding(start = 16.dp, end = 12.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
            Box(Modifier.weight(1f).testTag("search.text")) {
                if (store.query.isEmpty()) Text(
                    "Search",
                    style = MaterialTheme.typography.bodyLarge,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                )
                BasicTextField(
                    value = store.query,
                    onValueChange = { store.query = it },
                    singleLine = true,
                    textStyle = MaterialTheme.typography.bodyLarge.copy(color = MaterialTheme.colorScheme.onSurface),
                    cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                    modifier = Modifier.fillMaxWidth(),
                )
            }
            // Clear while there are words; the place stays when there are none, so the words never shift. No ⋮ menu: Mark
            // all read is in the Unread view, and Settings in the side panel.
            Box(Modifier.padding(end = 4.dp).size(Grid.control)) {
                androidx.compose.animation.AnimatedVisibility(store.query.isNotEmpty(), enter = fadeIn(), exit = fadeOut()) {
                    Box(
                        Modifier.fillMaxSize().clip(CircleShape).clickable { store.query = "" }.testTag("search.trail"),
                        contentAlignment = Alignment.Center,
                    ) { Icon(Symbols.Close, "Clear") }
                }
            }
        }
        }
        Box(Modifier.padding(end = side).size(Grid.control), contentAlignment = Alignment.Center) { ConnectionDot(store) }
    }
}

/** Where the dot stands with the server: on its way, connected, connected and waiting on an answer that does not come, unreachable, or turned away. */
private enum class Reach { Connecting, Connected, Stalled, Unreachable, Refused }

/**
 * The connection to the server, beside the search bar: a quiet sign that it is solidly connected, never blank at launch.
 * A small ring from the first frame, breathing slowly while it connects, that fills in from its centre to a solid green
 * dot once connected; a steady grey ring when the server cannot be reached; solid in the error colour when it turned this
 * phone away. Good news shows at once; a drop waits [SETTLE_MS], so a moment's blip never empties the dot. A tap says it
 * in words. Nothing in the demo, whose server is in the app.
 */
@Composable
private fun ConnectionDot(store: InboxStore) {
    if (store.mode !is Mode.Live) return
    // Connected, the connection can still carry nothing (a weak signal under a VPN app: green while a send never goes).
    // Asked about once a second, and shown as connecting while a quick answer has waited 10 s with nothing heard. Display
    // only: nothing closes or retries for it.
    val open = store.link is Link.Connected
    var stalled by remember { mutableStateOf(false) }
    LaunchedEffect(open) {
        stalled = false
        while (open) {
            // Off the main thread: a change is written to the diary.
            stalled = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { store.linkStalled() }
            kotlinx.coroutines.delay(STALL_POLL_MS)
        }
    }
    val now = when (store.link) {
        null, Link.Connecting -> Reach.Connecting
        is Link.Connected -> if (stalled) Reach.Stalled else Reach.Connected
        is Link.Waiting -> Reach.Unreachable
        is Link.Refused -> Reach.Refused
    }
    var shown by remember { mutableStateOf(Reach.Connecting) }
    LaunchedEffect(now) {
        when (now) {
            Reach.Connected, Reach.Refused, Reach.Stalled -> shown = now
            // Each retry passes through connecting: a ring already grey stays grey until the server answers.
            Reach.Connecting -> when (shown) {
                Reach.Connected, Reach.Stalled -> { kotlinx.coroutines.delay(SETTLE_MS); shown = Reach.Connecting }
                Reach.Refused -> shown = Reach.Connecting
                else -> Unit
            }
            // An unreachable server is tried again, so it breathes as connecting a while before it shows as unreachable.
            Reach.Unreachable -> {
                if (shown == Reach.Connected || shown == Reach.Stalled) kotlinx.coroutines.delay(SETTLE_MS)
                if (shown != Reach.Unreachable) { shown = Reach.Connecting; kotlinx.coroutines.delay(UNREACHABLE_MS) }
                shown = Reach.Unreachable
            }
        }
    }
    val words = when (shown) {
        Reach.Connecting -> "Connecting to your Message Link Server…"
        Reach.Stalled -> "Waiting for your Message Link Server to answer"
        Reach.Connected -> if (store.serverAddress?.tailnet == true) "Connected to your Message Link Server through Tailscale" else "Connected to your Message Link Server"
        Reach.Unreachable -> "Can't reach your Message Link Server. Trying again…"
        Reach.Refused -> "Your Message Link Server turned this phone away"
    }
    val fill by animateFloatAsState(if (shown == Reach.Connected || shown == Reach.Refused) 1f else 0f, tween(400, easing = FastOutSlowInEasing), label = "fill")
    // Green rather than the accent: the accent is the unread counts' and bold times' colour, so the dot would read as something unread.
    // Google's own green for "active", deeper in light; the ring breathes in it while connecting, then fills.
    val green = if (com.natvlabs.messagelink.ui.theme.LocalDark.current) Color(0xFF6DD58C) else Color(0xFF1E8E3E)
    val colour by animateColorAsState(
        when (shown) {
            Reach.Unreachable -> MaterialTheme.colorScheme.outline
            Reach.Refused -> MaterialTheme.colorScheme.error
            else -> green
        },
        tween(400), label = "colour",
    )
    // The breath eases out rather than stopping, so the ring is whole before it fills; it stops running once it has, not to draw frames for nothing.
    val breathing by animateFloatAsState(if (shown == Reach.Connecting || shown == Reach.Stalled) 1f else 0f, tween(300), label = "breathing")
    val breath = if (shown == Reach.Connecting || shown == Reach.Stalled || breathing > 0f) rememberInfiniteTransition(label = "connecting")
        .animateFloat(0.3f, 1f, infiniteRepeatable(tween(1100), RepeatMode.Reverse), label = "breath") else null
    val tip = androidx.compose.material3.rememberTooltipState()
    val scope = rememberCoroutineScope()
    androidx.compose.material3.TooltipBox(
        positionProvider = androidx.compose.material3.TooltipDefaults.rememberTooltipPositionProvider(androidx.compose.material3.TooltipAnchorPosition.Below),
        tooltip = { PlainTooltip { Text(words) } },
        state = tip,
    ) {
        Box(
            Modifier.size(Grid.control).clip(CircleShape)
                .clickable { scope.launch { tip.show() } }
                .semantics { contentDescription = words }
                .testTag("search.connection"),
            contentAlignment = Alignment.Center,
        ) {
            Canvas(Modifier.size(DotSize)) {
                val ring = Stroke(1.5.dp.toPx())
                val alpha = 1f - breathing * (1f - (breath?.value ?: 1f))
                drawCircle(colour, size.minDimension / 2 - ring.width / 2, alpha = alpha, style = ring)
                if (fill > 0f) drawCircle(colour, size.minDimension / 2 * fill)
            }
        }
    }
}

/** The dot's size: as small as reads at a glance, and no louder than a notification badge. */
private val DotSize = 10.dp

/** How long a drop waits before the dot shows it: a moment's blip never empties it. */
private const val SETTLE_MS = 1500L
/** How long an unreachable server shows as connecting before it shows as unreachable: a reconnect usually comes inside it. */
private const val UNREACHABLE_MS = 6000L
/** How often the dot asks whether the open connection has stalled (InboxStore.linkStalled). */
private const val STALL_POLL_MS = 1000L
/** How long the phone goes without its server before the line under the header says so: the dot has said it since the first seconds. */
private const val LINK_LINE_MS = 30_000L

/**
 * Under the search bar, only while something is applied: a chip for the view and one for the service (tap either for the side panel, ✕ to take it off), as
 * Gmail and Google Photos show an applied filter. Nothing applied, the line goes and the list starts under the search bar. Voicemail, which only Google
 * Voice has, counts its new ones at the far edge.
 */
@Composable
private fun ListHeader(store: InboxStore, onPanel: () -> Unit) {
    val applied = store.view != InboxView.All || store.service != null
    androidx.compose.animation.AnimatedVisibility(applied, enter = expandVertically() + fadeIn(), exit = shrinkVertically() + fadeOut()) {
        // On the top layer, as far below the search bar as above the list's container.
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            modifier = Modifier.fillMaxWidth().padding(start = Grid.margin, bottom = 8.dp).height(32.dp),
        ) {
            // Each keeps showing what it named while it leaves.
            val view = remember { mutableStateOf(store.view) }
            if (store.view != InboxView.All) view.value = store.view
            val service = remember { mutableStateOf(store.service) }
            if (store.service != null) service.value = store.service
            androidx.compose.animation.AnimatedVisibility(store.view != InboxView.All, enter = fadeIn() + scaleIn(initialScale = 0.8f), exit = fadeOut() + scaleOut(targetScale = 0.8f)) {
                ViewChip(view.value, onViews = onPanel, onClear = { store.view = InboxView.All })
            }
            androidx.compose.animation.AnimatedVisibility(store.service != null, enter = fadeIn() + scaleIn(initialScale = 0.8f), exit = fadeOut() + scaleOut(targetScale = 0.8f)) {
                service.value?.let { ServiceChip(it, onServices = onPanel, onClear = { store.service = null }) }
            }
            Spacer(Modifier.weight(1f))
            // Mark all read, here rather than in a ⋮ menu of its own: what this view lists, under a service chip that service's alone, and nothing
            // archived or spam. Gone once nothing listed is unread.
            if (store.view == InboxView.Unread) {
                val unread = store.visible().filter { it.unread > 0 }
                if (unread.isNotEmpty()) TextButton(
                    onClick = { unread.forEach { store.markRead(it.id, explicit = true) } },
                    contentPadding = PaddingValues(horizontal = 12.dp), modifier = Modifier.padding(end = Grid.margin - 12.dp).testTag("unread.markAll"),
                ) { Text("Mark all read", style = MaterialTheme.typography.labelLarge) }
            }
            if (store.view == InboxView.Voicemail) {
                val fresh = store.newVoicemails
                if (fresh > 0) Text(
                    "$fresh new", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.padding(end = Grid.margin),
                )
            }
        }
    }
}

/**
 * The side panel: Material's expanded navigation rail, modal over the list and hidden while closed (Material's replacement for the navigation drawer
 * since 2026), holding what Gmail's side panel holds: the PC's views, the PC's Services filter, its labels, and Settings at the foot. A view and a
 * service are chosen apart (one of each), as on the PC, so each section marks its own. The rail follows a predictive back gesture and closes on it.
 */
@Composable
private fun ViewsPanel(store: InboxStore, rail: WideNavigationRailState, onPick: (InboxView) -> Unit, onService: (Service?) -> Unit, onSettings: () -> Unit) {
    // The rail's own top padding is for a short column of destinations; this one scrolls, so the spacing is the panel's own.
    ModalWideNavigationRail(state = rail, hideOnCollapse = true, contentPadding = PaddingValues(0.dp)) {
        androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxWidth()) {
        // Every pill runs the panel's width less the same margin each side, as Gmail's, so counts and ticks line up at
        // the far edge. The rail draws a pill 20 dp in, its icon 16 dp inside it and 24 wide, 8 dp before the words and
        // 16 after them; its content stops 20 dp short of the panel's edge (measured: 340 of 360 dp), so a pill to the
        // content's end is 20 dp from both edges.
        val words = maxWidth - 20.dp - 16.dp - 24.dp - 8.dp - 16.dp
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState())) {
            // The headline, headings and dividers line up with the icons.
            val start = 36.dp
            Text(
                "Message Link",
                style = MaterialTheme.typography.titleLarge,
                modifier = Modifier.padding(start = start, top = 20.dp, bottom = 12.dp),
            )
            // [chosen]: a tick at the far edge rather than the pill, for the service, so only the view is marked as where you are.
            @Composable
            fun entry(label: String, selected: Boolean, onClick: () -> Unit, icon: @Composable () -> Unit, count: Int = 0, tag: String? = null, chosen: Boolean = false) = WideNavigationRailItem(
                selected = selected,
                onClick = onClick,
                icon = icon,
                label = {
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.width(words)) {
                        Text(label, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
                        if (count > 0) Text(count.toString(), style = MaterialTheme.typography.labelLarge, modifier = Modifier.padding(start = 12.dp))
                        if (chosen) Icon(Symbols.Check, "Chosen", Modifier.padding(start = 12.dp).size(20.dp), tint = MaterialTheme.colorScheme.primary)
                    }
                },
                railExpanded = true,
                modifier = (if (tag != null) Modifier.testTag(tag) else Modifier).semantics { if (chosen) this.selected = true },
            )
            @Composable
            fun item(view: InboxView, count: Int = 0) = entry(view.title(), store.view == view, { onPick(view) }, { ViewIcon(view) }, count)
            @Composable
            fun heading(words: String) = Text(
                words,
                style = MaterialTheme.typography.titleSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(start = start, top = 8.dp, bottom = 8.dp),
            )
            @Composable
            fun divider() = HorizontalDivider(Modifier.padding(start = start, end = 16.dp, top = 8.dp, bottom = 8.dp))
            item(InboxView.All)
            item(InboxView.Unread, store.unreadCount)
            item(InboxView.Voicemail, store.newVoicemails)
            divider()
            heading("Services")
            entry("All services", false, { onService(null) }, { Icon(Symbols.AllInbox, null) }, tag = "panel.services.all", chosen = store.service == null)
            servicesShown(store.chats, store.service).forEach { service ->
                entry(service.title, false, { onService(service) }, { ServiceGlyph(service, LocalContentColor.current, size = 24.dp) },
                    tag = "panel.service.${service.name}", chosen = store.service == service)
            }
            divider()
            item(InboxView.Reminders)
            item(InboxView.Scheduled)
            item(InboxView.Drafts, store.draftCount)
            item(InboxView.Saved)
            divider()
            item(InboxView.Archive)
            item(InboxView.Spam)
            // The labels there are (on the server, every device's).
            val labels = store.labels()
            if (labels.isNotEmpty()) {
                divider()
                heading("Labels")
                labels.forEach { label -> item(InboxView.OfLabel(Label(label.name, label.colour))) }
            }
            divider()
            entry("Settings", false, onSettings, { Icon(Symbols.Settings, null) }, tag = "panel.settings")
            Spacer(Modifier.height(12.dp))
        }
        }
    }
}

/** Each view's mark, shared by the side panel and the chip. */
@Composable
fun ViewIcon(view: InboxView, modifier: Modifier = Modifier) {
    val dark = LocalDark.current
    when (view) {
        InboxView.All -> Icon(Symbols.Inbox, null, modifier)
        InboxView.Unread -> Icon(Symbols.MarkChatUnread, null, modifier)
        InboxView.Voicemail -> Icon(Symbols.Voicemail, null, modifier)
        InboxView.Reminders -> Icon(Symbols.Snooze, null, modifier)
        InboxView.Scheduled -> Icon(Symbols.ScheduleSend, null, modifier)
        InboxView.Drafts -> Icon(Symbols.Drafts, null, modifier)
        InboxView.Saved -> Icon(Symbols.Bookmark, null, modifier)
        InboxView.Archive -> Icon(Symbols.Archive, null, modifier)
        InboxView.Spam -> Icon(Symbols.Report, null, modifier)
        is InboxView.OfLabel -> Icon(Symbols.Label, null, modifier, LabelColours.of(view.label.colour, dark).second)
    }
}

/** The applied view as a 32 dp pill: its mark and name open the views; the cross goes back to Messages. */
@Composable
private fun ViewChip(view: InboxView, onViews: () -> Unit, onClear: () -> Unit) {
    val colours = MaterialTheme.colorScheme
    Surface(color = colours.secondaryContainer, contentColor = colours.onSecondaryContainer, shape = CircleShape,
        modifier = Modifier.height(32.dp).testTag("header.view")) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.fillMaxHeight().clip(CircleShape).clickable(onClick = onViews).padding(start = 8.dp, end = 4.dp),
            ) {
                ViewIcon(view, Modifier.size(18.dp))
                Spacer(Modifier.width(8.dp))
                Text(view.title(), style = MaterialTheme.typography.labelLarge)
            }
            Box(
                Modifier.padding(end = 4.dp).size(24.dp).clip(CircleShape).clickable(onClick = onClear),
                contentAlignment = Alignment.Center,
            ) { Icon(Symbols.Close, "Back to Messages", Modifier.size(18.dp)) }
        }
    }
}

/** The applied service as the view's chip is drawn: its mark and name open the side panel; the cross shows every service again. */
@Composable
private fun ServiceChip(service: Service, onServices: () -> Unit, onClear: () -> Unit) {
    val colours = MaterialTheme.colorScheme
    Surface(color = colours.secondaryContainer, contentColor = colours.onSecondaryContainer, shape = CircleShape,
        modifier = Modifier.height(32.dp).testTag("header.service")) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.fillMaxHeight().clip(CircleShape).clickable(onClick = onServices).padding(start = 8.dp, end = 4.dp),
            ) {
                ServiceGlyph(service, colours.onSecondaryContainer, size = 18.dp)
                Spacer(Modifier.width(8.dp))
                Text(service.title, style = MaterialTheme.typography.labelLarge)
            }
            Box(
                Modifier.padding(end = 4.dp).size(24.dp).clip(CircleShape).clickable(onClick = onClear),
                contentAlignment = Alignment.Center,
            ) { Icon(Symbols.Close, "Show every service", Modifier.size(18.dp)) }
        }
    }
}

/**
 * A line under the header while the phone has not been connected to its server for a while: what is shown is the last list it had. The dot beside the
 * search bar says the moment (ConnectionDot), so this waits [LINK_LINE_MS] before it says it in words, with what can be done.
 * Turned away is said at once.
 */
@Composable
private fun LinkLine(store: InboxStore) {
    val link = store.link ?: return
    var late by remember { mutableStateOf(false) }
    LaunchedEffect(link is Link.Connected) {
        late = false
        if (link !is Link.Connected) { kotlinx.coroutines.delay(LINK_LINE_MS); late = true }
    }
    if (link is Link.Connected || !late && link !is Link.Refused) return
    // Through Tailscale, what stands in the way is often the phone's own Tailscale, which the person can put right from here.
    val tailnet = (link as? Link.Waiting)?.reason?.let { tailnetReason(it) }
    val server = (store.mode as? Mode.Live)?.server
    // A server on the tailnet that cannot be reached can be found again: its Tailscale state reset, it is a new device the phone will not connect to by
    // itself (SavedServer.findAgain). Not when this phone's own Tailscale is what stands in the way.
    val findable = link is Link.Waiting && server?.tailnet == true &&
        tailnet != TailnetUnavailable.Reason.SignedOut && tailnet != TailnetUnavailable.Reason.Locked && tailnet != TailnetUnavailable.Reason.Unapproved
    val words = when (link) {
        is Link.Refused -> when (val why = link.reason) {
            is OpenFailure.Refused -> if (why.status == 401) "This phone was removed from the server. Forget the server and ask to join again." else "The server turned this phone away."
            is OpenFailure.WrongCertificate -> "The server answered with another certificate, so Message Link stopped. Forget the server and ask to join again."
            is OpenFailure.TooOld -> "This version of Message Link can't talk to that server. Update the server."
            else -> "Message Link couldn't reach the server."
        }
        else -> when (tailnet) {
            TailnetUnavailable.Reason.SignedOut -> "Tailscale signed this phone out. Sign in again to reach your Message Link Server."
            TailnetUnavailable.Reason.Locked -> "Your Tailscale network uses Tailnet Lock and this phone isn't signed yet. Sign it from a device that can sign."
            TailnetUnavailable.Reason.Unapproved -> "Your Tailscale network asks for new devices to be approved. Approve this phone in Tailscale's admin console."
            TailnetUnavailable.Reason.NoDevice -> "Can't find your Message Link Server on your Tailscale network. Trying again…"
            TailnetUnavailable.Reason.OtherDevice -> "A different device now answers to ${server?.host ?: "your server"}'s name on your Tailscale network, so Message Link won't " +
                "connect to it. If you reset the server's Tailscale, find the server again."
            else -> "Can't reach your Message Link Server. Trying again…"
        }
    }
    Column(Modifier.padding(start = Grid.margin, end = Grid.margin, bottom = 8.dp).testTag("link")) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(words, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.weight(1f))
            if (tailnet == TailnetUnavailable.Reason.SignedOut) TextButton(onClick = { store.signInAgain() }) { Text("Sign in") }
        }
        // Text buttons pad their words by 12 dp; pulled back so the words line up with the line above.
        if (findable) TextButton(
            onClick = { store.findServerAgain() }, enabled = !store.findingAgain,
            modifier = Modifier.offset(x = (-12).dp).testTag("link.findAgain"),
        ) { Text(if (store.findingAgain) "Finding the server…" else "Find the server again") }
    }
}

/** Saved Messages: a message whose conversation the list does not hold now (signed out, or gone at the service). */
private const val SAVED_UNLISTED = "This conversation isn't available right now."
