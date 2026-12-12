package com.natvlabs.messagelink.ui

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.mapSaver
import androidx.compose.runtime.setValue
import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.protocol.ContactPerson
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json

/** The sheet survives activity recreation, including an attempt whose answer may still be on its way. */
internal class NewChatState(typed: String = "") {
    var query by mutableStateOf(typed)
    var group by mutableStateOf(false)
    var firstContact by mutableStateOf<ContactPerson?>(null)
    var firstText by mutableStateOf("")
    var firstAttempted by mutableStateOf(false)
    var firstProblem by mutableStateOf<String?>(null)
    var groupAccountId by mutableStateOf<String?>(null)
    var groupQuery by mutableStateOf("")
    var groupTitle by mutableStateOf("")
    val groupPeople = mutableStateListOf<ContactPerson>()
    var groupAttempted by mutableStateOf(false)
    var groupProblem by mutableStateOf<String?>(null)
    var confirmingGroup by mutableStateOf(false)

    fun firstMessageFor(contact: ContactPerson) {
        if (firstContact != contact) {
            firstText = ""; firstAttempted = false; firstProblem = null
        }
        firstContact = contact
    }

    fun beginFirstMessage() {
        firstAttempted = true
        firstProblem = "This message may have been sent. Check the conversation before sending again."
    }

    fun finishFirstMessage(outcome: LiveInbox.Started) {
        firstAttempted = outcome is LiveInbox.Started.Opened || outcome is LiveInbox.Started.Unsure
        firstProblem = when (outcome) {
            is LiveInbox.Started.Failed -> outcome.words
            is LiveInbox.Started.NeedsFirstMessage -> outcome.words
            is LiveInbox.Started.Unsure -> outcome.words
            is LiveInbox.Started.Opened -> null
        }
    }

    fun beginGroup() {
        confirmingGroup = false
        groupAttempted = true
        groupProblem = "This group may have been created. Check your conversations before creating another."
    }

    fun chooseGroupAccount(accountId: String) {
        if (groupAttempted || groupAccountId == accountId) return
        groupAccountId = accountId
        groupPeople.clear()
        groupQuery = ""; groupTitle = ""; groupProblem = null
        confirmingGroup = false
    }

    fun finishGroup(outcome: LiveInbox.Started) {
        groupAttempted = outcome is LiveInbox.Started.Opened || outcome is LiveInbox.Started.Unsure
        groupProblem = when (outcome) {
            is LiveInbox.Started.Failed -> outcome.words
            is LiveInbox.Started.NeedsFirstMessage -> outcome.words
            is LiveInbox.Started.Unsure -> outcome.words
            is LiveInbox.Started.Opened -> null
        }
    }

    companion object {
        private val contacts = ListSerializer(ContactPerson.serializer())

        // Save the attempted flag before starting a mutation. A recreated form cannot know its outcome; only a definite
        // refusal lets the current form try again. LiveInbox continues the original call and reports its eventual answer.
        val Saver = mapSaver(
            save = { state: NewChatState -> mapOf(
                "query" to state.query, "group" to state.group,
                "firstContact" to state.firstContact?.let { Json.encodeToString(ContactPerson.serializer(), it) }.orEmpty(),
                "firstText" to state.firstText, "firstAttempted" to state.firstAttempted, "firstProblem" to state.firstProblem.orEmpty(),
                "groupAccount" to state.groupAccountId.orEmpty(), "groupQuery" to state.groupQuery, "groupTitle" to state.groupTitle,
                "groupPeople" to Json.encodeToString(contacts, state.groupPeople.toList()),
                "groupAttempted" to state.groupAttempted, "groupProblem" to state.groupProblem.orEmpty(), "confirmingGroup" to state.confirmingGroup,
            ) },
            restore = { saved -> NewChatState(saved["query"] as String).apply {
                group = saved["group"] as Boolean
                firstContact = (saved["firstContact"] as String).takeIf { it.isNotEmpty() }?.let { Json.decodeFromString(ContactPerson.serializer(), it) }
                firstText = saved["firstText"] as String
                firstAttempted = saved["firstAttempted"] as Boolean
                firstProblem = (saved["firstProblem"] as String).takeIf { it.isNotEmpty() }
                groupAccountId = (saved["groupAccount"] as String).takeIf { it.isNotEmpty() }
                groupQuery = saved["groupQuery"] as String
                groupTitle = saved["groupTitle"] as String
                groupPeople.addAll(Json.decodeFromString(contacts, saved["groupPeople"] as String))
                groupAttempted = saved["groupAttempted"] as Boolean
                groupProblem = (saved["groupProblem"] as String).takeIf { it.isNotEmpty() }
                confirmingGroup = saved["confirmingGroup"] as Boolean
            } },
        )
    }
}
