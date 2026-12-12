package com.natvlabs.messagelink.push

import android.Manifest
import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.app.Person
import androidx.core.app.RemoteInput
import androidx.core.content.LocusIdCompat
import androidx.core.content.pm.ShortcutInfoCompat
import androidx.core.content.pm.ShortcutManagerCompat
import com.natvlabs.messagelink.MainActivity
import com.natvlabs.messagelink.R
import com.natvlabs.messagelink.protocol.PushMessage

/**
 * Notifications as Android conversations (the client's design): one a conversation, its messages in Android's messaging style with
 * who wrote each, a long-lived shortcut so it sits among the phone's conversations, Reply from the notification (and so from a watch or Android Auto), and
 * Mark as read. Which notifications show and which go is ConversationNotifications'; this is its Android side.
 */
object Notifications {
    const val CHANNEL = "messages"
    const val EXTRA_CHAT = "chatId"
    const val EXTRA_MESSAGE = "messageId"
    /** The joined server's device id when the notification was posted: its Reply and Mark as read do nothing once the phone has joined another since. */
    const val EXTRA_DEVICE = "deviceId"
    const val REPLY_KEY = "reply"
    const val ACTION_OPEN = "com.natvlabs.messagelink.OPEN"
    const val EXTRA_TOKEN = "token"

    /** Android tells notifications apart by tag and number. The tag says which, so the number is the same for all. */
    private const val NOTIFICATION_ID = 1

    /**
     * Whether Android lets the app show notifications: the permission from Android 13 (below it the permission does not exist, and asking for it reads as
     * refused), and the person not having turned them, or the conversations' channel, off.
     */
    fun allowed(context: Context): Boolean = NotificationManagerCompat.from(context).areNotificationsEnabled() &&
        (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU || context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) &&
        context.getSystemService(NotificationManager::class.java).getNotificationChannel(CHANNEL)?.importance != NotificationManager.IMPORTANCE_NONE

    /** A secret of this installation's that the app's own notifications and shortcuts carry: an open without it came from another app. */
    fun openToken(context: Context): String {
        val file = java.io.File(context.noBackupFilesDir, "open-token")
        runCatching { file.readText() }.getOrNull()?.takeIf { it.length == 32 }?.let { return it }
        return com.natvlabs.messagelink.protocol.ProtocolSession.newOperationId().also { file.writeText(it) }
    }

    /** Everything shown for the server this phone has forgotten: its notifications, which hold message words, and its conversation shortcuts. */
    fun forgetAll(context: Context) {
        NotificationManagerCompat.from(context).cancelAll()
        runCatching { ShortcutManagerCompat.removeAllDynamicShortcuts(context) }
        runCatching { ShortcutManagerCompat.removeLongLivedShortcuts(context, ShortcutManagerCompat.getShortcuts(context, ShortcutManagerCompat.FLAG_MATCH_CACHED).map { it.id }) }
    }

    fun ensureChannel(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java)
        for (kind in Kind.entries) if (manager.getNotificationChannel(kind.channel) == null)
            manager.createNotificationChannel(NotificationChannel(kind.channel, kind.title, NotificationManager.IMPORTANCE_HIGH).apply { description = kind.description })
    }

    /**
     * The conversations' notifications over Android's shade. [merges]: the live inbox's when the screens hold one and are asking; otherwise the shared rows
     * the phone kept with its list. Pushes open on screen show nothing (LiveInbox.onScreen).
     */
    private fun conversations(context: Context, merges: Merges? = null) = ConversationNotifications(AndroidShade(context), merges ?: keptMerges(context),
        onScreen = { com.natvlabs.messagelink.live.Pushed.live?.onScreen(it) == true })

    /** [push]'s message added to its conversation's notification, or one started; not while it is open on screen. */
    internal fun posted(context: Context, push: PushMessage) = conversations(context, Merges.none).posted(push)

    /** [chatId], a conversation or a merge, was read: on the phone, opened, from the shade or the car, or on another device. */
    internal fun read(context: Context, chatId: String, merges: Merges? = null) = conversations(context, merges).read(chatId)

    /** The rows a catch-up brought: those read elsewhere take their notifications away (ConversationNotifications.rowsSeen). */
    internal fun rowsSeen(context: Context, rows: List<com.natvlabs.messagelink.protocol.ChatSummary>): Int {
        val inbox = com.natvlabs.messagelink.live.OfflineInbox.read(context)
        return conversations(context, inbox?.merges ?: Merges.none).rowsSeen(rows, inbox?.byId.orEmpty())
    }

    // The merges the phone kept with its list; none when it would not open.
    private fun keptMerges(context: Context): Merges = com.natvlabs.messagelink.live.OfflineInbox.read(context)?.merges ?: Merges.none

    private class AndroidShade(private val context: Context) : Shade {
        override fun showing(): Map<String, Long> = runCatching { context.getSystemService(NotificationManager::class.java).activeNotifications }.getOrNull().orEmpty()
            .filter { it.id == NOTIFICATION_ID && it.tag != null }
            .mapNotNull { posted ->
                NotificationCompat.MessagingStyle.extractMessagingStyleFromNotification(posted.notification)?.messages?.maxOfOrNull { it.timestamp }?.let { posted.tag to it }
            }.toMap()

        override fun cancel(tag: String) = NotificationManagerCompat.from(context).cancel(tag, NOTIFICATION_ID)

        // A category the person turned off in Android's settings shows nothing.
        override fun allows(kind: Kind): Boolean {
            if (!allowed(context)) return false
            ensureChannel(context)
            return context.getSystemService(NotificationManager::class.java).getNotificationChannel(kind.channel)?.importance != NotificationManager.IMPORTANCE_NONE
        }

        override fun post(push: PushMessage, kind: Kind) = show(context, push, kind)
    }

    // Adds [push]'s message to its conversation's notification of [kind], or starts one.
    private fun show(context: Context, push: PushMessage, kind: Kind) {
        val chatId = push.chatId
        val title = push.title ?: push.sender ?: "Message Link"
        val name = push.sender ?: title
        // The face the list last drew for the person writing, when the phone kept one; otherwise their initial. A one-to-one conversation wears
        // its person's face as its shortcut too; a group its own picture, or its members' faces as the list draws them.
        val inbox = com.natvlabs.messagelink.live.OfflineInbox.read(context)
        val kept = inbox?.chat(chatId)
        val own = kept?.let { senderFace(context, it, name, push.group, inbox) }
        // A merged conversation's row wears one member's face, and only that one is kept: a push to another member finds none of its own.
        val merged = if (own == null && !push.group && inbox != null) mergeFace(context, inbox, chatId) else null
        val face = own ?: merged
        // Hermes has no picture of its own: its app icon, as the list draws it (Avatar.kt).
        val shown = face ?: if (com.natvlabs.messagelink.live.isHermes(chatId)) hermesPicture(context) else null
        // A name given on any device (NameRows) in place of the service's, as the list shows it: the conversation's, and in a group the person's. The
        // faces above were found by the service's names, which the pushed ones are.
        val named = kept?.let { inbox.givenName(it) }
        val shownTitle = named ?: title
        val shownName = if (!push.group) named ?: name
            // Only when one member goes by the pushed name: with two, the push doesn't say which wrote, and the service's name is the true one.
            else kept?.participants?.filter { it.isSelf != true && it.displayName == name }?.singleOrNull()
                ?.let { inbox.givenName(kept, it.id) } ?: name
        val sender = Person.Builder().setName(shownName).setKey(chatId + "\n" + name).setIcon(shown?.let(::faceIcon) ?: initialIcon(shownName, chatId + "\n" + name)).build()
        val icon = if (push.group) kept?.let { groupIcon(context, it, inbox) } else shown?.let(::faceIcon)
        // Fixed words for the diary: whether the faces kept on the phone were found (the conversation's own, or its merge's), and where not, the first
        // thing missing.
        PhoneDiary.write("push face=${if (own != null) "kept" else if (merged != null) "merge" else "initial"} icon=${if (icon != null) "kept" else "initial"} " +
            "group=${push.group} why=${if (face != null && icon != null) "none" else keptWhy(context, kept, name, push.group)}")
        val shortcut = shortcutFor(context, chatId, shownTitle, sender, push.group, icon)
        val style = previous(context, chatId, kind) ?: NotificationCompat.MessagingStyle(Person.Builder().setName("You").build())
        if (push.group) style.setConversationTitle(shownTitle).setGroupConversation(true)
        // A reply Hermes wrote comes as its Markdown: read without the marks, as the list's preview line reads it.
        val words = push.text?.takeIf { it.isNotBlank() }?.let {
            if (push.kind == "message" && com.natvlabs.messagelink.live.isHermes(chatId))
                com.natvlabs.messagelink.ui.conversation.HermesMarkdown.plainText(it).ifBlank { it } else it
        }
        style.addMessage(words ?: kind.fallback, (push.at?.toEpochMilli() ?: System.currentTimeMillis()), sender)
        // In the car the person is not at the PC whatever it last said: Android Auto announces only a notification that alerts.
        post(context, chatId, style, shortcut, push.messageId, alert = true, silent = push.quiet == true && !inCar(context), kind = kind)
    }

    /**
     * Whether the phone is driving Android Auto now, asked of the provider Android Auto keeps for it (what androidx.car.app's CarConnection reads, without
     * the library): its state is 0 when no car is connected, 1 in a car running Android itself, 2 projected from this phone. Anything unreadable is no car.
     * NotificationActions asks it too, for the diary. Off the main thread only: it asks another app's provider, which may have to start.
     */
    internal fun inCar(context: Context): Boolean = runCatching {
        context.contentResolver.query(android.net.Uri.parse("content://androidx.car.app.connection"), arrayOf("CarConnectionState"), null, null, null)?.use { row ->
            row.moveToFirst() && row.getInt(0) != 0
        } ?: false
    }.getOrDefault(false)

    /**
     * Adds this phone's own reply (or what became of it) to the conversation's notification, quietly. With [replacing], a line of the phone's own that says
     * exactly that ("Sending…") is taken out first, so the outcome stands in its place.
     */
    fun note(context: Context, chatId: String, text: String, replacing: String? = null) {
        // Whichever of the conversation's notifications was replied from: otherwise a missed call's keeps its spinner for
        // good, and a failure there is never said.
        val kind = Kind.entries.firstOrNull { previous(context, chatId, it) != null } ?: return
        val style = previous(context, chatId, kind) ?: return
        if (replacing != null) (style.messages as? MutableList)?.let { lines ->
            val at = lines.indexOfLast { it.person == null && it.text?.toString() == replacing }
            if (at >= 0) lines.removeAt(at)
        }
        style.addMessage(text, System.currentTimeMillis(), null as Person?)
        post(context, chatId, style, chatId, null, alert = false, kind = kind)
    }

    /** Remind me later's reminder: the conversation's name, opening it when tapped. Not a message, so no Reply: nothing arrived. */
    fun remind(context: Context, chatId: String, title: String) =
        plain(context, chatId, title, "You asked to be reminded about this conversation.", ConversationNotifications.REMINDER_TAG, silent = false)

    /**
     * A scheduled message the server held as not sent, at its time: otherwise it waits in its conversation, and nobody
     * knows until the moment has gone. The push names only the conversation, and its name is the one the list last kept.
     * Not a message that arrived, so no Reply.
     */
    fun scheduledHeld(context: Context, chatId: String, quiet: Boolean) {
        val title = com.natvlabs.messagelink.live.OfflineInbox.read(context)?.chat(chatId)?.title?.takeIf { it.isNotBlank() } ?: "Message Link"
        plain(context, chatId, title, "Your scheduled message wasn't sent. Open it to send or drop it.", ConversationNotifications.SCHEDULED_TAG, silent = quiet)
    }

    @SuppressLint("MissingPermission") // allowed() checks it, with the version Android asks it from.
    private fun plain(context: Context, chatId: String, title: String, words: String, kind: String, silent: Boolean) {
        if (!allowed(context)) return
        ensureChannel(context)
        val tag = NotificationIdentity.tag(kind, chatId)
        val notification = NotificationCompat.Builder(context, CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(title)
            .setContentText(words)
            .setCategory(NotificationCompat.CATEGORY_REMINDER)
            .setContentIntent(openIntent(context, chatId, tag))
            .setAutoCancel(true)
            .setSilent(silent)
            .build()
        NotificationManagerCompat.from(context).notify(tag, NOTIFICATION_ID, notification)
    }

    @SuppressLint("MissingPermission") // allowed() checks it, with the version Android asks it from.
    // [silent]: in the shade as ever, without a sound or a heads-up (the person is at a PC that shows it).
    private fun post(context: Context, chatId: String, style: NotificationCompat.MessagingStyle, shortcut: String, messageId: String?, alert: Boolean, silent: Boolean = false,
        kind: Kind = Kind.Message) {
        if (!allowed(context)) return
        val tag = NotificationIdentity.tag(kind.tag, chatId)
        val open = openIntent(context, chatId, tag)
        val device = runCatching { com.natvlabs.messagelink.live.ServerStore(context).read()?.deviceId }.getOrNull()
        // Reply needs a mutable intent: the words typed are added to it. Whoever sends it can add extras too, so the receiver believes the conversation and
        // device only as far as the identifier, which a fill-in can't change, agrees (NotificationIdentity.action).
        val action = NotificationIdentity.action(tag, device)
        val reply = PendingIntent.getBroadcast(context, 0,
            Intent(context, NotificationActions::class.java).setAction(NotificationActions.REPLY).setIdentifier(action).putExtra(EXTRA_CHAT, chatId).putExtra(EXTRA_DEVICE, device),
            PendingIntent.FLAG_MUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val read = PendingIntent.getBroadcast(context, 0,
            Intent(context, NotificationActions::class.java).setAction(NotificationActions.READ).setIdentifier(action).putExtra(EXTRA_CHAT, chatId).putExtra(EXTRA_MESSAGE, messageId)
                .putExtra(EXTRA_DEVICE, device),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val notification = NotificationCompat.Builder(context, kind.channel)
            .setSmallIcon(R.drawable.ic_notification)
            .setStyle(style)
            .setShortcutId(shortcut)
            .setLocusId(LocusIdCompat(shortcut))
            .setCategory(if (kind == Kind.Missed) NotificationCompat.CATEGORY_MISSED_CALL else NotificationCompat.CATEGORY_MESSAGE)
            .setContentIntent(open)
            .setAutoCancel(true)
            .setOnlyAlertOnce(!alert)
            .setSilent(silent)
            .addAction(NotificationCompat.Action.Builder(R.drawable.ic_notification, "Reply", reply)
                .addRemoteInput(RemoteInput.Builder(REPLY_KEY).setLabel("Reply").build())
                .setSemanticAction(NotificationCompat.Action.SEMANTIC_ACTION_REPLY).setShowsUserInterface(false).setAllowGeneratedReplies(true).build())
            .apply {
                if (messageId != null) addAction(NotificationCompat.Action.Builder(R.drawable.ic_notification, "Mark as read", read)
                    // Never from the lock screen: it tells the service, and the person on the other end may see it read.
                    .setSemanticAction(NotificationCompat.Action.SEMANTIC_ACTION_MARK_AS_READ).setShowsUserInterface(false).setAuthenticationRequired(true).build())
            }
            .build()
        NotificationManagerCompat.from(context).notify(tag, NOTIFICATION_ID, notification)
    }

    // The identifier is what keeps it apart from another conversation's: Android treats intents differing only in their extras as one, and hands the newest extras to both.
    private fun openIntent(context: Context, chatId: String, tag: String): PendingIntent = PendingIntent.getActivity(context, 0,
        Intent(context, MainActivity::class.java).setAction(ACTION_OPEN).setIdentifier(tag).putExtra(EXTRA_CHAT, chatId).putExtra(EXTRA_TOKEN, openToken(context)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP),
        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)

    // The conversation's notification of [kind] as it stands, to add to rather than replace.
    private fun previous(context: Context, chatId: String, kind: Kind): NotificationCompat.MessagingStyle? =
        context.getSystemService(NotificationManager::class.java).activeNotifications.firstOrNull { it.id == NOTIFICATION_ID && it.tag == NotificationIdentity.tag(kind.tag, chatId) }
            ?.let { NotificationCompat.MessagingStyle.extractMessagingStyleFromNotification(it.notification) }

    // A long-lived shortcut for the conversation, which Android asks of a notification it shows among conversations, and a share target ([rank] 0 first).
    private fun shortcutFor(context: Context, chatId: String, title: String, person: Person, group: Boolean, icon: androidx.core.graphics.drawable.IconCompat?,
        rank: Int? = null): String {
        val intent = Intent(context, MainActivity::class.java).setAction(ACTION_OPEN).putExtra(EXTRA_CHAT, chatId).putExtra(EXTRA_TOKEN, openToken(context))
        val shortcut = ShortcutInfoCompat.Builder(context, chatId)
            .setShortLabel(title).setLongLived(true).setIntent(intent).setLocusId(LocusIdCompat(chatId))
            .setIcon(icon ?: initialIcon(title, chatId))
            // Never a share target for a Hermes thread: nothing from another app or conversation is handed to Hermes.
            .apply { if (!com.natvlabs.messagelink.live.isHermes(chatId)) setCategories(setOf(SHARE_CATEGORY)) }
            .apply { if (!group) setPerson(person) }
            .apply { rank?.let(::setRank) }
            .build()
        runCatching { ShortcutManagerCompat.pushDynamicShortcut(context, shortcut) }
        return chatId
    }

    /** What res/xml/share_targets.xml names: a shortcut in it is offered in Android's share sheet, beside the people other apps offer. */
    private const val SHARE_CATEGORY = "com.natvlabs.messagelink.SHARE_TARGET"
    private const val SHARE_TARGETS = 8

    /**
     * The newest conversations the phone keeps (InboxCache's head) as shortcuts Android's share sheet offers in its top row of people, so a share goes
     * straight to one (MainActivity.shared). Without them the app sits among the sheet's apps, behind Samsung's More. Nothing is
     * fetched; a phone not joined to a server publishes nothing.
     */
    fun publishShareTargets(context: Context) = runCatching {
        val saved = com.natvlabs.messagelink.live.ServerStore(context).read() ?: return@runCatching
        val inbox = com.natvlabs.messagelink.live.OfflineInbox.of(com.natvlabs.messagelink.live.InboxCache(context, saved))
        val chats = inbox?.chats.orEmpty()
            .filter { it.mergedIntoChatId == null && !it.isArchived && !it.isReadOnly && it.title.isNotBlank() && !com.natvlabs.messagelink.live.isHermes(it.id) }
            .take(SHARE_TARGETS)
        chats.forEachIndexed { rank, chat ->
            val face = keptFaceOf(context, chat, inbox)
            // A name given on any device (NameRows), as the list shows it.
            val title = inbox?.givenName(chat) ?: chat.title
            val person = Person.Builder().setName(title).setKey(chat.id).setIcon(face?.let(::faceIcon) ?: initialIcon(title, chat.id)).build()
            val icon = if (chat.isGroup) groupIcon(context, chat, inbox) else face?.let(::faceIcon)
            shortcutFor(context, chat.id, title, person, chat.isGroup, icon, rank)
        }
        PhoneDiary.write("share targets published=${chats.size}")
    }
}

/**
 * Which conversation a notification and its Reply, Mark as read and open belong to. Not the id's 32-bit hash, which two
 * ids can share ("messenger:sample-Aa" and "messenger:sample-BB" do): the second conversation's push would
 * replace the first's notification and its Reply, so a reply could reach the wrong person. One-way, as Android writes tags
 * and intent identifiers into its own logs and bug reports.
 */
internal object NotificationIdentity {
    fun tag(kind: String?, chatId: String): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256").digest(chatId.toByteArray(Charsets.UTF_8))
        return (kind ?: "message") + ":" + digest.take(16).joinToString("") { "%02x".format(it) }
    }

    // The kinds whose notifications carry Reply and Mark as read (Notifications.Kind's tags).
    private val ACTION_KINDS = listOf(null, "missed", "voicemail")

    /**
     * The identifier of a notification's Reply and Mark as read: its tag and, one-way, the device it was posted for. Reply's intent is mutable, and a
     * fill-in from whoever sends it can replace any extra but not an identifier already set, so the extras are believed only as far
     * as this agrees with them.
     */
    fun action(tag: String, device: String?): String {
        val mark = device?.let { d ->
            java.security.MessageDigest.getInstance("SHA-256").digest(d.toByteArray(Charsets.UTF_8)).take(8).joinToString("") { "%02x".format(it) }
        } ?: "none"
        return "$tag/$mark"
    }

    /** Whether an action's [identifier] was made for the [chatId] and [device] its extras name. */
    fun matches(identifier: String?, chatId: String?, device: String?): Boolean {
        if (identifier == null || chatId == null) return false
        return ACTION_KINDS.any { kind -> identifier == action(tag(kind, chatId), device) }
    }
}

/**
 * The face the merge holding [chatId] wears in the list, when one of its members' faces was kept: the list draws the first member's person with a
 * picture (LiveInbox.drawMerge), so the rest are tried after it. Null when [chatId] is in no merge.
 */
private fun mergeFace(context: Context, inbox: com.natvlabs.messagelink.live.OfflineInbox, chatId: String): android.graphics.Bitmap? = runCatching {
    val merge = inbox.mergeOf(chatId) ?: return null
    chosenPhoto(inbox, com.natvlabs.messagelink.live.AvatarRows.conversationId(merge.id))?.let { return it }
    // Each member as the list holds it: the merge row's own copies of its members carry no pictures.
    merge.members
        .flatMap { com.natvlabs.messagelink.live.peopleOf(it) }.firstNotNullOfOrNull { keptBitmap(context, it.face) }
}.getOrNull()

/** The face the list last drew for [chat]'s person called [name] (in a one-to-one, its one person), read from the faces kept on the phone (FaceCache). */
// A photo chosen for the conversation (one-to-one) or for the person writing (group) comes first, as the PC's NotificationPhotoSource has it.
private fun senderFace(context: Context, chat: com.natvlabs.messagelink.protocol.ChatSummary, name: String, group: Boolean,
    inbox: com.natvlabs.messagelink.live.OfflineInbox?): android.graphics.Bitmap? = runCatching {
    if (!group) chosenPhoto(inbox, com.natvlabs.messagelink.live.AvatarRows.idOf(chat))?.let { return it }
    val people = com.natvlabs.messagelink.live.peopleOf(chat)
    val person = people.firstOrNull { it.name == name } ?: people.singleOrNull()?.takeIf { !group } ?: return null
    if (group) chosenPhoto(inbox, com.natvlabs.messagelink.live.AvatarRows.personId(chat.network, person.id))?.let { return it }
    keptBitmap(context, person.face)
}.getOrNull()

/** The photo chosen for [id] on any device (AvatarRows), from the shared rows the phone keeps with its list; null when none was. */
private fun chosenPhoto(inbox: com.natvlabs.messagelink.live.OfflineInbox?, id: String): android.graphics.Bitmap? = runCatching {
    inbox?.photo(id)?.let(::decodeFace)
}.getOrNull()

// The bytes kept for [face], decoded; null for none kept.
private fun keptBitmap(context: Context, face: com.natvlabs.messagelink.model.Face?): android.graphics.Bitmap? =
    face?.let { com.natvlabs.messagelink.live.FaceCache(context).read(it.keepAs)?.second }?.let(::decodeFace)

/**
 * Why a push found no kept face for its sender (or a group its icon), in fixed words for the diary: the server would not open (the keystore), the kept list
 * would not, the conversation is not among its newest rows, the sender is not found in it or has no picture, or the picture was never kept or has gone
 * (with how many faces the phone keeps at all).
 */
private fun keptWhy(context: Context, chat: com.natvlabs.messagelink.protocol.ChatSummary?, name: String, group: Boolean): String = runCatching {
    if (chat == null) {
        val saved = when (val join = com.natvlabs.messagelink.live.ServerStore(context).open()) {
            is com.natvlabs.messagelink.live.SavedJoin.Joined -> join.server
            is com.natvlabs.messagelink.live.SavedJoin.Unopened -> return "server_unopened"
            com.natvlabs.messagelink.live.SavedJoin.None -> return "not_joined"
        }
        return if (com.natvlabs.messagelink.live.OfflineInbox.of(com.natvlabs.messagelink.live.InboxCache(context, saved)) == null) "head_unopened" else "not_in_head"
    }
    val people = com.natvlabs.messagelink.live.peopleOf(chat)
    val sender = people.firstOrNull { it.name == name } ?: people.singleOrNull()?.takeIf { !group }
    if (sender == null) "no_sender" else if (sender.face == null) "no_picture"
    else "not_kept faces_kept=${com.natvlabs.messagelink.live.FaceCache(context).count()}"
}.getOrDefault("failed")

/**
 * [chat]'s face as the list last drew it, from the faces the phone keeps; the car's list (car/CarMessaging.kt) wears it. A group's is its own picture or
 * its members' faces and initials ([groupBitmap]); a person's is null when no face of theirs was kept.
 */
internal fun keptFaceOf(context: Context, chat: com.natvlabs.messagelink.protocol.ChatSummary, inbox: com.natvlabs.messagelink.live.OfflineInbox? = null): android.graphics.Bitmap? = runCatching {
    groupFaces(context, chat, inbox)?.let { (own, members) -> return own ?: groupBitmap(members) }
    chosenPhoto(inbox, com.natvlabs.messagelink.live.AvatarRows.idOf(chat))
        ?: keptBitmap(context, com.natvlabs.messagelink.live.peopleOf(chat).firstOrNull()?.face)
}.getOrNull()

/** A group's conversation icon: its own picture, or its members' faces as the list draws them, fitted inside the circle Android shows of the icon. Not an
 * adaptive icon, whose clear background Android fills with black. */
private fun groupIcon(context: Context, chat: com.natvlabs.messagelink.protocol.ChatSummary, inbox: com.natvlabs.messagelink.live.OfflineInbox?): androidx.core.graphics.drawable.IconCompat? = runCatching {
    val (own, members) = groupFaces(context, chat, inbox) ?: return null
    own?.let(::faceIcon) ?: androidx.core.graphics.drawable.IconCompat.createWithBitmap(groupBitmap(members))
}.getOrNull()

/**
 * A group's own picture as kept, or else its members as [GroupFaces] picks them, each with their kept face or null for their initial; null for a
 * conversation that is not a group. A group none of whose faces were kept still shows its members' initials, as the list does.
 */
private fun groupFaces(context: Context, chat: com.natvlabs.messagelink.protocol.ChatSummary, inbox: com.natvlabs.messagelink.live.OfflineInbox?):
    Pair<android.graphics.Bitmap?, List<Pair<com.natvlabs.messagelink.model.Person, android.graphics.Bitmap?>>>? {
    val people = com.natvlabs.messagelink.ui.common.GroupFaces.shown(com.natvlabs.messagelink.live.peopleOf(chat))
    if (!chat.isGroup || people.size < 2) return null
    // A photo chosen for the group on any device, as the list draws it.
    chosenPhoto(inbox, com.natvlabs.messagelink.live.AvatarRows.idOf(chat))?.let { return it to emptyList() }
    keptBitmap(context, com.natvlabs.messagelink.live.groupPictureOf(chat))?.let { return it to emptyList() }
    val members = people.map { it to keptBitmap(context, it.face) }
    return null to members
}

/**
 * [members] drawn as the list draws a group ([GroupFaces]) on a clear square [side] across, the whole of it inside the circle that
 * square holds: a conversation's icon is shown round, and the car crops its icons round. The face that overlaps another is cut clear around its edge.
 */
private fun groupBitmap(members: List<Pair<com.natvlabs.messagelink.model.Person, android.graphics.Bitmap?>>, side: Int = 192): android.graphics.Bitmap {
    val bitmap = android.graphics.Bitmap.createBitmap(side, side, android.graphics.Bitmap.Config.ARGB_8888)
    val canvas = android.graphics.Canvas(bitmap)
    // Scaled so the farthest face stays within the circle.
    val span = side * minOf(1f, 0.5f / com.natvlabs.messagelink.ui.common.GroupFaces.reach(members.size))
    val origin = (side - span) / 2
    val clear = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG).apply { xfermode = android.graphics.PorterDuffXfermode(android.graphics.PorterDuff.Mode.CLEAR) }
    com.natvlabs.messagelink.ui.common.GroupFaces.spots(members.size).zip(members).forEachIndexed { index, (spot, member) ->
        val (person, face) = member
        val radius = span * spot.diameter / 2
        val x = origin + span * spot.x
        val y = origin + span * spot.y
        if (members.size == 2 && index == 1) canvas.drawCircle(x, y, radius + span * 1.5f / 42f, clear)
        val bounds = android.graphics.RectF(x - radius, y - radius, x + radius, y + radius)
        val drawn = face?.let(::roundFace) ?: initialBitmap(person.name, person.id)
        canvas.drawBitmap(drawn, null, bounds, android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG or android.graphics.Paint.FILTER_BITMAP_FLAG))
    }
    return bitmap
}

// [face] cropped square from its middle and to a circle.
private fun roundFace(face: android.graphics.Bitmap): android.graphics.Bitmap {
    val side = minOf(face.width, face.height)
    val round = android.graphics.Bitmap.createBitmap(side, side, android.graphics.Bitmap.Config.ARGB_8888)
    val canvas = android.graphics.Canvas(round)
    val paint = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG or android.graphics.Paint.FILTER_BITMAP_FLAG)
    canvas.drawCircle(side / 2f, side / 2f, side / 2f, paint)
    paint.xfermode = android.graphics.PorterDuffXfermode(android.graphics.PorterDuff.Mode.SRC_IN)
    canvas.drawBitmap(face, android.graphics.Rect((face.width - side) / 2, (face.height - side) / 2, (face.width + side) / 2, (face.height + side) / 2),
        android.graphics.Rect(0, 0, side, side), paint)
    return round
}

// Decoded at about the size Android draws a conversation's icon, not the picture's own.
private fun decodeFace(bytes: ByteArray): android.graphics.Bitmap? {
    val bounds = android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds = true }
    android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
    if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
    var sample = 1
    while (minOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= FACE_SIZE) sample *= 2
    return android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size, android.graphics.BitmapFactory.Options().apply { inSampleSize = sample })
}

private const val FACE_SIZE = 144
// An adaptive icon's whole layer, of which the phone shows the inner 72 of 108.
private const val ADAPTIVE_SIDE = FACE_SIZE * 108 / 72

/**
 * A face as an adaptive icon, as Android asks of a conversation's: the picture, cropped square, fills the inner 72 of the layer's 108 units, which the
 * phone's own mask (a circle, or the launcher's shape) shows; the margin around it is left for the system's effects.
 */
private fun faceIcon(face: android.graphics.Bitmap): androidx.core.graphics.drawable.IconCompat {
    val layer = ADAPTIVE_SIDE
    val bitmap = android.graphics.Bitmap.createBitmap(layer, layer, android.graphics.Bitmap.Config.ARGB_8888)
    val side = minOf(face.width, face.height)
    val from = android.graphics.Rect((face.width - side) / 2, (face.height - side) / 2, (face.width + side) / 2, (face.height + side) / 2)
    val inset = (layer - FACE_SIZE) / 2
    android.graphics.Canvas(bitmap).drawBitmap(face, from, android.graphics.Rect(inset, inset, inset + FACE_SIZE, inset + FACE_SIZE),
        android.graphics.Paint(android.graphics.Paint.FILTER_BITMAP_FLAG))
    return androidx.core.graphics.drawable.IconCompat.createWithAdaptiveBitmap(bitmap)
}

private fun hermesPicture(context: Context): android.graphics.Bitmap? =
    android.graphics.BitmapFactory.decodeResource(context.resources, com.natvlabs.messagelink.R.drawable.hermes_picture)

// A person or conversation without a picture, as the app draws one: the first letter on its tonal circle (AvatarColours).
private fun initialIcon(name: String, key: String): androidx.core.graphics.drawable.IconCompat = androidx.core.graphics.drawable.IconCompat.createWithBitmap(initialBitmap(name, key))

private fun initialBitmap(name: String, key: String): android.graphics.Bitmap {
    val size = 192
    val bitmap = android.graphics.Bitmap.createBitmap(size, size, android.graphics.Bitmap.Config.ARGB_8888)
    val canvas = android.graphics.Canvas(bitmap)
    // In the phone's own light or dark, as the shade around it is drawn.
    val night = (android.content.res.Resources.getSystem().configuration.uiMode and android.content.res.Configuration.UI_MODE_NIGHT_MASK) ==
        android.content.res.Configuration.UI_MODE_NIGHT_YES
    val (circle, letterInk) = com.natvlabs.messagelink.ui.theme.AvatarColours.of(com.natvlabs.messagelink.live.tintOf(key), night)
    fun argb(c: androidx.compose.ui.graphics.Color) = android.graphics.Color.argb(c.alpha, c.red, c.green, c.blue)
    val fill = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG).apply { color = argb(circle) }
    canvas.drawCircle(size / 2f, size / 2f, size / 2f, fill)
    val letter = com.natvlabs.messagelink.ui.common.initialOf(name)
    val ink = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG).apply {
        color = argb(letterInk)
        textSize = size * 0.42f
        textAlign = android.graphics.Paint.Align.CENTER
        typeface = android.graphics.Typeface.create(android.graphics.Typeface.DEFAULT, android.graphics.Typeface.BOLD)
    }
    if (letter.isNotEmpty()) canvas.drawText(letter, size / 2f, size / 2f - (ink.descent() + ink.ascent()) / 2, ink)
    else {
        // No letter: the person glyph (Material's, on a 24 grid), as the list draws it.
        val glyph = size * 0.6f
        canvas.translate((size - glyph) / 2, (size - glyph) / 2)
        canvas.scale(glyph / 24f, glyph / 24f)
        canvas.drawPath(androidx.core.graphics.PathParser.createPathFromPathData(PERSON_GLYPH), ink)
    }
    return bitmap
}

// Material's "person": a head and shoulders on a 24 by 24 grid.
private const val PERSON_GLYPH = "M12,12c2.21,0 4,-1.79 4,-4s-1.79,-4 -4,-4 -4,1.79 -4,4 1.79,4 4,4zM12,14c-2.67,0 -8,1.34 -8,4v2h16v-2c0,-2.66 -5.33,-4 -8,-4z"
