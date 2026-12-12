package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Test

/** Names given on the PC, read as its ReplicaContactNames writes them (a JSON string under the photos' ids), and applied as its NameAsync applies them. */
class NameRowsTest {
    private val profile = SharedKeys.profileOf("local")!!
    private val me = ChatParticipant("me", "Me", isSelf = true)

    private fun view(vararg names: Pair<String, String>) =
        SharedView(names.associate { (id, name) -> NameRows.key(profile, id) to (JsonPrimitive(name) as JsonElement) }, profile, null)

    @Test
    fun aOneToOneTakesItsPersonsName() {
        val chat = ChatSummary(id = "c1", title = "+1 555 0100", network = "Google Voice", type = "single",
            participants = listOf(ChatParticipant("p:dad", "+1 555 0100"), me))
        val named = NameRows.named(chat, view(AvatarRows.personId("Google Voice", "p:dad") to "Dad"))
        assertEquals("Dad", named.title)
        assertEquals("Dad", named.participants[0].displayName)
        assertEquals("Me", named.participants[1].displayName)
    }

    @Test
    fun aGroupKeepsItsOwnNameAndItsPeoples() {
        val chat = ChatSummary(id = "g1", title = "Ann, Bob", network = "Messenger", type = "group",
            participants = listOf(ChatParticipant("ann", "Ann"), ChatParticipant("bob", "555"), me))
        val named = NameRows.named(chat, view("chat:g1" to "Family", AvatarRows.personId("Messenger", "bob") to "Bob"))
        assertEquals("Family", named.title)
        assertEquals(listOf("Ann", "Bob", "Me"), named.participants.map { it.displayName })
    }

    @Test
    fun nothingNamedIsTheSameConversation() {
        val chat = ChatSummary(id = "c2", title = "Sam", network = "Instagram", type = "single", participants = listOf(ChatParticipant("sam", "Sam"), me))
        assertSame(chat, NameRows.named(chat, view()))
        assertSame(chat, NameRows.named(chat, view("chat:other" to "X")))
    }

    @Test
    fun rowsReadAsThePcReadsThem() {
        assertEquals(JsonPrimitive("Dad"), NameRows.value("  Dad "))
        assertNull(NameRows.value("   "))
        assertNull(NameRows.value(null))
        assertEquals(NameRows.MAX, (NameRows.value("x".repeat(300)) as JsonPrimitive).content.length)
        assertNull(NameRows.nameOf(JsonPrimitive("")))
        assertNull(NameRows.nameOf(JsonPrimitive(3)))
        assertNull(NameRows.nameOf(JsonPrimitive("x".repeat(129))))
    }
}
