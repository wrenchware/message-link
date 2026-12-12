package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.CallKind
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView

/**
 * Which view lists a conversation. Inbox, Unread, Archive, Spam, Drafts and a label are the PC's InboxViews, held to the same table of cases
 * (tests/MessageLink.ContractTests/Fixtures/inbox-view-cases.json, InboxViewsTest), so the phone and the PC never list a conversation in different
 * views. Voicemail, Reminders, Scheduled and Saved, and the rule for quiet calls, are the phone's own: the PC has no such views, and lists calls
 * in its Calls filter instead.
 */
object InboxViews {
    /**
     * The conversation New chat opened, by list id: listed first in Inbox below the pinned ones even while archived or spam, until another is opened.
     * Archiving it or marking it spam after the list read it, here or on another device, lets go of it, so it leaves Inbox as any other does.
     */
    class Promotion private constructor(val id: String, private val seen: Pair<Boolean, Boolean>?) {
        constructor(id: String) : this(id, null)

        /** This promotion after the list read its conversation again as [archived] and [spam]; null once it was archived or marked spam since. */
        fun after(archived: Boolean, spam: Boolean): Promotion? {
            val was = seen
            if (was != null && (archived && !was.first || spam && !was.second)) return null
            return if (was == archived to spam) this else Promotion(id, archived to spam)
        }
    }

    /**
     * Whether [view] lists [chat]. [promoted] is the list id of the conversation New chat opened ([Promotion]); [held] the conversation opened from
     * Unread or Drafts, kept there while it stays open so reading it or sending its draft does not pull its row away; [searching] says a search is
     * running, which finds archived conversations and quiet calls too.
     */
    fun lists(chat: Chat, view: InboxView, promoted: String? = null, held: String? = null, searching: Boolean = false): Boolean = when (view) {
        InboxView.Voicemail -> chat.messages.any { (it.body as? Body.Call)?.kind == CallKind.Voicemail }
        InboxView.Reminders -> chat.snoozed
        InboxView.Scheduled -> chat.messages.any { it.scheduledFor != null }
        InboxView.Saved -> false
        // A Voice call answered, made or not picked up has no row of its own; searching finds it, the phone having no Calls view.
        InboxView.All, InboxView.Archive -> (searching || !chat.quietCall) && shared(chat, view, promoted, held, searching)
        InboxView.Unread, is InboxView.OfLabel -> !chat.quietCall && shared(chat, view, promoted, held, searching)
        InboxView.Spam, InboxView.Drafts -> shared(chat, view, promoted, held, searching)
    }

    // The views the PC has too, as its InboxViews decides them. A label is Inbox's rule with the label.
    private fun shared(chat: Chat, view: InboxView, promoted: String?, held: String?, searching: Boolean): Boolean = when (view) {
        InboxView.All -> chat.id == promoted || !chat.spam && (!chat.archived || searching)
        is InboxView.OfLabel -> chat.labels.any { it.name == view.label.name } && shared(chat, InboxView.All, promoted, held, searching)
        InboxView.Unread -> !chat.archived && !chat.spam && (chat.unread > 0 || chat.id == held)
        InboxView.Archive -> chat.archived && !chat.spam
        InboxView.Spam -> chat.spam
        InboxView.Drafts -> !chat.spam && (chat.draft != null || chat.id == held)
        else -> false
    }
}
