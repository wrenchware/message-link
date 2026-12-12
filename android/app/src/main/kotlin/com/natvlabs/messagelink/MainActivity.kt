package com.natvlabs.messagelink

import android.app.ComponentCaller
import android.content.ContentResolver
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.provider.MediaStore
import android.view.View
import android.view.ViewTreeObserver
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.viewModels
import androidx.annotation.RequiresApi
import androidx.core.content.IntentCompat
import androidx.core.content.pm.ShortcutManagerCompat
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.viewModelScope
import com.natvlabs.messagelink.push.Notifications
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    // The same store the screens take with viewModel(): it holds the connection to the server.
    private val store: InboxStore by viewModels()

    override fun onCreate(savedInstanceState: Bundle?) {
        android.util.Log.i("MessageLink", com.natvlabs.messagelink.protocol.Opening.line("activity"))
        // Tailscale first, beside everything else the app does as it opens: the connection waits on it (about a second for its control server),
        // and the store that asks for it first opens the token with the keystore.
        if (com.natvlabs.messagelink.live.ServerStore(this).reachedByTailnet()) com.natvlabs.messagelink.tailnet.PhoneTailnet.startSoon(this)
        // Android 15 and later draw every app edge to edge; the screens pad for the bars themselves.
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)
        // The store now rather than when the screen starts: it reads the kept list and opens the connection while Compose sets up the first frame.
        store.appVersion
        setContent { MessageLinkApp() }
        holdSplash()
        if (savedInstanceState == null) {
            val caller = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.VANILLA_ICE_CREAM) initialCaller else null
            shared(intent) { caller?.reads(it) ?: false }
        }
    }

    // A share from another app while Message Link is open comes here (singleTask).
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        // The app that sent this intent, not the one that first started the activity. Android hands it out only while onNewIntent runs; taken now, it
        // still answers after onNewIntent returns, when ShareIntake asks on another thread.
        val caller = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.VANILLA_ICE_CREAM) currentCaller else null
        shared(intent) { caller?.reads(it) ?: false }
    }

    // Whether the app that shared [uri] could read it itself, as Android worked out when the share arrived (SharedFileFacts.senderReads). A uri the
    // intent never carried is a no. One binder call each.
    @RequiresApi(Build.VERSION_CODES.VANILLA_ICE_CREAM)
    private fun ComponentCaller.reads(uri: Uri): Boolean =
        runCatching { checkContentUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) == PackageManager.PERMISSION_GRANTED }.getOrDefault(false)

    // Whether [uri] is a MediaStore row this app made (SharedFileFacts.savedHere). Pending and trashed rows count, as their owner still opens them. A
    // row this app can't see is another app's that it could open only through a grant; a lookup that fails counts as this app's, so the file is taken
    // only if the sender could read it. One query each.
    private fun savedHere(resolver: ContentResolver, uri: Uri): Boolean = runCatching {
        val all = Bundle().apply {
            putInt(MediaStore.QUERY_ARG_MATCH_PENDING, MediaStore.MATCH_INCLUDE)
            putInt(MediaStore.QUERY_ARG_MATCH_TRASHED, MediaStore.MATCH_INCLUDE)
        }
        resolver.query(uri, arrayOf(MediaStore.MediaColumns.OWNER_PACKAGE_NAME), all, null)?.use { row ->
            row.moveToFirst() && row.getString(0) == packageName
        } ?: true
    }.getOrDefault(true)

    // What another app shared: its words and its files, read now while this activity holds the right to read them. [senderReads] says whether the app
    // that sent it could read a file it shared that ShareIntake asks about, from Android 15; it and the MediaStore lookup run off the main thread.
    private fun shared(intent: Intent?, senderReads: (Uri) -> Boolean) {
        intent ?: return
        // Reopened from Recents, Android hands back the intent that first started the task: a share or a notification already acted on.
        if (intent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0) return
        // The server status notice (ServerWatch): the page of the services' own notification settings. Its token too, as for a conversation.
        if (intent.action == com.natvlabs.messagelink.push.ServerWatch.ACTION_SERVICES) {
            if (intent.getStringExtra(Notifications.EXTRA_TOKEN) == Notifications.openToken(this)) store.servicesPageRequest = true
            return
        }
        // A tapped notification or conversation shortcut: the conversation it is about. Only the app's own carry the token, so another app cannot open
        // (and so mark read) a conversation by asking.
        if (intent.action == Notifications.ACTION_OPEN) {
            if (intent.getStringExtra(Notifications.EXTRA_TOKEN) != Notifications.openToken(this)) return
            intent.getStringExtra(Notifications.EXTRA_CHAT)?.let { store.requestOpen(it) }
            return
        }
        // A server's join code opened from outside (a camera app's "open", a link sent to the phone): the join screen takes it. Only the website's
        // join page reaches here (the manifest's filter); the code rides in the fragment, which no web server sees.
        if (intent.action == Intent.ACTION_VIEW && intent.data?.scheme == "https") {
            intent.data?.let { store.takeJoinCode(it.toString(), via = "link") }
            return
        }
        // The dialer's Message, or an sms: link: texting a number. Only the first of several: a conversation with one person.
        if (intent.action == Intent.ACTION_SENDTO || intent.action == Intent.ACTION_VIEW) {
            val uri = intent.data?.takeIf { it.scheme in TEXTING } ?: return
            val (recipients, query) = uri.schemeSpecificPart.orEmpty().split('?', limit = 2).let { it[0] to it.getOrNull(1) }
            // No number: Settings' own offer, picked in Android's Open with (TextingLinks.offer). Nothing opens, and the form is not learned from it.
            val number = recipients.split(',', ';').map { it.trim() }.firstOrNull { it.isNotEmpty() } ?: return
            com.natvlabs.messagelink.ui.settings.TextingLinks.learn(this, intent)
            val body = query?.split('&')?.firstOrNull { it.startsWith("body=") }?.let { Uri.decode(it.removePrefix("body=")) }
                ?: intent.getStringExtra("sms_body") ?: intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
            store.receiveTexting(number, body.orEmpty())
            return
        }
        if (intent.action != Intent.ACTION_SEND && intent.action != Intent.ACTION_SEND_MULTIPLE) return
        val text = listOfNotNull(intent.getStringExtra(Intent.EXTRA_SUBJECT), intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString())
            .filter { it.isNotBlank() }.distinct().joinToString("\n")
        // IntentCompat: the typed getters arrived in Android 13, and this app runs from 12. Below 14 it doesn't check the list's items, so they stay
        // untyped until ShareIntake.kept sorts out the Uris.
        val offered: List<*> = if (intent.action == Intent.ACTION_SEND_MULTIPLE) IntentCompat.getParcelableArrayListExtra(intent, Intent.EXTRA_STREAM, Uri::class.java).orEmpty()
            else listOfNotNull(IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java))
        // One of this app's conversations picked in the share sheet (Notifications.publishShareTargets). Only an id among the app's own shortcuts: another
        // app naming a conversation would open it, and so mark it read.
        val to = intent.getStringExtra(ShortcutManagerCompat.EXTRA_SHORTCUT_ID)?.takeIf { id ->
            runCatching { ShortcutManagerCompat.getShortcuts(this, ShortcutManagerCompat.FLAG_MATCH_DYNAMIC or ShortcutManagerCompat.FLAG_MATCH_CACHED).any { it.id == id } }
                .getOrDefault(false)
        }
        val own = "$packageName.files"
        val sdk = Build.VERSION.SDK_INT
        // A composer takes the first MAX_PICKED files, and one more tells it there were more (readPicked): files past those aren't looked at.
        val enough = com.natvlabs.messagelink.ui.conversation.MAX_PICKED + 1
        val resolver = contentResolver
        val facts = { uri: Uri ->
            object : SharedFileFacts {
                override fun senderReads() = senderReads(uri)
                override fun savedHere() = savedHere(resolver, uri)
            }
        }
        // Shares are handed on in the order they came, each after the one before. A share whose files ShareIntake asks Android about is sorted on
        // another thread, as each asking is a call into Android and hundreds of them held the first frame for a second (#8); any other is sorted at
        // once (the store's scope runs on the main thread immediately). The store's scope, so a share still being sorted outlives the activity.
        val before = intake
        intake = store.viewModelScope.launch {
            before?.join()
            val uris = if (!ShareIntake.asksAbout(offered, own, sdk)) ShareIntake.kept(offered, own, sdk, enough, facts)
                else kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { ShareIntake.kept(offered, own, sdk, enough, facts) }
            // Counts only, for logcat: fewer kept than offered means ShareIntake refused some, or stopped at enough.
            if (offered.isNotEmpty()) android.util.Log.i("MessageLink", "share files offered=${offered.size} kept=${uris.size}")
            store.receiveShare(text, uris, to)
        }
    }

    /** The share being sorted, if any: the next one waits for it (shared). */
    private var intake: kotlinx.coroutines.Job? = null

    /**
     * Keeps Android's own splash up until the list this phone kept has been read, so the app opens on its conversations rather than on "Getting your
     * conversations…" a moment before them. Never longer than [SPLASH_MS]: a slow read then shows the words after all.
     */
    private fun holdSplash() {
        val started = SystemClock.uptimeMillis()
        val content = findViewById<View>(android.R.id.content)
        content.viewTreeObserver.addOnPreDrawListener(object : ViewTreeObserver.OnPreDrawListener {
            var held = 0
            override fun onPreDraw(): Boolean {
                val waited = SystemClock.uptimeMillis() - started
                // A conversation asked for by a notification is waited for too, so the app opens on it rather than on the list, and Google Sans, so its
                // words do not move as the font arrives.
                val go = store.ready && !store.openFromOutside && com.natvlabs.messagelink.ui.theme.FontReady.ready || waited > SPLASH_MS
                if (!go) held++
                if (go) {
                    content.viewTreeObserver.removeOnPreDrawListener(this)
                    val line = com.natvlabs.messagelink.protocol.Opening.line("drawn", "waited_ms=$waited held_frames=$held ready=${store.ready}")
                    android.util.Log.i("MessageLink", line)
                    // The diary too, to set beside "font ready" and the rows' first lines; its file off the main thread.
                    lifecycleScope.launch(kotlinx.coroutines.Dispatchers.IO) { com.natvlabs.messagelink.push.PhoneDiary.write(line) }
                }
                return go
            }
        })
    }

    // The connection lives while the app is in front (InboxStore.setForeground), and conversations are marked read only then.
    override fun onStart() {
        super.onStart()
        com.natvlabs.messagelink.AppFront.inFront = true
        store.setForeground(true)
    }

    override fun onStop() {
        com.natvlabs.messagelink.AppFront.inFront = false
        store.setForeground(false)
        super.onStop()
        // The launcher entry put back to the one icon, which closes this task as it changes (AppIcon), so only once the app is out of sight: not while
        // something it opened in its own task (the photo picker, the camera, Android's notification settings) stands in front, to come back from.
        if (!isChangingConfigurations && !coveredByOwnLaunch()) AppIcon.settle(this)
        // The newest conversations into Android's share sheet, as the list now stands, read from the copy the phone keeps.
        if (!isChangingConfigurations) lifecycleScope.launch(kotlinx.coroutines.Dispatchers.IO) { Notifications.publishShareTargets(applicationContext) }
    }

    // Whether another app's screen sits on top of this task: one this app started, which hands back here.
    private fun coveredByOwnLaunch(): Boolean = runCatching {
        val top = getSystemService(android.app.ActivityManager::class.java).appTasks.firstOrNull { it.taskInfo?.taskId == taskId }?.taskInfo?.topActivity
        top != null && top.packageName != packageName
    }.getOrDefault(false)

    private companion object {
        const val SPLASH_MS = 1500L
        val TEXTING = setOf("sms", "smsto", "mms", "mmsto")
    }
}
