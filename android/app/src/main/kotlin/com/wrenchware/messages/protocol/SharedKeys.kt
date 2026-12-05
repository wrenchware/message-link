package com.wrenchware.messages.protocol

import java.security.MessageDigest

/**
 * Where a server's shared rows are filed (ProtocolMethods.SharedState.cs, NotificationIdentity.cs): every row the PC and the phone share is keyed by a
 * hash of the profile and the row's own id, and the profile is a hash of the key the server's state names (HostState.identity.localKey). A key for
 * another profile is another person's row, or a row from before a pairing changed, and is never read as this one.
 */
object SharedKeys {
    /** Remind me later: one row a conversation, {Version, Profile, ChatId, Until} (the PC's SharedRows.Snoozes). */
    val Snooze = SharedCategory("snooze", since = 3)
    /** One setting of one conversation ({Version, Value, At, Until}), each its own row: see [chatPreferenceKey]. */
    val ChatPreference = SharedCategory("chatpref", since = 3)
    /** A name kept for a person or a group, a JSON string (NameRows). */
    val ContactName = SharedCategory("name", since = 3)
    const val Merges = "merges"
    const val MergesRow = "groups"
    const val Labels = "labels"
    const val LabelsRow = "book"
    const val Preferences = "preferences"
    const val ReadHereRow = "read-here"
    const val PinnedOrderRow = "pinned-order"
    const val PrivateReadingRowPrefix = "private-reading."
    const val Draft = "draft"
    /** A message kept to send later, one a row, written by the server alone (ServerScheduledSends). */
    const val Scheduled = "scheduled"
    /** A repeating prompt in a Hermes thread, one a row, written by the server alone (ServerRepeats; protocol 31). */
    const val Repeat = "repeat"
    /** A send the server holds as refused or of unknown outcome (ServerUnsettledSends), one a row under its operation id, written by the server alone. */
    const val Refused = "refused"
    /** [Refused]'s name before protocol 35, which a copy kept from an earlier run may still hold (Replica.seed renames it). */
    const val RefusedBefore = "outbox"

    /** The private reading words, one a service (PrivateReading.cs). No row for one means it is read privately. */
    val PrivateReadingWords = listOf("google-messages", "messenger", "instagram", "google-voice")

    /**
     * Every kind of shared row, as the PC files them (SharedCategories.All). SharedCategoriesTest holds this list to
     * tests/MessageLink.ContractTests/Fixtures/shared-categories.json, which the PC's harness writes from its own, so the phone keeps no category the
     * server would refuse and misses none it hands over.
     */
    val all: List<SharedCategory> = listOf(
        SharedCategory(Preferences, "quick-replies", since = 2),
        SharedCategory(Preferences, PinnedOrderRow, since = 3),
        ChatPreference,
        ContactName,
        Snooze,
        SharedCategory(Merges, MergesRow, since = 5, compareAndSet = true),
        SharedCategory(Labels, LabelsRow, since = 5, compareAndSet = true),
        SharedCategory(Preferences, ReadHereRow, since = 7, compareAndSet = true),
    ) + PrivateReadingWords.map { SharedCategory(Preferences, PrivateReadingRowPrefix + it, since = 7) } + listOf(
        SharedCategory(Draft, since = 6),
        SharedCategory("draft-owner", since = 6),
        SharedCategory(Scheduled, since = 9, hostOwned = true),
        SharedCategory(Refused, since = 9, hostOwned = true),
        SharedCategory("saved", since = 8),
        SharedCategory("avatar-v2", since = 8),
        SharedCategory(Repeat, since = 31, hostOwned = true),
    )

    /** A chat preference's key: the conversation's key, a dot and the setting's name ("Pinned", "Muted", "MarkedUnread", "Archived"), as the PC keys it. */
    fun chatPreferenceKey(profile: String, chatId: String, setting: String) = ChatPreference.keyOf(profile, chatId) + "." + setting

    fun profileOf(localKey: String?): String? = localKey?.takeIf { it.isNotBlank() }?.let { Hex.upper(sha256("desktop:127.0.0.1:23373\n$it")) }

    /**
     * The key of [id]'s row in [category] for [profile]. Kept once worked out: the list asks for some seven keys of every conversation each time it is
     * published, and hashing them is most of its cost unkept (2,000 conversations on an emulator: about 450 ms of a 460 ms publish).
     */
    fun keyOf(profile: String, category: String, id: String): String {
        val memo = synchronized(memos) {
            // A new profile (another pairing, or the filed profile of another Messenger account) starts over rather than growing without end.
            if (memos.size > MEMO_PROFILES && (profile to category) !in memos) memos.clear()
            memos.getOrPut(profile to category) { Memo() }
        }
        synchronized(memo) { memo[id] }?.let { return it }
        val key = "$category:" + Hex.upper(sha256("$profile\n$id"))
        synchronized(memo) { memo[id] = key }
        return key
    }

    // Keys by profile and category, then by id, the least recently asked going past [MEMO_IDS] (more than the list's 2,000 conversations).
    private class Memo : LinkedHashMap<String, String>(256, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, String>?) = size > MEMO_IDS
    }
    private val memos = HashMap<Pair<String, String>, Memo>()
    private const val MEMO_IDS = 2_500
    private const val MEMO_PROFILES = 24

    // One digest a thread: MessageDigest.getInstance looks its provider up every time.
    private val digests = ThreadLocal.withInitial { MessageDigest.getInstance("SHA-256") }
    private fun sha256(text: String) = digests.get()!!.digest(text.toByteArray(Charsets.UTF_8))
}

/** Hex from a table, a character pair a byte: the same characters as "%02X".format a byte at a time, some 25 times faster. */
object Hex {
    private val UPPER = "0123456789ABCDEF".toCharArray()
    private val LOWER = "0123456789abcdef".toCharArray()

    fun upper(bytes: ByteArray): String = encode(bytes, UPPER)
    fun lower(bytes: ByteArray): String = encode(bytes, LOWER)

    private fun encode(bytes: ByteArray, digits: CharArray): String {
        val out = CharArray(bytes.size * 2)
        for (i in bytes.indices) {
            val b = bytes[i].toInt()
            out[2 * i] = digits[(b shr 4) and 0xF]
            out[2 * i + 1] = digits[b and 0xF]
        }
        return String(out)
    }
}

/**
 * One kind of shared row (the PC's SharedCategory): its [category], which every key of it starts with, and the one [row] it names when it has a fixed one;
 * the protocol that brought it; whether a write is made only over the row it was made from ([compareAndSet]); and whether the server alone writes it.
 */
data class SharedCategory(val category: String, val row: String? = null, val since: Int, val compareAndSet: Boolean = false, val hostOwned: Boolean = false) {
    val prefix: String get() = "$category:"

    /** Whether [key] is under the category's prefix: a test of the key alone, which says nothing of the profile or of a fixed row. */
    fun holds(key: String) = key.startsWith(prefix)

    /** The key of the row [id] names under [profile]. */
    fun keyOf(profile: String, id: String) = SharedKeys.keyOf(profile, category, id)
}
