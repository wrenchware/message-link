package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.model.Label
import com.natvlabs.messagelink.model.LabelColour
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/**
 * Which view lists a conversation, held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/inbox-view-cases.json, which the harness's
 * InboxViewChecks holds the PC's InboxViews to), and the phone's own views and quiet calls beside it.
 */
class InboxViewsTest {
    @Test
    fun theTableOfCasesGivesThePcsViews() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/inbox-view-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 15)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val rows = case.getValue("rows").jsonArray.map { chatOf(it.jsonObject) }
            val label = case["label"]?.jsonPrimitive?.content
            val view = when (val scope = case.getValue("view").jsonPrimitive.content) {
                "Inbox" -> if (label == null) InboxView.All else InboxView.OfLabel(Label(label, LabelColour.Blue))
                "Unread" -> InboxView.Unread
                "Archive" -> InboxView.Archive
                "Spam" -> InboxView.Spam
                "Drafts" -> InboxView.Drafts
                else -> error("$name: no view $scope")
            }
            // The conversation New chat opened, read by the list once as it stood then, and again as it stands now.
            var promotion = case["promoted"]?.jsonPrimitive?.content?.let { InboxViews.Promotion(it) }
            case["promotedWas"]?.jsonObject?.let { was ->
                promotion = promotion?.after(was.getValue("archived").jsonPrimitive.boolean, was.getValue("spam").jsonPrimitive.boolean)
            }
            rows.firstOrNull { it.id == promotion?.id }?.let { promotion = promotion?.after(it.archived, it.spam) }
            val held = case["held"]?.jsonPrimitive?.content
            val searching = case["searching"]?.jsonPrimitive?.boolean ?: false
            val expect = case.getValue("expect").jsonArray.map { it.jsonPrimitive.content }
            assertEquals(name, expect, rows.filter { InboxViews.lists(it, view, promotion?.id, held, searching) }.map { it.id })
        }
    }

    @Test
    fun aQuietCallIsListedOnlyWhenSearchedForOrInSpamAndDrafts() {
        val quiet = Chat("google-voice:call", "Sample", emptyList(), emptyList(), messages = emptyList(), quietCall = true)
        assertFalse(InboxViews.lists(quiet, InboxView.All))
        assertTrue(InboxViews.lists(quiet, InboxView.All, searching = true))
        assertFalse(InboxViews.lists(quiet.copy(unread = 1), InboxView.Unread))
        assertFalse(InboxViews.lists(quiet.copy(archived = true), InboxView.Archive))
        assertTrue(InboxViews.lists(quiet.copy(archived = true), InboxView.Archive, searching = true))
        assertTrue(InboxViews.lists(quiet.copy(spam = true), InboxView.Spam))
        assertTrue(InboxViews.lists(quiet.copy(draft = "Sample"), InboxView.Drafts))
        val label = Label("Work", LabelColour.Blue)
        assertFalse(InboxViews.lists(quiet.copy(labels = listOf(label)), InboxView.OfLabel(label)))
    }

    @Test
    fun aPromotionLastsUntilItsConversationIsArchivedOrMarkedSpamAfterBeingListed() {
        val opened = InboxViews.Promotion("old")
        // Not read yet, or read as it was when New chat opened it: kept, however it stood.
        assertEquals("old", opened.after(archived = true, spam = false)?.id)
        val listed = opened.after(archived = false, spam = false)!!
        assertEquals("old", listed.after(archived = false, spam = false)?.id)
        assertEquals(null, listed.after(archived = true, spam = false))
        assertEquals(null, listed.after(archived = false, spam = true))
        // Brought back from the archive and archived again: let go, as on the PC.
        val back = opened.after(archived = true, spam = false)!!.after(archived = false, spam = false)!!
        assertEquals(null, back.after(archived = true, spam = false))
    }

    private fun chatOf(row: JsonObject): Chat {
        val labels = row["labels"]?.jsonArray?.map { Label(it.jsonPrimitive.content, LabelColour.Blue) }.orEmpty()
        return Chat(row.getValue("id").jsonPrimitive.content, "Sample", emptyList(), emptyList(), messages = emptyList(), labels = labels,
            archived = row["archived"]?.jsonPrimitive?.boolean ?: false, spam = row["spam"]?.jsonPrimitive?.boolean ?: false,
            unread = row["unread"]?.jsonPrimitive?.int ?: 0, draft = if (row["draft"]?.jsonPrimitive?.boolean == true) "Sample draft" else null)
    }
}
