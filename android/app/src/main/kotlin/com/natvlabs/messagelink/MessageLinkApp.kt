package com.natvlabs.messagelink

import android.content.Intent
import android.net.Uri
import androidx.compose.animation.togetherWith
import androidx.compose.animation.core.VisibilityThreshold
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.material3.LocalMinimumInteractiveComponentSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.VerticalDragHandle
import androidx.compose.material3.adaptive.currentWindowAdaptiveInfoV2
import androidx.compose.material3.adaptive.layout.PaneExpansionAnchor
import androidx.compose.material3.adaptive.layout.calculatePaneScaffoldDirective
import androidx.compose.material3.adaptive.layout.rememberPaneExpansionState
import androidx.compose.material3.adaptive.navigation3.ListDetailSceneStrategy
import androidx.compose.material3.adaptive.navigation3.rememberListDetailSceneStrategy
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.navigation3.runtime.NavKey
import androidx.navigation3.runtime.entryProvider
import androidx.navigation3.runtime.rememberNavBackStack
import androidx.navigation3.ui.NavDisplay
import com.natvlabs.messagelink.ui.NewChatSheet
import com.natvlabs.messagelink.ui.conversation.ConversationScreen
import com.natvlabs.messagelink.ui.conversation.LocalVoicemailPlayed
import com.natvlabs.messagelink.ui.common.LocalPictures
import com.natvlabs.messagelink.ui.inbox.InboxScreen
import com.natvlabs.messagelink.ui.theme.MessagesTheme
import com.natvlabs.messagelink.ui.voicemail.Playbacks
import kotlinx.serialization.Serializable

@Serializable
data object InboxKey : NavKey

@Serializable
data class ConversationKey(val id: String) : NavKey

@Serializable
data object SettingsKey : NavKey

/** The services' own notification settings, for while the server can't be reached (push/ServerWatch.kt). */
@Serializable
data object ServiceNotificationsKey : NavKey

/**
 * Whether opening [id] over what [last] shows slides a conversation in, for the diary's "open request" line: not beside the list
 * on a wide screen ([twoPane]), and not when it is the conversation already open, as open() then puts back an equal entry and nothing moves.
 */
internal fun openSlides(twoPane: Boolean, last: NavKey?, id: String): Boolean = !twoPane && last != ConversationKey(id)

/**
 * The list and the open conversation. On a phone one shows at a time and back returns to the list; on a wide screen
 * (a foldable open, a tablet) they sit side by side, as the PC's list and conversation do.
 */
@Composable
fun MessageLinkApp() {
    val store: InboxStore = viewModel()
    // Times on the screens ("5 min ago", "Today") move on by themselves (ui/common/Words.kt).
    com.natvlabs.messagelink.ui.common.MinuteClock {
    MessagesTheme(choice = when (store.theme) { InboxStore.Theme.Light -> false; InboxStore.Theme.Dark -> true; InboxStore.Theme.System -> null }) {
        val backStack = rememberNavBackStack(InboxKey)
        val directive = calculatePaneScaffoldDirective(currentWindowAdaptiveInfoV2()).copy(horizontalPartitionSpacerSize = 0.dp)
        val twoPane = directive.maxHorizontalPartitions > 1
        // Side by side, the line between the list and the conversation is Material's drag handle: the list is made wider or narrower, settling at its
        // usual width, half the screen, or the conversation at a list's width. One pane at a time (a phone) has no handle.
        val split = rememberPaneExpansionState(anchors = SplitAnchors)
        val strategy = rememberListDetailSceneStrategy<NavKey>(
            directive = directive,
            paneExpansionState = split,
            paneExpansionDragHandle = { state ->
                val interactions = remember { MutableInteractionSource() }
                VerticalDragHandle(
                    modifier = Modifier.paneExpansionDraggable(state, LocalMinimumInteractiveComponentSize.current, interactions),
                    interactionSource = interactions,
                )
            },
        )
        var newChat by androidx.compose.runtime.saveable.rememberSaveable { mutableStateOf(false) }
        var newChatTyped by androidx.compose.runtime.saveable.rememberSaveable { mutableStateOf("") }
        // A conversation asked for from outside the app opens without the slide (the open-request effect below).
        var instant by remember { mutableStateOf(false) }
        val settle = rememberCoroutineScope()

        fun open(id: String) {
            // Opening another conversation replaces the one open rather than stacking behind it.
            if (backStack.lastOrNull() is ConversationKey) backStack.removeAt(backStack.lastIndex)
            backStack.add(ConversationKey(id))
        }

        // Tailscale's sign-in page opens in a Custom Tab over the app, from the first screen, the inbox when Tailscale signed the phone out, or
        // Settings; the app comes back by itself once the node is signed in (InboxStore.returnFromSignIn). Only a web page: the link comes from Tailscale's
        // control server through the node.
        val context = LocalContext.current
        LaunchedEffect(store.openLink) {
            val link = store.openLink ?: return@LaunchedEffect
            com.natvlabs.messagelink.ui.common.WebPages.open(context, link)
            store.linkOpened()
        }
        LaunchedEffect(store.servicesPageRequest) {
            if (!store.servicesPageRequest) return@LaunchedEffect
            store.servicesPageRequest = false
            if (backStack.lastOrNull() != ServiceNotificationsKey) backStack.add(ServiceNotificationsKey)
        }

        // Google Sans asked for at once, behind the splash, so the first screen is drawn in it.
        com.natvlabs.messagelink.ui.theme.PreloadFonts()
        if (store.mode == Mode.Opening) return@MessagesTheme
        if (store.mode == Mode.NotJoined) { com.natvlabs.messagelink.ui.join.FirstRun(store); return@MessagesTheme }
        (store.mode as? Mode.Unopened)?.let { com.natvlabs.messagelink.ui.join.UnopenedScreen(store, it.tries); return@MessagesTheme }
        val faces = remember(store) {
            object : com.natvlabs.messagelink.ui.common.Faces {
                override suspend fun kept(face: com.natvlabs.messagelink.model.Face) = store.keptFace(face)
                override suspend fun fresh(face: com.natvlabs.messagelink.model.Face) = store.freshFace(face)
            }
        }
        CompositionLocalProvider(
            LocalVoicemailPlayed provides store::markHeard, LocalPictures provides store::picture,
            com.natvlabs.messagelink.ui.common.LocalMediaFiles provides store::originalOf, com.natvlabs.messagelink.ui.common.LocalRecordings provides store::recordingOf,
            com.natvlabs.messagelink.ui.common.LocalFaces provides faces,
            com.natvlabs.messagelink.ui.common.LocalServiceBadges provides store.serviceBadges,
        ) {
        // Test tags reach the accessibility tree as resource ids, so a layout dump can measure the grid.
        Box(Modifier.fillMaxSize().background(MaterialTheme.colorScheme.surface).semantics { testTagsAsResourceId = true }) {
            NavDisplay(
                backStack = backStack,
                onBack = { backStack.removeLastOrNull() },
                sceneStrategies = listOf(strategy),
                // A conversation comes in from the right over the list, which steps back a little; back reverses it, the back gesture with the finger.
                // NavDisplay's own crossfade shows both screens at once for most of the way, with nothing moving.
                transitionSpec = { if (instant) androidx.compose.animation.EnterTransition.None togetherWith androidx.compose.animation.ExitTransition.None else Motion.forward },
                popTransitionSpec = { Motion.back },
                predictivePopTransitionSpec = { Motion.back },
                entryProvider = entryProvider {
                    entry<InboxKey>(
                        metadata = ListDetailSceneStrategy.listPane(detailPlaceholder = { NothingOpen() }),
                    ) {
                        InboxScreen(
                            store = store,
                            selectedId = if (twoPane) (backStack.lastOrNull() as? ConversationKey)?.id else null,
                            onOpen = { open(it.id) },
                            onNewChat = { newChat = true },
                            onClose = { if (backStack.lastOrNull() is ConversationKey) backStack.removeAt(backStack.lastIndex) },
                            onSettings = { backStack.add(SettingsKey) },
                        )
                    }
                    entry<ConversationKey>(metadata = ListDetailSceneStrategy.detailPane()) { key ->
                        ConversationScreen(store, key.id, showBack = !twoPane, onBack = { backStack.removeLastOrNull() })
                    }
                    entry<SettingsKey> { com.natvlabs.messagelink.ui.settings.SettingsScreen(store, onBack = { backStack.removeLastOrNull() },
                        onServices = { backStack.add(ServiceNotificationsKey) }) }
                    entry<ServiceNotificationsKey> { com.natvlabs.messagelink.ui.settings.ServiceNotificationsPage(onBack = { backStack.removeLastOrNull() }) }
                },
            )
            // Moves the playing voicemail along, wherever it is shown.
            Playbacks.Driver()
            if (newChat) NewChatSheet(store, onPick = { store.promote(it); open(it); newChat = false; newChatTyped = "" }, onDismiss = { newChat = false; newChatTyped = "" }, typed = newChatTyped)
            // A number the dialer's Message (or an sms: link) asked to text: its Google Messages conversation once connected, or New chat with the number
            // typed in when that cannot open (the sample, no Google Messages account, the server said no).
            val connected = store.link is com.natvlabs.messagelink.protocol.Link.Connected
            LaunchedEffect(store.texting, connected) {
                val to = store.texting ?: return@LaunchedEffect
                if (store.mode is Mode.Live && !connected) return@LaunchedEffect
                val id = if (store.mode is Mode.Live) store.openTexting(to) else null
                store.textingDone()
                if (id != null) open(id) else { newChatTyped = to.number; newChat = true }
            }
            // An open conversation that became part of a merge (merged from its own screen, or on the PC) follows it in place: its own row is gone, and
            // its screen would draw nothing until backed out of.
            // Any conversation on the stack, not only the top one: Settings over it while the PC merges it would leave it blank when Settings closed,
            // so the stack's changes ask again too.
            LaunchedEffect(store.chats, backStack.size, backStack.lastOrNull()) {
                for (index in backStack.indices) {
                    val held = backStack[index] as? ConversationKey ?: continue
                    if (store.chat(held.id) != null) continue
                    val merged = store.listIdOf(held.id)?.takeIf { it != held.id }
                    if (merged == null) {
                        // Gone (unmerged or deleted, here or on another device): its screen draws nothing, so it is closed. A moment first: the list is
                        // rebuilt as a reconnect brings it back, and this runs again as it changes.
                        if (index != backStack.lastIndex || store.chats.isEmpty()) continue
                        kotlinx.coroutines.delay(1500)
                        if (store.chat(held.id) == null && store.listIdOf(held.id) == null && backStack.lastOrNull() == held) backStack.removeAt(backStack.lastIndex)
                        break
                    }
                    val top = index == backStack.lastIndex
                    if (top) instant = true
                    backStack[index] = ConversationKey(merged)
                    if (top) settle.launch { repeat(3) { androidx.compose.runtime.withFrameNanos { } }; instant = false }
                }
            }
            // A tapped notification's conversation, once the list has it: in place, with no slide over a list the person never asked to see. The
            // transition is picked as the scene changes, a frame or two on, so it is let go of after that.
            // Keyed on the list's id for it, read from the list as it is: a refreshed list of the same size that now has it opens it too. Asked
            // for once: openRequestDone lets the request go.
            val askedId = store.openRequest?.let(store::listIdOf)
            LaunchedEffect(store.openRequest, askedId) {
                store.openRequest ?: return@LaunchedEffect
                askedId?.let { id ->
                    val outside = store.openFromOutside
                    // For the diary: asked before open() changes what is last.
                    val animated = !outside && openSlides(twoPane, backStack.lastOrNull(), id)
                    if (outside) instant = true
                    open(id)
                    store.openRequestDone(animated)
                    if (outside) settle.launch { repeat(3) { androidx.compose.runtime.withFrameNanos { } }; instant = false }
                }
            }
            // Notifications, asked for once, when the server first takes this phone's push address. Counted as asked only once answered: a phone that
            // signs up while the app is behind another (pushes turned on from the PC) would never be shown the question, as Android
            // shows none to an app off the screen, so it waits until the app is in front.
            val asked = remember { context.getSharedPreferences("looks", android.content.Context.MODE_PRIVATE) }
            val notifications = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
                asked.edit().putBoolean("notifications-asked", true).apply()
            }
            val lifecycle = androidx.lifecycle.compose.LocalLifecycleOwner.current.lifecycle
            LaunchedEffect(store.pushOn) {
                // Below Android 13 there is no permission to ask: notifications are on unless the person turned them off.
                if (!store.pushOn || android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.TIRAMISU) return@LaunchedEffect
                lifecycle.currentStateFlow.first { it.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED) }
                if (context.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) == android.content.pm.PackageManager.PERMISSION_GRANTED) return@LaunchedEffect
                if (asked.getBoolean("notifications-asked", false)) return@LaunchedEffect
                notifications.launch(android.Manifest.permission.POST_NOTIFICATIONS)
            }
            // Something shared from another app: which conversation it goes to; it then waits in that composer.
            store.sharing?.let { shared -> com.natvlabs.messagelink.ui.ShareSheet(store, shared, onPick = { store.shareTo(it); open(it) }, onDismiss = { store.dropShare() }) }
        }
        }
    }
    }
}

@Composable
private fun NothingOpen() {
    Box(Modifier.fillMaxSize().background(MaterialTheme.colorScheme.surface), contentAlignment = Alignment.Center) {
        Text(
            "Select a conversation to write a message.",
            style = MaterialTheme.typography.bodyLarge,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            textAlign = TextAlign.Center,
            modifier = Modifier.padding(32.dp),
        )
    }
}

/** Where a dragged split between the list and the conversation settles. */
private val SplitAnchors = listOf(
    PaneExpansionAnchor.Offset.fromStart(360.dp),
    PaneExpansionAnchor.Proportion(0.5f),
    PaneExpansionAnchor.Offset.fromEnd(360.dp),
)

/**
 * Moving between the list and a conversation: the conversation the full width, the list a quarter of it, on a spring. The expressive scheme's spatial
 * stiffness without its bounce: a whole screen overshooting would show the edge of the one behind. The emphasized-decelerate curve
 * covers most of the way in its first frames: at a tenth of the speed the conversation is three quarters across two frames in, and back throws it
 * nearly off the screen as fast. A spring starts from rest, or from the finger's own speed after a back gesture, and settles.
 */
private object Motion {
    private val glide = androidx.compose.animation.core.spring(
        dampingRatio = androidx.compose.animation.core.Spring.DampingRatioNoBouncy,
        stiffness = 380f,
        visibilityThreshold = androidx.compose.ui.unit.IntOffset.VisibilityThreshold,
    )

    val forward = androidx.compose.animation.slideInHorizontally(glide) { it } togetherWith
        androidx.compose.animation.slideOutHorizontally(glide) { -it / 4 }

    val back = androidx.compose.animation.slideInHorizontally(glide) { -it / 4 } togetherWith
        androidx.compose.animation.slideOutHorizontally(glide) { it }
}
