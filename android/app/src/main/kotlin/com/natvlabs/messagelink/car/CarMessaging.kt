package com.natvlabs.messagelink.car

import android.content.Intent
import android.content.pm.ApplicationInfo
import androidx.car.app.CarAppService
import androidx.car.app.CarContext
import androidx.car.app.CarToast
import androidx.car.app.Screen
import androidx.car.app.Session
import androidx.car.app.constraints.ConstraintManager
import androidx.car.app.messaging.model.CarMessage
import androidx.car.app.messaging.model.ConversationCallback
import androidx.car.app.messaging.model.ConversationItem
import androidx.car.app.model.Action
import androidx.car.app.model.CarIcon
import androidx.car.app.model.CarText
import androidx.car.app.model.Header
import androidx.car.app.model.ItemList
import androidx.car.app.model.ListTemplate
import androidx.car.app.model.MessageTemplate
import androidx.car.app.model.Template
import androidx.car.app.validation.HostValidator
import androidx.core.app.Person
import androidx.core.graphics.drawable.IconCompat
import androidx.lifecycle.lifecycleScope
import com.natvlabs.messagelink.live.InboxCache
import com.natvlabs.messagelink.live.KeptChanges
import com.natvlabs.messagelink.live.OfflineInbox
import com.natvlabs.messagelink.live.ServerStore
import com.natvlabs.messagelink.live.messageOf
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.push.ActionLines
import com.natvlabs.messagelink.push.NotificationActions
import com.natvlabs.messagelink.push.Notifications
import com.natvlabs.messagelink.push.keptFaceOf
import com.natvlabs.messagelink.ui.common.messageWords
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.Instant

/**
 * Message Link in Android Auto's launcher as a templated messaging app (developer.android.com/training/cars/communication/templated-messaging): the newest
 * conversations, each with Play, Mark as read and Reply drawn by the car. Drawn from what the phone keeps (InboxCache), which pushes keep current while the
 * app is closed; it never opens a connection of its own except to send a reply or a read, through the notification's own path (NotificationActions).
 */
class MessagesCarService : CarAppService() {
    // Any host for a debuggable build (the emulator and the desktop head unit as it comes); the phone build only the hosts Google lists (Android Auto,
    // signed by Google). Only the debug build type is debuggable (app/build.gradle.kts: phone and release set it off), so only the .dev copy that
    // Build.ps1 -Install puts on the emulator takes any host; no phone or Play build does.
    override fun createHostValidator(): HostValidator =
        if (applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0) HostValidator.ALLOW_ALL_HOSTS_VALIDATOR
        else HostValidator.Builder(applicationContext).addAllowedHosts(androidx.car.app.R.array.hosts_allowlist_sample).build()

    override fun onCreateSession(): Session = object : Session() {
        override fun onCreateScreen(intent: Intent): Screen = ConversationsScreen(carContext)
    }
}

private class ConversationsScreen(context: CarContext) : Screen(context) {
    private val app = context.applicationContext
    private var joined = true
    private var shown: List<CarConversation>? = null
    private val faces = java.util.Collections.synchronizedMap(HashMap<String, IconCompat?>())
    // What the car did before the server's next push says it: replies sent from here, and conversations read from here, with when.
    private val sentHere = HashMap<String, List<ChatMessage>>()
    private val readHere = HashMap<String, Instant>()

    init {
        lifecycleScope.launch {
            KeptChanges.count.collectLatest {
                // A push writes the list and then the conversation: drawn once both are in.
                delay(if (shown == null) 0 else 300)
                reload()
            }
        }
    }

    private suspend fun reload() {
        val limit = runCatching { carContext.getCarService(ConstraintManager::class.java).getContentLimit(ConstraintManager.CONTENT_LIMIT_TYPE_LIST) }
            .getOrDefault(CarConversations.SHOWN).coerceIn(1, CarConversations.SHOWN)
        val marks = HashMap(readHere)
        val picked = withContext(Dispatchers.IO) {
            val saved = ServerStore(app).read() ?: return@withContext null
            val cache = InboxCache(app, saved)
            val inbox = OfflineInbox.of(cache) ?: return@withContext emptyList()
            CarConversations.pick(inbox, limit, marks) { cache.readConversation(it) }.onEach { conversation ->
                faces.getOrPut(conversation.chat.id) { keptFaceOf(app, conversation.chat, inbox)?.let(IconCompat::createWithBitmap) }
            }
        }
        joined = picked != null
        shown = picked.orEmpty()
        invalidate()
    }

    override fun onGetTemplate(): Template {
        if (!joined) return MessageTemplate.Builder("Open Message Link on your phone to join your Message Link Server.")
            .setHeader(Header.Builder().setStartHeaderAction(Action.APP_ICON).setTitle("Message Link").build()).build()
        val header = Header.Builder().setStartHeaderAction(Action.APP_ICON).setTitle("Message Link").build()
        val conversations = shown ?: return ListTemplate.Builder().setHeader(header).setLoading(true).build()
        val items = ItemList.Builder().setNoItemsMessage("No conversations yet")
        conversations.forEach { items.addItem(itemOf(it)) }
        return ListTemplate.Builder().setHeader(header).setSingleList(items.build()).build()
    }

    private fun itemOf(conversation: CarConversation): ConversationItem {
        val chat = conversation.chat
        val newest = conversation.messages.lastOrNull()?.timestamp ?: Instant.EPOCH
        val messages = conversation.messages + sentHere[chat.id].orEmpty().filter { it.timestamp.isAfter(newest) }
        val self = Person.Builder().setName("You").setKey(SELF).build()
        val carMessages = messages.takeLast(CarConversations.MESSAGES).map { message ->
            val shaped = messageOf(message, chat)
            val name = shaped?.sender?.name ?: chat.title
            CarMessage.Builder()
                .setSender(if (message.isOutgoing) self else Person.Builder().setName(name).setKey(chat.id + "\n" + name).build())
                .setBody(CarText.create(shaped?.let { messageWords(it) } ?: message.text.orEmpty()))
                .setReceivedTimeEpochMillis(message.timestamp.toEpochMilli())
                .setRead(message.isOutgoing || !conversation.unread)
                .build()
        }
        val callback = object : ConversationCallback {
            override fun onMarkAsRead() = markRead(conversation)
            override fun onTextReply(replyText: String) = reply(chat.id, replyText)
        }
        return ConversationItem.Builder(chat.id, CarText.create(chat.title.ifBlank { "Conversation" }), self, carMessages, callback)
            .setGroupConversation(chat.isGroup)
            .apply { faces[chat.id]?.let { setIcon(CarIcon.Builder(it).build()) } }
            .build()
    }

    // Drawn again from the kept list with the car's marks, so its unread follows the phone's rules (CarConversations.pick).
    private fun redraw() { lifecycleScope.launch { reload() } }

    // Every unread member of a merge is told (CarConversation.reads), so the merge stays read once the car is done with it.
    private fun markRead(conversation: CarConversation) {
        val chatId = conversation.chat.id
        val was = readHere[chatId]
        // Through all the car shows, even where the service's clock runs ahead of the phone's.
        val mark = listOfNotNull(Instant.now(), conversation.chat.lastActivity, conversation.messages.lastOrNull()?.timestamp).max()
        readHere[chatId] = mark
        redraw()
        // A merge with nothing unread to tell still has its mark as unread to clear (ReadClears), on the read's connection.
        if (conversation.reads.isEmpty() && !conversation.merged) return
        actions.launch {
            if (NotificationActions.markRead(app, chatId, conversation.reads, ActionLines.CAR)) { Notifications.read(app, chatId); return@launch }
            // Not taken: the car's own mark goes, so it never shows read what stays unread everywhere else, and the car says so.
            withContext(Dispatchers.Main) {
                if (readHere[chatId] == mark) { if (was != null) readHere[chatId] = was else readHere.remove(chatId) }
                redraw()
                runCatching { CarToast.makeText(carContext, "Couldn't mark that read. Try again when the server can be reached.", CarToast.LENGTH_LONG).show() }
            }
        }
    }

    // Sent once, as the notification's Reply is; what became of it is said in the car when it did not plainly go, and in the notification as ever.
    private fun reply(chatId: String, text: String) {
        val words = text.trim().takeIf { it.isNotEmpty() } ?: return
        actions.launch {
            val outcome = NotificationActions.reply(app, chatId, words, ActionLines.CAR)
            Notifications.note(app, chatId, outcome)
            withContext(Dispatchers.Main) {
                if (outcome == words) {
                    sentHere[chatId] = sentHere[chatId].orEmpty() + ChatMessage(id = "car:" + Instant.now().toEpochMilli(), chatId = chatId, text = words,
                        timestamp = Instant.now(), isOutgoing = true)
                    readHere[chatId] = Instant.now()
                    redraw()
                } else {
                    runCatching { CarToast.makeText(carContext, outcome, CarToast.LENGTH_LONG).show() }
                }
            }
        }
    }

    private companion object {
        const val SELF = "self"
        // Outlives the screen: a reply said as the driver leaves the list still goes, and its outcome reaches the notification.
        val actions = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    }
}
