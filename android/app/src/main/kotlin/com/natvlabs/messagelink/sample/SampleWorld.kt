package com.natvlabs.messagelink.sample

import com.natvlabs.messagelink.protocol.ChatCapabilities
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.MessageDelivery
import com.natvlabs.messagelink.protocol.MessageReaction
import com.natvlabs.messagelink.protocol.ServiceMute
import java.time.Duration
import java.time.Instant

/**
 * The demo's made-up people and their conversations, as the services' conversations a server holds (the PC's sample server has the same world,
 * tools/MessageLink.SampleServer/SampleWorld.cs). Ids follow the real providers' shapes, so everything keyed by a service's scope works as against a server;
 * a merged conversation is two or more of these joined by the shared merges row (SampleServer seeds it). Times count back from [now]. Changed only on the
 * sample server's own thread.
 */
internal class SampleWorld(val now: Instant) {
    class Chat(
        val id: String, val accountId: String, val network: String, val title: String, val people: List<ChatParticipant>, val group: Boolean = false,
        /** Google Messages' route ("RCS" or "SMS"); null elsewhere. */
        val transport: String? = null, val encrypted: Boolean = false,
    ) {
        var archived = false
        var pinned = false
        var muted = false
        var markedUnread = false
        var spam = false
        var unread = 0
        val messages = ArrayList<ChatMessage>()
        val voice get() = network == VOICE_NETWORK
        /** This account's own id in it, which its sends and reactions carry. */
        val self get() = if (voice) voice("self") else accountId
    }

    val chats = LinkedHashMap<String, Chat>()
    private var next = 0

    init { fill() }

    fun summary(chat: Chat): ChatSummary {
        val last = chat.messages.lastOrNull()
        val capabilities = if (chat.voice) ChatCapabilities(readReceipts = false)
            else ChatCapabilities(reply = 1, edit = if (chat.network == MESSENGER_NETWORK) 1 else null, delete = 1, reaction = 1, readReceipts = chat.transport != "SMS",
                typingNotifications = chat.transport != "SMS", maxTextLength = if (chat.transport == "SMS") 1600 else 20000)
        // A mute is reported as Messenger reports one (ServiceMute): the list reads no service's mute flag.
        return ChatSummary(chat.id, chat.accountId, chat.title, chat.network, if (chat.group) "group" else "single", last?.timestamp, chat.unread, chat.muted,
            chat.pinned, chat.archived, preview = last, capabilities = capabilities, participants = chat.people, participantCount = chat.people.size + 1,
            expectedTransport = chat.transport, isEncrypted = if (chat.network == MESSENGER_NETWORK) chat.encrypted else null, isMarkedUnread = chat.markedUnread,
            isSpam = chat.spam, serviceMute = if (chat.muted) ServiceMute() else null)
    }

    /** A message from [chat]'s far side or this account, at [at], under a new id. */
    fun message(chat: Chat, from: ChatParticipant?, at: Instant, text: String?, attachments: List<MessageAttachment> = emptyList(), replyTo: String? = null,
        id: String? = null, delivery: MessageDelivery = MessageDelivery(), type: String = "text", callKind: String? = null, reactions: List<String> = emptyList()) =
        ChatMessage(id ?: (chat.id + ":s" + next++), chat.id, from?.id ?: chat.self, from?.displayName ?: "You", at, sortKey(at), text, type, from == null,
            replyToId = replyTo, attachments = attachments, reactions = reactions.mapIndexed { i, key -> MessageReaction(key, chat.people[i % chat.people.size].id) },
            delivery = delivery, transport = chat.transport, callKind = callKind)

    /** The next id for a message made now. */
    fun newId(chat: Chat) = chat.id + ":m" + next++

    private fun fill() {
        fun ago(minutes: Long = 0, hours: Long = 0, days: Long = 0): Instant = now.minus(Duration.ofDays(days).plusHours(hours).plusMinutes(minutes))

        fun make(id: String, account: String, network: String, title: String, people: List<Pair<String, String>>, personId: (String) -> String, transport: String? = null,
            group: Boolean = false, encrypted: Boolean = false): Chat {
            val chat = Chat(id, account, network, title, people.map { (key, name) ->
                // A face for the people who have one, so the list draws photos as well as initials; a number only where the service has one, in the range kept for fiction.
                ChatParticipant(personId(key), name, avatarUrl = if (SampleMedia.hasFace(key)) SampleMedia.FACE + key else null,
                    phone = if (network == GOOGLE_NETWORK || network == VOICE_NETWORK) fictionalNumber(key) else null)
            }, group, transport, encrypted)
            chats[id] = chat
            return chat
        }

        fun say(chat: Chat, from: String?, at: Instant, text: String?, attachments: List<MessageAttachment> = emptyList(), reactions: List<String> = emptyList(),
            replyTo: String? = null, id: String? = null, state: String = "read", type: String = "text", callKind: String? = null) {
            val outgoing = from == null
            val delivery = if (!outgoing) MessageDelivery() else MessageDelivery("SUCCESS", if (state == "delivered" || state == "read") 1 else null,
                if (state == "read" && chat.transport != "SMS" && !chat.voice) true else null)
            val person = from?.let { name -> chat.people.first { it.displayName == name } }
            chat.messages += message(chat, person, at, text, attachments, replyTo, id, delivery, type, callKind, reactions)
        }

        fun photo(name: String, width: Int, height: Int, caption: String? = null) = MessageAttachment(type = "img", mimeType = "image/jpeg",
            id = SampleMedia.PHOTO + name, width = width.toDouble(), height = height.toDouble(), caption = caption)

        // A shared link's card: its title, the page's words about itself, its picture in its own shape (none given: the page gave no size, as many do).
        fun link(title: String, site: String, art: Int, url: String? = null, description: String? = null, picture: Pair<Int, Int>? = null, play: Boolean = false,
            action: String? = null): MessageAttachment {
            val (width, height) = picture ?: (1200 to 630)
            val sized = picture != null || url == null
            return MessageAttachment(title, "img", "image/png", id = SampleMedia.pictureId(art, width, height), width = if (sized) width.toDouble() else null,
                height = if (sized) height.toDouble() else null, link = url ?: "https://$site/p/sample", play = play, description = description ?: site, actionTitle = action)
        }

        fun voiceNote(seconds: Int) = MessageAttachment("Voice message.wav", "audio", "audio/wav", isVoiceNote = true, id = SampleMedia.AUDIO + seconds, durationSeconds = seconds.toDouble())
        fun voicemail(caller: String, seconds: Int) = MessageAttachment("$caller voicemail.wav", "audio", "audio/wav", isVoiceNote = true, id = SampleMedia.AUDIO + seconds,
            durationSeconds = seconds.toDouble())

        val becca = "becca" to "Becca"
        val googlePerson = { k: String -> google("person:$k") }
        val messengerPerson = { k: String -> messenger("person:$k") }
        val instagramPerson = { k: String -> "instagram:$INSTAGRAM_KEY:user:$k" }
        val voicePerson = { k: String -> voice("person:$k") }

        val beccaChat = make(google("becca"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Becca", listOf(becca), googlePerson, "RCS")
        say(beccaChat, "Becca", ago(hours = 14, days = 1), "Are you still coming Saturday?")
        say(beccaChat, "Becca", ago(hours = 14, minutes = -1, days = 1), "RCS chat with Becca", type = "system")
        say(beccaChat, null, ago(hours = 14, minutes = -2, days = 1), "Wouldn't miss it")
        say(beccaChat, null, ago(hours = 14, minutes = -2, days = 1).plusSeconds(5), "Should I bring anything?")
        say(beccaChat, "Becca", ago(minutes = 97), "Mom's garden is going wild", listOf(photo("garden", 800, 600, "Mom's garden is going wild")))
        say(beccaChat, "Becca", ago(minutes = 97).plusSeconds(6), null, listOf(photo("garden-beds", 800, 533)))
        say(beccaChat, "Becca", ago(minutes = 97).plusSeconds(12), null, listOf(photo("garden-sunflower", 800, 533)))
        say(beccaChat, "Becca", ago(minutes = 96).minusSeconds(20), null, listOf(photo("garden-tomatoes", 540, 811)))
        say(beccaChat, "Becca", ago(minutes = 96), "She wants you to take the tomatoes home", reactions = listOf("😂"))
        say(beccaChat, "Becca", ago(minutes = 95), "And the zucchini. So much zucchini", listOf(photo("garden-zucchini", 800, 669, "And the zucchini. So much zucchini")))
        say(beccaChat, "Becca", ago(minutes = 3), "You're the best")
        say(beccaChat, "Becca", ago(minutes = 2), "Can you pick up Grandma on the way?")
        beccaChat.unread = 2

        val beccaInstagram = make(instagram("becca"), INSTAGRAM_ACCOUNT, INSTAGRAM_NETWORK, "Becca", listOf(becca), instagramPerson)
        say(beccaInstagram, "Becca", ago(hours = 13, minutes = 52, days = 1), "Look at this place 😍", listOf(link("The Lantern Room", "instagram.com", 2)),
            id = instagram("becca") + ":link")
        say(beccaInstagram, null, ago(minutes = 24), "Booked it for 7", replyTo = instagram("becca") + ":link", reactions = listOf("❤️"))

        val crew = make(messenger("crew"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Climbing crew", listOf("shauna" to "Shauna", "pete" to "Pete", "marco" to "Marco"),
            messengerPerson, group = true, encrypted = true)
        // Photos sent together, as a phone sends a set: one message each, seconds apart, which the thread draws as one block with "+2" on its last tile.
        val crag = ago(hours = 20, days = 1)
        val shots = listOf(800 to 600, 540 to 720, 600 to 600, 720 to 540, 540 to 675, 800 to 450)
        shots.forEachIndexed { i, (width, height) ->
            say(crew, "Marco", crag.plusSeconds(i * 3L), null, listOf(photo("crag-${i + 1}", width, height)), reactions = when (i) { 1 -> listOf("🔥"); 3 -> listOf("😮", "🔥"); else -> emptyList() })
        }
        say(crew, "Shauna", crag.plus(Duration.ofMinutes(4)), "That last pitch!!")
        say(crew, "Shauna", ago(minutes = 41), "Gym at 6 or the crag Saturday?")
        say(crew, "Marco", ago(minutes = 39), "Crag!! Weather looks perfect")
        say(crew, "Marco", ago(minutes = 38), "I can bring the rope")
        say(crew, null, ago(minutes = 35), "Crag. I'll drive, 3 seats", reactions = listOf("👍", "🔥"), state = "delivered")
        say(crew, "Pete", ago(minutes = 12), "New shoes, who dis", listOf(photo("shoes", 540, 540, "New shoes, who dis")))
        crew.muted = true

        val dad = make(google("dad"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Dad", listOf("dad" to "Dad"), googlePerson, "SMS")
        say(dad, "Dad", ago(minutes = 54), "Call me when you're out of the meeting")
        say(dad, null, ago(minutes = 51), "Will do, around 10", state = "delivered")

        val pharmacy = make(google("pharmacy"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Corner Pharmacy", listOf("pharmacy" to "Corner Pharmacy"), googlePerson, "SMS")
        say(pharmacy, "Corner Pharmacy", ago(minutes = 58), "Your sign-in code is 482913. It expires in 10 minutes.")

        val jess = make(instagram("jess"), INSTAGRAM_ACCOUNT, INSTAGRAM_NETWORK, "Jess", listOf("jess" to "Jess"), instagramPerson)
        say(jess, null, ago(hours = 3, days = 1), "ok you have to see my new desk")
        say(jess, null, ago(hours = 3, days = 1).plusSeconds(20), null, listOf(photo("desk-1", 540, 675)))
        say(jess, null, ago(hours = 3, days = 1).plusSeconds(24), null, listOf(photo("desk-2", 540, 675)))
        say(jess, "Jess", ago(hours = 2, days = 1), null, listOf(link("Reel by @sample.studio", "instagram.com", 3, "https://www.instagram.com/reel/SampleReel1/",
            "desk tour part 2 ✨", 1080 to 1920, play = true)))
        say(jess, "Jess", ago(minutes = 104), "this is so you", listOf(link("Minimal desk setups", "instagram.com", 4)))

        val kyle = make(voice("t.+15550123"), VOICE_ACCOUNT, VOICE_NETWORK, "Kyle Brennan", listOf("kyle" to "Kyle Brennan"), voicePerson)
        say(kyle, "Kyle Brennan", ago(hours = 17, days = 1), "Missed call", type = "system", callKind = "missed")
        say(kyle, "Kyle Brennan", ago(hours = 16, minutes = 59, days = 1), "Hey, it's Kyle. The contractor can come Thursday at nine, call me back when you can.",
            listOf(voicemail("Kyle Brennan", 42)), id = HEARD_VOICEMAIL, callKind = "voicemail")
        say(kyle, null, ago(hours = 16, minutes = 35, days = 1), "Thursday at 9 works. Thanks!")

        val danielle = make(messenger("danielle"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Danielle", listOf("danielle" to "Danielle"), messengerPerson)
        say(danielle, "Danielle", ago(hours = 4, days = 2), "lol this is us", listOf(link("Sample Games on X: \"Nobody: … Me explaining the rules for 40 minutes\"", "x.com", 4,
            "https://x.com/samplegames/status/1800000000000000000", "Nobody: … Me explaining the rules for 40 minutes", 1200 to 675)))
        say(danielle, null, ago(hours = 3, minutes = 50, days = 2), "https://www.reddit.com/r/boardgames/comments/sample/what_game_finally_got_your_family_playing/",
            listOf(link("What game finally got your family playing? : r/boardgames", "reddit.com", 0,
                "https://www.reddit.com/r/boardgames/comments/sample/what_game_finally_got_your_family_playing/", "142 votes, 96 comments.")))
        say(danielle, "Danielle", ago(hours = 3, minutes = 40, days = 2), null, listOf(link("Reel by Sample Kitchen", "facebook.com", 5, "https://www.facebook.com/reel/1000000000000000",
            "Game night snack board in 3 minutes", 720 to 1280, play = true)))
        say(danielle, "Danielle", ago(hours = 3, minutes = 30, days = 2), null, listOf(link("Oak game table, seats eight", "facebook.com", 2,
            "https://www.facebook.com/marketplace/item/1000000000000000/", "", 1200 to 900, action = "View listing")))
        say(danielle, "Danielle", ago(hours = 12, days = 1), "Board games at mine Friday?")

        val tommy = make(messenger("tommy"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Tommy", listOf("tommy" to "Tommy"), messengerPerson)
        // Older history first, so paging back has something to read.
        val older = ago(days = 30)
        for (i in 0 until 120) say(tommy, if (i % 3 == 0) null else "Tommy", older.plus(Duration.ofMinutes(i * 37L)), "Older message ${i + 1} of 120")
        say(tommy, "Tommy", ago(hours = 22, days = 1), "Are you around tonight? Thinking dinner at 8")
        say(tommy, null, ago(hours = 21, days = 1), "Can't tonight, tomorrow?")
        say(tommy, "Tommy", ago(hours = 21, minutes = -3, days = 1), "Deal 🍜")

        val book = make(google("book"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Book club", listOf("deb" to "Deb", "marisol" to "Marisol", becca), googlePerson, "RCS", group = true)
        // Links as people share them, older than the book talk: a bare address is the card alone, words with one keep their bubble.
        val reel = "https://www.facebook.com/share/r/1SampleReel/"
        say(book, "Deb", ago(hours = 6, days = 4), reel, listOf(link("1.2M views · 48K reactions | Five-minute focaccia you can make tonight 🍞 #baking #focaccia | Sample Kitchen",
            "facebook.com", 3, reel, "Five-minute focaccia you can make tonight 🍞 #baking #focaccia")))
        say(book, "Marisol", ago(hours = 5, minutes = 50, days = 4), "The author interview is worth it", listOf(link("A conversation about memory and quiet lives | Sample Books",
            "youtube.com", 1, "https://www.youtube.com/watch?v=sample", "The author on writing a butler who never says what he means.", 1280 to 720)))
        say(book, "Becca", ago(hours = 5, minutes = 30, days = 4), "https://www.samplenews.example/culture/2026/10/why-book-clubs-are-back",
            listOf(link("Why book clubs are back, and what keeps them going", "samplenews.example", 5, "https://www.samplenews.example/culture/2026/10/why-book-clubs-are-back",
                "Membership is up for the third year running. Organizers say the snacks matter more than the books.", 1200 to 630)))
        say(book, "Deb", ago(hours = 5, minutes = 10, days = 4), "https://www.tiktok.com/@samplereads/video/7400000000000000000",
            listOf(link("Sample Reads on TikTok", "tiktok.com", 2, "https://www.tiktok.com/@samplereads/video/7400000000000000000", "Books that made me cry on the train 📚 #booktok", 720 to 1280)))
        say(book, "Deb", ago(hours = 4, days = 3), "Next pick: The Remains of the Day?")
        say(book, "Marisol", ago(hours = 3, minutes = 56, days = 3), "Yes please", reactions = listOf("👍"))

        val greg = make(messenger("greg"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Greg Ostrowski", listOf("greg" to "Greg Ostrowski"), messengerPerson)
        say(greg, "Greg Ostrowski", ago(hours = 5, minutes = 58, days = 3), "No rush, grabbing a table")
        say(greg, "Greg Ostrowski", ago(hours = 4, days = 3), null, listOf(voiceNote(23)))
        val gregVoice = make(voice("t.+15550142"), VOICE_ACCOUNT, VOICE_NETWORK, "Greg Ostrowski", listOf("greg" to "Greg Ostrowski"), voicePerson)
        say(gregVoice, null, ago(hours = 6, days = 3), "Running 5 min late")
        // Her work number: another person to Voice, with a number of its own, so Send using has two Google Voice rows to tell apart.
        val gregWork = make(voice("t.+15550146"), VOICE_ACCOUNT, VOICE_NETWORK, "Greg Ostrowski", listOf("greg-work" to "Greg Ostrowski"), voicePerson)
        say(gregWork, "Greg Ostrowski", ago(hours = 2, days = 5), "This is my work number, text me here during the day")

        val grandma = make(voice("t.+15550177"), VOICE_ACCOUNT, VOICE_NETWORK, "Grandma", listOf("grandma" to "Grandma"), voicePerson)
        say(grandma, "Grandma", ago(hours = 2, days = 4), "Thank you for the flowers dear, they are beautiful")
        say(grandma, null, ago(hours = 1, days = 4), "Love you Grandma ❤️")
        say(grandma, "Grandma", ago(hours = 5), "Hi sweetheart, it's Grandma. Nothing important, I just wanted to hear your voice. Call me when you can, love you.",
            listOf(voicemail("Grandma", 18)), callKind = "voicemail")
        grandma.unread = 1

        val clinic = make(voice("t.+15550188"), VOICE_ACCOUNT, VOICE_NETWORK, "Lakeside Dental", listOf("clinic" to "Lakeside Dental"), voicePerson)
        say(clinic, "Lakeside Dental", ago(hours = 3, days = 1), "Missed call", type = "system", callKind = "missed")
        say(clinic, "Lakeside Dental", ago(hours = 3, minutes = -1, days = 1),
            "Hello, this is Lakeside Dental calling to confirm your appointment on Friday at ten thirty. If you need to reschedule, please call us back before Thursday. Thank you.",
            listOf(voicemail("Lakeside Dental", 31)), callKind = "voicemail")

        val courtney = make(instagram("courtney"), INSTAGRAM_ACCOUNT, INSTAGRAM_NETWORK, "Courtney McBride", listOf("courtney" to "Courtney McBride"), instagramPerson)
        say(courtney, "Courtney McBride", ago(days = 8), "did you finish the show")
        say(courtney, null, ago(days = 8, minutes = -20), "haha same")
        // Three sent together and read, the newest thing in the conversation: the block carries the receipt in its corner.
        val trip = ago(hours = 2, days = 2)
        say(courtney, null, trip, null, listOf(photo("trip-1", 720, 540)))
        say(courtney, null, trip.plusSeconds(4), null, listOf(photo("trip-2", 540, 720)))
        say(courtney, null, trip.plusSeconds(8), null, listOf(photo("trip-3", 600, 600)))

        val landlord = make(google("landlord"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Old landlord", listOf("landlord" to "Old landlord"), googlePerson, "SMS")
        say(landlord, "Old landlord", ago(days = 40), "Deposit is on its way back to you.")
        landlord.archived = true
    }

    companion object {
        const val GOOGLE_ACCOUNT = "google-direct:paired"
        const val MESSENGER_ACCOUNT = "messenger:me"
        const val INSTAGRAM_KEY = "sample"
        const val INSTAGRAM_ACCOUNT = "instagram:$INSTAGRAM_KEY:account"
        const val VOICE_KEY = "5a4d91e0c3b2f817"
        const val VOICE_ACCOUNT = "gvoice:$VOICE_KEY"
        const val GOOGLE_NETWORK = "Google Messages"
        const val MESSENGER_NETWORK = "Messenger"
        const val INSTAGRAM_NETWORK = "Instagram"
        const val VOICE_NETWORK = "Google Voice"


        fun google(id: String) = "google-direct:$id"
        fun messenger(id: String) = "messenger:$id"
        fun instagram(id: String) = "instagram:$INSTAGRAM_KEY:chat:$id"
        fun voice(id: String) = "gvoice:$VOICE_KEY:$id"

        /** The voicemail the demo treats as already played. */
        val HEARD_VOICEMAIL = voice("vm-kyle")

        /** The conversations a merge joins (Becca, Greg), and their titles. Greg texts from two numbers on the one Voice account. */
        val MERGES = listOf(
            "Becca" to listOf(google("becca"), instagram("becca")),
            "Greg Ostrowski" to listOf(messenger("greg"), voice("t.+15550142"), voice("t.+15550146")),
        )

        /** The labels, their colours and the conversations that wear them. */
        val LABELS = listOf(
            Triple("Family", "blue", listOf(google("becca"), instagram("becca"), google("dad"), voice("t.+15550177"))),
            Triple("Friends", "green", listOf(messenger("tommy"), google("book"))),
            Triple("Work", "orange", listOf(voice("t.+15550123"), messenger("greg"), voice("t.+15550142"))),
            Triple("Climbing", "teal", listOf(messenger("crew"))),
        )

        /** Danielle's unsent words. */
        val DRAFT = messenger("danielle") to "Sounds good, I'll bring the"
        /** The birthday message kept for Tommy, sent at eight tonight (tomorrow once eight has passed). */
        val SCHEDULED = messenger("tommy") to "Happy birthday Tommy! 🎂"
        /** Book club, with a reminder set for tomorrow morning. */
        val SNOOZED = google("book")

        /** A .NET UTC tick count, as the services' sort keys are written. */
        fun sortKey(at: Instant): String = ((at.epochSecond + 62_135_596_800L) * 10_000_000L + at.nano / 100).toString().padStart(19, '0')

        // A number in the range kept for fiction (555-0100 to 555-0199), the same for a person every run.
        private fun fictionalNumber(key: String): String {
            var hash = 0
            for (c in key) hash = hash * 31 + c.code
            return "+131255501" + Math.floorMod(hash, 100).toString().padStart(2, '0')
        }
    }
}
