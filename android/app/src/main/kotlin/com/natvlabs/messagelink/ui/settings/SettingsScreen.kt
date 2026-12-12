package com.natvlabs.messagelink.ui.settings

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.requiredSize
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.ui.Alignment
import androidx.compose.ui.draw.clip
import androidx.compose.ui.res.colorResource
import androidx.compose.ui.res.painterResource
import com.natvlabs.messagelink.R
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LargeFlexibleTopAppBar
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SegmentedListItem
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.ToggleButton
import androidx.compose.material3.ToggleButtonDefaults
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import kotlinx.coroutines.launch
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.LifecycleResumeEffect
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.Mode
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.Link
import com.natvlabs.messagelink.push.Notifications
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.common.sizeWords
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * Settings, kept lean as the PC's are (one line a setting, the explanation behind it): the server and how the phone reaches it, Private reading for each
 * service (shared with every device), notifications, labels, appearance, what is stored on the phone, and about. Each section is Material's segmented list
 * (rounded cards joined into a group) under a large title that folds into the bar as the page scrolls.
 */
@Composable
fun SettingsScreen(store: InboxStore, onBack: () -> Unit, onServices: () -> Unit = {}) {
    val context = LocalContext.current
    var forgetting by remember { mutableStateOf(false) }
    var signingOut by remember { mutableStateOf<SignOut?>(null) }
    var readingPage by remember { mutableStateOf(false) }
    var managingLabels by remember { mutableStateOf(false) }
    // Null until the folders have been measured.
    var stored by remember { mutableStateOf<Long?>(null) }
    LaunchedEffect(store) { stored = store.storedMedia() }
    // Mark old calls and voicemails read: asked, how many were asked about, how many have gone while it runs, and what Voice took when it is done.
    var askingCalls by remember { mutableStateOf(false) }
    var callsAsked by remember { mutableIntStateOf(0) }
    val markingCalls = store.callsMarking
    var callsMarked by remember { mutableStateOf<String?>(null) }
    val scope = rememberCoroutineScope()
    if (readingPage) { PrivateReadingPage(store) { readingPage = false }; return }
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    // Segmented groups stand on a slightly deeper ground than their rows, as Android's own Settings: on the plain surface the rows, which are the surface,
    // don't show as groups at all.
    val ground = MaterialTheme.colorScheme.surfaceContainer
    Scaffold(
        containerColor = ground,
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            LargeFlexibleTopAppBar(
                title = { Text("Settings") },
                navigationIcon = { IconButton(onClick = onBack, Modifier.testTag("settings.back")) { Icon(Symbols.ArrowBack, "Back") } },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = ground, scrolledContainerColor = MaterialTheme.colorScheme.surfaceContainerHigh),
                scrollBehavior = scroll,
            )
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize().verticalScroll(rememberScrollState()).navigationBarsPadding()) {
            // No heading: the row says Notifications itself, and a heading would repeat its words.
            Section(null) {
                // On once the server sends pushes (its owner's Firebase project); how they look and sound is Android's own setting, read again on coming back from it.
                var allowed by remember { mutableStateOf(Notifications.allowed(context)) }
                LifecycleResumeEffect(Unit) { allowed = Notifications.allowed(context); onPauseOrDispose { } }
                val androidSettings = {
                    runCatching {
                        context.startActivity(android.content.Intent(android.provider.Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                            .putExtra(android.provider.Settings.EXTRA_APP_PACKAGE, context.packageName))
                    }
                    Unit
                }
                // With pushes on, the server status notice (push/ServerWatch.kt) and the page it opens, under the row: also while the server is away, as the
                // phone opened then has not signed up again.
                val watched = store.pushOn || com.natvlabs.messagelink.push.ServerWatch.watching(context)
                val rows = if (watched) 3 else 1
                when {
                    store.pushOn && !allowed -> SettingRow(0, rows, Symbols.Notifications, "Notifications", "Off in Android's settings. Tap to turn them on", tag = "settings.notifications", onClick = androidSettings)
                    store.pushOn -> SettingRow(0, rows, Symbols.Notifications, "Notifications", "On. Choose how they look and sound in Android's settings", tag = "settings.notifications", onClick = androidSettings)
                    store.pushUnsupported -> SettingRow(0, rows, Symbols.Notifications, "Notifications", "This phone's secure storage can't hold the key notifications need")
                    // The server sends pushes, but not to this package (a Play install where only the development copy was added to Firebase).
                    store.pushNoApp -> MissingAppRow(store.packageName)
                    else -> SettingRow(0, rows, Symbols.Notifications, "Notifications", if (store.mode is Mode.Live) "Not set up on your Message Link Server yet" else "Not available with sample conversations")
                }
                if (watched) {
                    var watching by remember { mutableStateOf(com.natvlabs.messagelink.push.ServerWatch.enabled(context)) }
                    SwitchRow(1, rows, "Server status", "Tell me when Message Link can't reach your server", watching,
                        { watching = it; com.natvlabs.messagelink.push.ServerWatch.setEnabled(context, it) }, tag = "settings.serverStatus") { Icon(Symbols.Dns, null) }
                    SettingRow(2, rows, Symbols.Forum, "Services' own notifications", "Turn them on in each service's app while your server can't be reached",
                        tag = "settings.serviceNotifications", onClick = onServices)
                }
            }

            // Save contacts from your PC (protocol 29): a PC's Add to contacts is written by this phone into the Google account chosen here, which Google syncs.
            if (store.mode is Mode.Live) Section("Contacts") { ContactsFromPc(store) }

            Section("Appearance") {
                // A label over the buttons, in line with the rows' icons and the heading above, as a list item's overline.
                Text("Theme", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(start = 16.dp, end = 16.dp, bottom = 4.dp))
                ThemeChoice(store.theme) { store.chooseTheme(it) }
                Spacer(Modifier.height(8.dp))
                // Each with an icon, so its words line up with every other row's: without one they start at the card's edge.
                SwitchRow(0, 2, "Service icons", "Show the service's icon on each conversation's picture", store.serviceBadges, { store.showServiceBadges(it) }, tag = "settings.badges") {
                    Icon(Symbols.AccountCircle, null)
                }
                // The PC's Delivery status as text, in its words.
                SwitchRow(1, 2, "Delivery status as text", "Show Sent, Delivered and Read in words instead of icons", store.receiptsAsText,
                    { store.showReceiptsAsText(it) }, tag = "settings.receipts") { Icon(Symbols.DoneAll, null) }
            }

            // Private reading is set once and seldom touched: one row saying where it is on, opening its own page (the PC's Customize…), rather than
            // five rows near the top of Settings.
            Section("Privacy") {
                val on = Service.entries.filter { it.privateReading && store.readsPrivately(it) }
                val detail = when (on.size) {
                    0 -> "Off"
                    Service.entries.count { it.privateReading } -> "On for every service"
                    1 -> "On for ${on[0].title}"
                    2 -> "On for ${on[0].title} and ${on[1].title}"
                    else -> "On for ${on.size} services"
                }
                SettingRow(0, 1, Symbols.LockOutline, "Private reading", detail, tag = "settings.reading") { readingPage = true }
            }

            Section("Labels") {
                // Shared with the PC: renamed, recolored or deleted here for every conversation that wears one, on every device.
                val count = remember(managingLabels) { store.labels().size }
                val detail = when (count) { 0 -> "None yet. Long-press a conversation to add one"; 1 -> "1 label"; else -> "$count labels" }
                SettingRow(0, 1, Symbols.Label, "Manage labels", detail, tag = "settings.labels",
                    onClick = if (count == 0) null else ({ managingLabels = true }))
            }

            // Google Voice keeps every call and voicemail as a thread of its own, and the phone reads the whole list where the PC reads a page, so years
            // of them can show unread here alone; this tells Voice once. Shown while there are some, and while it runs and just after.
            val oldCalls by produceState(0, store.chats) { value = store.oldCallRecords() }
            if (oldCalls > 0 || markingCalls != null || callsMarked != null) Section("Google Voice") {
                val detail = markingCalls?.let { (gone, asked) -> "Marking read… $gone of $asked" } ?: callsMarked
                    ?: "$oldCalls calls and voicemails from before ${oldCallsBefore()} are unread"
                SettingRow(0, 1, Symbols.Voicemail, "Mark old calls and voicemails read", detail, tag = "settings.oldCalls",
                    onClick = if (markingCalls == null && oldCalls > 0) ({ callsAsked = oldCalls; askingCalls = true }) else null)
            }

            Section("Texting from other apps") {
                // Android lets no app but the default SMS app claim these links, and that role stays Google Messages' (the server sends through it), so
                // this only reads which app opens them and takes the person to the page that clears another app's "always", read again on coming back.
                var opener by remember { mutableStateOf(TextingLinks.opener(context)) }
                LifecycleResumeEffect(Unit) { opener = TextingLinks.opener(context); onPauseOrDispose { } }
                val current = opener
                // What opens them, as a fact, with no steps in the row; a tap on another app's name goes straight to its Open by default page.
                when {
                    current == context.packageName -> SettingRow(0, 1, Symbols.Dialpad, "Texting from Phone and Contacts", "Opens in Message Link")
                    // A tap opens Android's own Open with, where Message Link and Always save the choice (TextingLinks).
                    current == null -> SettingRow(0, 1, Symbols.Dialpad, "Texting from Phone and Contacts", "Android asks which app to use",
                        tag = "settings.texting") { TextingLinks.offer(context) }
                    else -> SettingRow(0, 1, Symbols.Dialpad, "Texting from Phone and Contacts", "Opens in ${appLabel(context, current)}",
                        tag = "settings.texting") {
                        val app = android.net.Uri.fromParts("package", current, null)
                        runCatching { context.startActivity(android.content.Intent(android.provider.Settings.ACTION_APP_OPEN_BY_DEFAULT_SETTINGS, app)) }
                            .recoverCatching { context.startActivity(android.content.Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS, app)) }
                    }
                }
            }

            Section("Storage") {
                val size = stored
                SettingRow(0, 1, Symbols.DeleteSweep, "Clear downloaded media",
                    when {
                        size == null -> null
                        size <= 0L -> "Nothing downloaded"
                        else -> "${sizeWords(size)} of photos, videos, voice messages and files. They download again when you open them"
                    },
                    tag = "settings.media") { scope.launch { store.clearStoredMedia(); stored = store.storedMedia() } }
            }

            // How this phone reaches a server on its owner's Tailscale network: only for one reached that way.
            if (store.mode is Mode.Live && store.serverAddress?.tailnet == true) TailscaleSection(store,
                onSignOut = { signingOut = SignOut.Only }, onOtherAccount = { signingOut = SignOut.ThenSignIn })

            // Near the end, as Android apps keep signing out: Forget this server is not one to reach by accident.
            Section("Message Link Server") {
                val live = store.mode is Mode.Live
                val status = when {
                    store.link is Link.Connected -> if (store.serverAddress?.tailnet == true) "Connected through Tailscale" else "Connected"
                    else -> "Not connected"
                }
                // Under its heading the row is the connection itself, its address below, rather than the heading's words again.
                val host = store.serverAddress?.host
                SettingRow(0, 2, Symbols.Dns,
                    if (live) status else "Sample conversations",
                    if (live) host?.takeIf { it.isNotEmpty() } else "Made-up people. Nothing you do here is sent",
                    tag = "settings.server",
                )
                SettingRow(1, 2, Symbols.LinkOff, if (live) "Forget this server" else "Leave sample conversations", null, tag = "settings.forget") {
                    if (live) forgetting = true else { store.leaveSample(); onBack() }
                }
            }

            Section("About") {
                val version = runCatching { context.packageManager.getPackageInfo(context.packageName, 0).versionName }.getOrNull() ?: ""
                SettingRow(0, 3, Symbols.Info, "Message Link", "Version $version")
                // The phone's diary, filtered again as it leaves (DiaryExport), handed to whatever app the person picks.
                SettingRow(1, 3, Symbols.LockOutline, "Privacy policy", null, tag = "settings.privacy", trailing = Symbols.OpenInNew) {
                    com.natvlabs.messagelink.ui.common.WebPages.open(context, com.natvlabs.messagelink.Website.PRIVACY)
                }
                SettingRow(2, 3, Symbols.Share, "Share diagnostic log", "Send the app's connection log to help find a problem. It has times and counts, never messages or names.",
                    tag = "settings.diary") { scope.launch { shareDiary(context) } }
            }
            Spacer(Modifier.height(16.dp))
        }
    }
    if (managingLabels) com.natvlabs.messagelink.ui.ManageLabelsSheet(store) { managingLabels = false }
    if (forgetting) AlertDialog(
        onDismissRequest = { forgetting = false },
        title = { Text("Forget this server?") },
        text = { Text(FORGET_SERVER_BODY) },
        confirmButton = { TextButton(onClick = { forgetting = false; store.forget() }) { Text("Forget") } },
        dismissButton = { TextButton(onClick = { forgetting = false }) { Text("Cancel") } },
    )
    // Use another account signs out first, so it asks the same question as Sign out, then opens sign-in.
    signingOut?.let { asked ->
        AlertDialog(
            onDismissRequest = { signingOut = null },
            title = { Text("Sign out of Tailscale?") },
            text = { Text("This phone leaves your Tailscale network and stops reaching your Message Link Server until you sign in again.") },
            confirmButton = {
                TextButton(onClick = {
                    signingOut = null
                    if (asked == SignOut.ThenSignIn) store.useAnotherTailscaleAccount() else store.signOutOfTailscale()
                }, Modifier.testTag("settings.tailscale.signout.confirm")) { Text("Sign out") }
            },
            dismissButton = { TextButton(onClick = { signingOut = null }) { Text("Cancel") } },
        )
    }
    if (askingCalls) AlertDialog(
        onDismissRequest = { askingCalls = false },
        title = { Text("Mark $callsAsked old calls and voicemails read?") },
        text = {
            Text("Calls and voicemails from before ${oldCallsBefore()} will show as read everywhere, in the Google Voice app and on your PC too. " +
                "The last week's stay unread. Texts aren't changed.")
        },
        confirmButton = {
            TextButton(onClick = {
                askingCalls = false
                scope.launch {
                    val (taken, asked) = store.markOldCallRecordsRead().await()
                    callsMarked = if (taken >= asked) "Marked $taken read" else "Marked $taken of $asked read. Google Voice didn't take the rest"
                }
            }, Modifier.testTag("settings.oldCalls.confirm")) { Text("Mark read") }
        },
        dismissButton = { TextButton(onClick = { askingCalls = false }) { Text("Cancel") } },
    )
}

/**
 * Save contacts from your PC: on asks for the contacts permission, then which Google account new contacts go to (the one Google account on the phone without
 * asking, Android's own chooser when there are several or none), and a second row changes the account. Read again on coming back to the screen, since the
 * permission is withdrawn in Android's settings.
 */
@Composable
private fun ColumnScope.ContactsFromPc(store: InboxStore) {
    val context = LocalContext.current
    val setting = com.natvlabs.messagelink.contacts.PhoneContactsSetting
    var allowed by remember { mutableStateOf(setting.allowed(context)) }
    LifecycleResumeEffect(Unit) { allowed = setting.allowed(context); onPauseOrDispose { } }
    var refused by remember { mutableStateOf(false) }
    val chooser = androidx.activity.compose.rememberLauncherForActivityResult(androidx.activity.result.contract.ActivityResultContracts.StartActivityForResult()) { result ->
        result.data?.getStringExtra(android.accounts.AccountManager.KEY_ACCOUNT_NAME)?.takeIf { it.isNotBlank() }?.let(store::saveContactsFromPc)
    }
    fun chooseAccount(always: Boolean) {
        val accounts = setting.googleAccounts(context)
        if (accounts.size == 1 && !always) store.saveContactsFromPc(accounts[0])
        else runCatching {
            chooser.launch(android.accounts.AccountManager.newChooseAccountIntent(null, null, arrayOf(com.natvlabs.messagelink.contacts.GOOGLE_ACCOUNT), null, null, null, null))
        }
    }
    val asking = androidx.activity.compose.rememberLauncherForActivityResult(androidx.activity.result.contract.ActivityResultContracts.RequestMultiplePermissions()) { granted ->
        allowed = setting.allowed(context)
        refused = !allowed
        if (allowed) chooseAccount(always = false)
    }
    val account = store.contactsAccount
    val on = account != null
    val detail = when {
        on && !allowed -> "Message Link can't reach your contacts. Allow it in Android's settings"
        refused -> "Message Link needs your permission to save contacts"
        else -> "Add people to your Google contacts from Message Link on your PC"
    }
    SwitchRow(0, if (on) 2 else 1, "Save contacts from your PC", detail, on, { turnOn ->
        if (!turnOn) store.saveContactsFromPc(null)
        else if (setting.allowed(context)) chooseAccount(always = false)
        else asking.launch(setting.permissions)
    }, tag = "settings.contacts") { Icon(Symbols.PersonAdd, null) }
    if (on) {
        if (!allowed) SettingRow(1, 2, Symbols.AccountCircle, "Google account", account, tag = "settings.contacts.permission") {
            runCatching {
                context.startActivity(android.content.Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS, android.net.Uri.fromParts("package", context.packageName, null)))
            }
        }
        else SettingRow(1, 2, Symbols.AccountCircle, "Google account", account, tag = "settings.contacts.account") { chooseAccount(always = true) }
    }
}

/** What confirming Sign out of Tailscale does: sign out only, or sign out and open sign-in for another account. */
private enum class SignOut { Only, ThenSignIn }

/** Forget this server's dialog, in Settings and on the screen shown while the phone's saved server will not open. */
internal const val FORGET_SERVER_BODY = "This phone disconnects from the server. To use it again, ask to join and approve it on the Message Link server. " +
    "It stays listed until you remove it on the server's page."

/** Private reading's own page: what it does, then a switch for each service. Back returns to Settings. */
@Composable
private fun PrivateReadingPage(store: InboxStore, onBack: () -> Unit) {
    androidx.activity.compose.BackHandler(onBack = onBack)
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    val ground = MaterialTheme.colorScheme.surfaceContainer
    Scaffold(
        containerColor = ground,
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            LargeFlexibleTopAppBar(
                title = { Text("Private reading") },
                navigationIcon = { IconButton(onClick = onBack, Modifier.testTag("settings.reading.back")) { Icon(Symbols.ArrowBack, "Back") } },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = ground, scrolledContainerColor = MaterialTheme.colorScheme.surfaceContainerHigh),
                scrollBehavior = scroll,
            )
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize().verticalScroll(rememberScrollState()).navigationBarsPadding()) {
            Text(
                "Read without the other person knowing. On the services you turn on, opening a conversation sends no read receipt and nobody sees you typing. " +
                    "It still shows as read in Message Link. Your PC uses the same choices.",
                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(start = Grid.margin + 16.dp, end = Grid.margin + 16.dp, top = 8.dp),
            )
            Section("Services") {
                // Not Hermes: it is told of no read or typing, so there is nothing to keep from it.
                val services = Service.entries.filter { it.privateReading }
                services.forEachIndexed { index, service ->
                    SwitchRow(index, services.size, service.title, null, store.readsPrivately(service), { store.setPrivateReading(service, it) },
                        tag = "settings.reading.${service.name}") { ServiceGlyph(service, MaterialTheme.colorScheme.onSurfaceVariant, size = 24.dp) }
                }
            }
            Spacer(Modifier.height(16.dp))
        }
    }
}

/**
 * The services' own notification settings, opened from the server status notice (push/ServerWatch.kt) and from Settings: one row for each service app
 * installed, which opens that app's page in Android's settings, as no app may switch another's notifications. Read again on coming back, in case one was
 * installed or removed meanwhile.
 */
@Composable
fun ServiceNotificationsPage(onBack: () -> Unit) {
    val context = LocalContext.current
    var installed by remember { mutableStateOf(com.natvlabs.messagelink.push.ServerWatch.installed(context)) }
    LifecycleResumeEffect(Unit) { installed = com.natvlabs.messagelink.push.ServerWatch.installed(context); onPauseOrDispose { } }
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    val ground = MaterialTheme.colorScheme.surfaceContainer
    Scaffold(
        containerColor = ground,
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            LargeFlexibleTopAppBar(
                title = { Text("Services' own notifications") },
                navigationIcon = { IconButton(onClick = onBack, Modifier.testTag("settings.services.back")) { Icon(Symbols.ArrowBack, "Back") } },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = ground, scrolledContainerColor = MaterialTheme.colorScheme.surfaceContainerHigh),
                scrollBehavior = scroll,
            )
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize().verticalScroll(rememberScrollState()).navigationBarsPadding()) {
            Text(
                "Message Link's notifications come from your server. While it can't be reached, turn on notifications in each service's own app, " +
                    "and turn them off again once it's back.",
                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(start = Grid.margin + 16.dp, end = Grid.margin + 16.dp, top = 8.dp),
            )
            Section("Services") {
                if (installed.isEmpty()) SettingRow(0, 1, null, "None of the services' apps is on this phone", null, tag = "settings.services.none")
                installed.forEachIndexed { index, (service, app) ->
                    SegmentedListItem(
                        onClick = { com.natvlabs.messagelink.push.ServerWatch.openSettings(context, app) },
                        shapes = ListItemDefaults.segmentedShapes(index, installed.size),
                        colors = rowColours(),
                        modifier = Modifier.testTag("settings.services.${service.name}"),
                        leadingContent = { ServiceGlyph(service, MaterialTheme.colorScheme.onSurfaceVariant, size = 24.dp) },
                        supportingContent = { Text("Open its notification settings") },
                        trailingContent = { Icon(Symbols.OpenInNew, null) },
                        verticalAlignment = Alignment.CenterVertically,
                    ) { Text(service.title) }
                }
            }
            Spacer(Modifier.height(16.dp))
        }
    }
}

/**
 * This phone on the Tailscale network it reaches the server through: the account it signed in with, its machine name, whether it reaches the server directly or through
 * Tailscale's relays, when its key expires (with the machine's page in Tailscale's admin console, where expiry is turned off), and Use another account and
 * Sign out. Read from the node's memory as Settings opens and every few seconds while it shows: the path changes as the phone moves between networks.
 */
@Composable
private fun TailscaleSection(store: InboxStore, onSignOut: () -> Unit, onOtherAccount: () -> Unit) {
    val context = LocalContext.current
    val now by produceState<com.natvlabs.messagelink.TailscaleNow?>(null, store.link) {
        while (true) {
            value = store.tailscaleNow()
            kotlinx.coroutines.delay(5_000)
        }
    }
    val info = now
    Section("Tailscale") {
        SettingRow(0, 6, Symbols.AccountCircle, "Account", when {
            info == null -> "…"
            info.signedOut -> "Signed out of your Tailscale network"
            else -> info.user ?: "…"
        }, tag = "settings.tailscale.account")
        SettingRow(1, 6, Symbols.Smartphone, "This phone's name", info?.name ?: "…", tag = "settings.tailscale.name")
        SettingRow(2, 6, Symbols.Route, "Connection to your server", when (info?.path) {
            "direct" -> "Direct (fastest)"
            "relayed" -> "Through Tailscale's relay (slower)"
            "none" -> "Not connected yet"
            else -> "Not known yet"
        }, tag = "settings.tailscale.path")
        val expires = info?.expires
        val machine = info?.address?.let { "https://login.tailscale.com/admin/machines/$it" }
        SettingRow(3, 6, Symbols.VpnKey, "Stay signed in", when {
            info?.expiryOff == true -> "Yes. Key expiry is off"
            // Tapping opens the phone in Tailscale's admin console; the words are the console's own menu, Machine settings then Disable key expiry.
            expires != null -> "Tailscale signs this phone out on ${expiryDate(expires)}. Tap, then choose Machine settings and Disable key expiry"
            else -> "Not known yet"
        }, tag = "settings.tailscale.expiry", onClick = machine?.let { { com.natvlabs.messagelink.ui.common.WebPages.open(context, it) } })
        if (info?.signedOut == true) SettingRow(4, 6, Symbols.AccountCircle, "Sign in to Tailscale", null, tag = "settings.tailscale.signin") { store.signInAgain() }
        else SettingRow(4, 6, Symbols.SwitchAccount, "Use another account", null, tag = "settings.tailscale.other", onClick = onOtherAccount)
        SettingRow(5, 6, Symbols.Logout, "Sign out", null, tag = "settings.tailscale.signout", onClick = if (info?.signedOut == true) null else onSignOut)
    }
}

/** When a key expires, as the phone writes a date ("Nov 30, 2026"). */
private fun expiryDate(at: java.time.Instant): String =
    at.atZone(java.time.ZoneId.systemDefault()).toLocalDate().format(java.time.format.DateTimeFormatter.ofLocalizedDate(java.time.format.FormatStyle.MEDIUM))

/**
 * The server sends notifications, but its Firebase project has no app for this build's package: said in place of "not set up", with the package
 * copied by tapping the row, to paste into Firebase's Add app.
 */
@Composable
private fun MissingAppRow(packageName: String) {
    val context = LocalContext.current
    SegmentedListItem(
        onClick = {
            context.getSystemService(android.content.ClipboardManager::class.java)?.setPrimaryClip(android.content.ClipData.newPlainText("Package", packageName))
            // Android 13 and later confirm a copy themselves.
            if (android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.TIRAMISU) android.widget.Toast.makeText(context, "Copied", android.widget.Toast.LENGTH_SHORT).show()
        },
        shapes = ListItemDefaults.segmentedShapes(0, 1),
        colors = rowColours(),
        modifier = Modifier.testTag("settings.notifications"),
        leadingContent = { Icon(Symbols.Notifications, null) },
        supportingContent = { Text("Tap to copy $packageName, then add it to your server's Firebase project") },
        trailingContent = { Icon(Symbols.ContentCopy, "Copy $packageName") },
        verticalAlignment = Alignment.CenterVertically,
    ) { Text("Notifications aren't set up for this app") }
}

/** A heading, then the section's rows as one segmented group inset by the screen margin. The heading lines up with the rows' icons. */
@Composable
private fun Section(title: String?, rows: @Composable ColumnScope.() -> Unit) {
    if (title == null) Spacer(Modifier.height(8.dp))
    else Text(title, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.padding(start = Grid.margin + 16.dp, top = 20.dp, bottom = 8.dp))
    Column(Modifier.padding(horizontal = Grid.margin), verticalArrangement = Arrangement.spacedBy(ListItemDefaults.SegmentedGap), content = rows)
}

// Google's app calls itself Messages too, so it is named in full here.
private fun appLabel(context: android.content.Context, packageName: String): String = if (packageName == "com.google.android.apps.messaging") "Google Messages" else
    runCatching { context.packageManager.getApplicationLabel(context.packageManager.getApplicationInfo(packageName, 0)).toString() }.getOrNull() ?: "Another app"

/** Row [index] of [count] in its section: the first and last follow the group's outer corners. */
// Every row's icon and switch sit centered on it: Material puts them at the top of a row of three lines, which leaves them level with
// some titles and not others.
@Composable
private fun SettingRow(index: Int, count: Int, icon: ImageVector?, title: String, detail: String?, tag: String? = null, trailing: ImageVector? = null,
    onClick: (() -> Unit)? = null) {
    val shapes = ListItemDefaults.segmentedShapes(index, count)
    val modifier = if (tag != null) Modifier.testTag(tag) else Modifier
    val leading: (@Composable () -> Unit)? = icon?.let { { Icon(it, null) } }
    val supporting: (@Composable () -> Unit)? = detail?.let { { Text(it) } }
    // The shortcut icon: the row opens a page in the browser rather than another screen.
    val trailingIcon: (@Composable () -> Unit)? = trailing?.let { { Icon(it, null) } }
    val colors = rowColours()
    if (onClick != null) SegmentedListItem(onClick = onClick, shapes = shapes, colors = colors, modifier = modifier, leadingContent = leading, supportingContent = supporting,
        trailingContent = trailingIcon, verticalAlignment = Alignment.CenterVertically) { Text(title) }
    else SegmentedListItem(shapes = shapes, colors = colors, modifier = modifier, leadingContent = leading, supportingContent = supporting,
        verticalAlignment = Alignment.CenterVertically) { Text(title) }
}

// The rows on the brightest surface: white on the light ground, and a step lighter than the ground in dark.
@Composable
private fun rowColours() = ListItemDefaults.segmentedColors(containerColor = MaterialTheme.colorScheme.surfaceBright)

/** A setting that is on or off: the whole row flips it, with the phone's toggle feel. */
@Composable
private fun SwitchRow(
    index: Int, count: Int, title: String, detail: String?, on: Boolean, onChange: (Boolean) -> Unit, tag: String, leading: (@Composable () -> Unit)? = null,
) {
    val haptics = LocalHapticFeedback.current
    val flip = { to: Boolean -> haptics.performHapticFeedback(if (to) HapticFeedbackType.ToggleOn else HapticFeedbackType.ToggleOff); onChange(to) }
    // The clickable row rather than the toggleable one: a toggled row draws as selected, which reads as chosen rather than on.
    SegmentedListItem(
        onClick = { flip(!on) },
        shapes = ListItemDefaults.segmentedShapes(index, count),
        colors = rowColours(),
        modifier = Modifier.testTag(tag),
        leadingContent = leading,
        supportingContent = detail?.let { { Text(it) } },
        trailingContent = { Switch(checked = on, onCheckedChange = { flip(it) }) },
        verticalAlignment = Alignment.CenterVertically,
    ) { Text(title) }
}

/**
 * Light, dark or as the phone is: three pills of one width, one choice at a time. Not Material's connected group: its chosen button turns round while
 * the others keep square inner corners, and Automatic comes out wider. Words only: with an icon each, Automatic doesn't fit a third of a phone's width.
 */
@Composable
private fun ThemeChoice(theme: InboxStore.Theme, onChoose: (InboxStore.Theme) -> Unit) {
    val haptics = LocalHapticFeedback.current
    val pill = androidx.compose.material3.ToggleButtonShapes(CircleShape, CircleShape, CircleShape)
    Row(Modifier.fillMaxWidth().selectableGroup(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        InboxStore.Theme.entries.forEach { choice ->
            val words = when (choice) {
                InboxStore.Theme.System -> "Automatic"
                InboxStore.Theme.Light -> "Light"
                InboxStore.Theme.Dark -> "Dark"
            }
            ToggleButton(
                checked = theme == choice,
                // Unchosen ones filled as the rows are, so each shows on the deeper ground.
                colors = ToggleButtonDefaults.colors(containerColor = MaterialTheme.colorScheme.surfaceBright),
                onCheckedChange = { if (theme != choice) { haptics.performHapticFeedback(HapticFeedbackType.SegmentTick); onChoose(choice) } },
                shapes = pill,
                contentPadding = PaddingValues(horizontal = 12.dp),
                modifier = Modifier.weight(1f).semantics { role = Role.RadioButton }.testTag("settings.theme.${choice.name}"),
            ) {
                Text(words, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }
    }
}

/**
 * The diary's two files, filtered (PhoneDiary.export), handed to the app the person picks with a read grant for that one file. Written off the main thread
 * into the cache's diagnostics folder, the only one of it the file provider offers for this.
 */
private suspend fun shareDiary(context: android.content.Context) {
    val file = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { runCatching { com.natvlabs.messagelink.push.PhoneDiary.export(context) }.getOrNull() } ?: return
    val uri = androidx.core.content.FileProvider.getUriForFile(context, context.packageName + ".files", file)
    val send = android.content.Intent(android.content.Intent.ACTION_SEND)
        .setType("text/plain")
        .putExtra(android.content.Intent.EXTRA_STREAM, uri)
        .putExtra(android.content.Intent.EXTRA_SUBJECT, "Message Link diagnostic log")
        .addFlags(android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION)
    // The grant passes through the chooser by the clip.
    send.clipData = android.content.ClipData.newRawUri("", uri)
    runCatching { context.startActivity(android.content.Intent.createChooser(send, "Share diagnostic log")) }
}

/** The day before which a call record counts as old (InboxStore.OLD_CALLS), as "Oct 19". */
private fun oldCallsBefore(): String =
    java.time.LocalDate.now().minusDays(7).format(java.time.format.DateTimeFormatter.ofPattern("MMM d", java.util.Locale.getDefault()))
