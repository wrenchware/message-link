package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/** Saved messages (Star) as the PC keys and reads them (SavedMessages.cs). Run by android/Test-Protocol.ps1. */
class SavedRowsTest {
    /**
     * The key's digest is of the PC's JSON of [chat, message], so the phone must write that JSON byte for byte. The expected text is what .NET 10's
     * JsonSerializer writes for the same string (taken from a scratch program; the harness checks the keys of the fixture's rows with the PC's own code).
     */
    @Test
    fun theKeysJsonIsThePcs() {
        val text = buildString {
            append("a\"b\\c/d<e>f&g'h+i`j")
            append(0x7F.toChar()); append('k'); append(1.toChar()); append("l\n\r\t\b"); append(0x0C.toChar()); append('m')
            append(0xE9.toChar()); append('n'); append(0x20AC.toChar()); append('o'); appendCodePoint(0x1F600); append('p')
            append(0x2028.toChar()); append("q~ "); append(0xA0.toChar()); append('r'); append(0xD800.toChar()); append('s')
        }
        val bs = "\\"
        val expected = "[\"a${bs}u0022b$bs${bs}c/d${bs}u003Ce${bs}u003Ef${bs}u0026g${bs}u0027h${bs}u002Bi${bs}u0060j${bs}u007Fk${bs}u0001l${bs}n${bs}r${bs}t${bs}b${bs}fm" +
            "${bs}u00E9n${bs}u20ACo${bs}uD83D${bs}uDE00p${bs}u2028q~ ${bs}u00A0r${bs}uFFFDs\",\"x\"]"
        assertEquals(expected, SavedRows.dotnetJson(listOf(text, "x")))
    }

    /** App.SavedMessageScopeAsync: the account's scope now, and for a Messenger conversation that names its signed-in person, only that account's. */
    @Test
    fun theScopeIsTheAccountsNow() {
        val scopes = mapOf("google-direct:paired" to "google:G", "messenger:me" to "messenger:" + SavedRows.hash("fb:1"))
        fun chat(account: String, self: String? = null) = ChatSummary(id = "$account:c", accountId = account,
            participants = listOfNotNull(ChatParticipant("p", "Pat", isSelf = false), self?.let { ChatParticipant(it, "Me", isSelf = true) }))
        assertEquals("google:G", SavedRows.scopeFor(chat("google-direct:paired"), scopes))
        assertNull(SavedRows.scopeFor(chat("instagram:x:account"), scopes))
        assertEquals(scopes["messenger:me"], SavedRows.scopeFor(chat("messenger:me", "fb:1"), scopes))
        assertEquals(scopes["messenger:me"], SavedRows.scopeFor(chat("messenger:me"), scopes))
        // Seen before another Messenger account signed in: not filed under the new one.
        assertNull(SavedRows.scopeFor(chat("messenger:me", "fb:2"), scopes))
    }

    /**
     * Rows the PC's own SavedMessages wrote (the harness's AndroidSharedRowsChecks writes Fixtures/android-saved-pc.json) read on the phone: each with its
     * conversation, message and time, newest saved first, and one of an account not signed in now left out, as the PC's list leaves it out.
     */
    @Test
    fun rowsThePcSavedReadHere() {
        val path = System.getenv("MESSAGES_SAVED_PC_FIXTURE")
        assumeTrue("MESSAGES_SAVED_PC_FIXTURE names no fixture; run android/Test-Protocol.ps1", path != null)
        val file = Json.parseToJsonElement(File(path!!).readText()).jsonObject
        val scopes = file.getValue("scopes").jsonObject.mapValues { it.value.jsonPrimitive.content }
        val rows = file.getValue("rows").jsonArray.associate { it.jsonObject.getValue("key").jsonPrimitive.content to it.jsonObject.getValue("row") }
        val listed = SavedRows.Reader().list(rows, scopes)
        val expected = file.getValue("listed").jsonArray.map { it.jsonPrimitive.content }
        assertEquals(expected, listed.map { it.message.id })
        val first = listed.first()
        assertEquals(first.chat.id, first.message.chatId)
        assertEquals(scopes[first.chat.accountId], first.scope)
        // Read again from the same values: the same answer, without decoding them again.
        val reader = SavedRows.Reader()
        assertEquals(reader.list(rows, scopes), reader.list(rows, scopes))
        // Signed out of every account: nothing listed, though the rows stay.
        assertEquals(emptyList<Any>(), SavedRows.Reader().list(rows, emptyMap()))
        // Each row's key is the one the phone would give it.
        for ((key, row) in rows) {
            val saved = (row as JsonObject).getValue("Value").jsonObject
            val chat = saved.getValue("Chat").jsonObject.getValue("Id").jsonPrimitive.content
            val message = saved.getValue("Message").jsonObject.getValue("Id").jsonPrimitive.content
            assertEquals(key, SavedRows.key(saved.getValue("Scope").jsonPrimitive.content, chat, message))
        }
    }
}
