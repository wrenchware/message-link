package com.wrenchware.messages.sample

import com.wrenchware.messages.protocol.ChatCapabilities
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.MessageAttachment
import com.wrenchware.messages.protocol.MessageDelivery
import com.wrenchware.messages.protocol.MessageReaction
import com.wrenchware.messages.protocol.ServiceMute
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
                // A face for some people, so the list draws pictures as well as initials; a number only where the service has one, in the range kept for fiction.
                ChatParticipant(personId(key), name, avatarUrl = if (key in FACES) SampleMedia.FACE + key else null,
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

        fun photo(art: Int, width: Int, height: Int, caption: String? = null) = MessageAttachment(type = "img", mimeType = "image/png",
            id = SampleMedia.pictureId(art, width, height), width = width.toDouble(), height = height.toDouble(), caption = caption)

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

        val maya = "maya" to "Maya Chen"
        val googlePerson = { k: String -> google("person:$k") }
        val messengerPerson = { k: String -> messenger("person:$k") }
        val instagramPerson = { k: String -> "instagram:$INSTAGRAM_KEY:user:$k" }
        val voicePerson = { k: String -> voice("person:$k") }

        val mayaChat = make(google("maya"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Maya Chen", listOf(maya), googlePerson, "RCS")
        say(mayaChat, "Maya Chen", ago(hours = 14, days = 1), "Are you still coming Saturday?")
        say(mayaChat, "Maya Chen", ago(hours = 14, minutes = -1, days = 1), "RCS chat with Maya", type = "system")
        say(mayaChat, null, ago(hours = 14, minutes = -2, days = 1), "Wouldn't miss it")
        say(mayaChat, null, ago(hours = 14, minutes = -2, days = 1).plusSeconds(5), "Should I bring anything?")
        say(mayaChat, "Maya Chen", ago(minutes = 97), "Mom's garden is going wild", listOf(photo(1, 1600, 1200, "Mom's garden is going wild")))
        say(mayaChat, "Maya Chen", ago(minutes = 96), "She wants you to take the tomatoes home", reactions = listOf("😂"))
        say(mayaChat, "Maya Chen", ago(minutes = 3), "You're the best")
        say(mayaChat, "Maya Chen", ago(minutes = 2), "Can you pick up Grandma on the way?")
        mayaChat.unread = 2

        val mayaInstagram = make(instagram("maya"), INSTAGRAM_ACCOUNT, INSTAGRAM_NETWORK, "Maya Chen", listOf(maya), instagramPerson)
        say(mayaInstagram, "Maya Chen", ago(hours = 13, minutes = 52, days = 1), "Look at this place 😍", listOf(link("The Lantern Room", "instagram.com", 2)),
            id = instagram("maya") + ":link")
        say(mayaInstagram, null, ago(minutes = 24), "Booked it for 7", replyTo = instagram("maya") + ":link", reactions = listOf("❤️"))

        val crew = make(messenger("crew"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Climbing crew", listOf("tess" to "Tess Morgan", "ravi" to "Ravi Shah", "kim" to "Kim Lee"),
            messengerPerson, group = true, encrypted = true)
        // Photos sent together, as a phone sends a set: one message each, seconds apart, which the thread draws as one block with "+2" on its last tile.
        val crag = ago(hours = 20, days = 1)
        val shots = listOf(1600 to 1200, 1080 to 1440, 1200 to 1200, 1440 to 1080, 1080 to 1350, 1600 to 900)
        shots.forEachIndexed { i, (width, height) ->
            say(crew, "Kim Lee", crag.plusSeconds(i * 3L), null, listOf(photo(i, width, height)), reactions = when (i) { 1 -> listOf("🔥"); 3 -> listOf("😮", "🔥"); else -> emptyList() })
        }
        say(crew, "Tess Morgan", crag.plus(Duration.ofMinutes(4)), "That last pitch!!")
        say(crew, "Tess Morgan", ago(minutes = 41), "Gym at 6 or the crag Saturday?")
        say(crew, "Kim Lee", ago(minutes = 39), "Crag!! Weather looks perfect")
        say(crew, "Kim Lee", ago(minutes = 38), "I can bring the rope")
        say(crew, null, ago(minutes = 35), "Crag. I'll drive, 3 seats", reactions = listOf("👍", "🔥"), state = "delivered")
        say(crew, "Ravi Shah", ago(minutes = 12), "New shoes, who dis", listOf(photo(3, 1080, 1080, "New shoes, who dis")))
        crew.muted = true

        val dad = make(google("dad"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Dad", listOf("dad" to "Dad"), googlePerson, "SMS")
        say(dad, "Dad", ago(minutes = 54), "Call me when you're out of the meeting")
        say(dad, null, ago(minutes = 51), "Will do, around 10", state = "delivered")

        val pharmacy = make(google("pharmacy"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Corner Pharmacy", listOf("pharmacy" to "Corner Pharmacy"), googlePerson, "SMS")
        say(pharmacy, "Corner Pharmacy", ago(minutes = 58), "Your sign-in code is 482913. It expires in 10 minutes.")
        pharmacy.unread = 1

        val priya = make(instagram("priya"), INSTAGRAM_ACCOUNT, INSTAGRAM_NETWORK, "Priya Raman", listOf("priya" to "Priya Raman"), instagramPerson)
        say(priya, null, ago(hours = 3, days = 1), "ok you have to see my new desk")
        say(priya, null, ago(hours = 3, days = 1).plusSeconds(20), null, listOf(photo(4, 1080, 1350)))
        say(priya, null, ago(hours = 3, days = 1).plusSeconds(24), null, listOf(photo(1, 1080, 1350)))
        say(priya, "Priya Raman", ago(hours = 2, days = 1), null, listOf(link("Reel by @sample.studio", "instagram.com", 3, "https://www.instagram.com/reel/SampleReel1/",
            "desk tour part 2 ✨", 1080 to 1920, play = true)))
        say(priya, "Priya Raman", ago(minutes = 104), "this is so you", listOf(link("Minimal desk setups", "instagram.com", 4)))
        priya.unread = 1

        val jordan = make(voice("t.+15550123"), VOICE_ACCOUNT, VOICE_NETWORK, "Jordan Ellis", listOf("jordan" to "Jordan Ellis"), voicePerson)
        say(jordan, "Jordan Ellis", ago(hours = 17, days = 1), "Missed call", type = "system", callKind = "missed")
        say(jordan, "Jordan Ellis", ago(hours = 16, minutes = 59, days = 1), "Hey, it's Jordan. The contractor can come Thursday at nine, call me back when you can.",
            listOf(voicemail("Jordan Ellis", 42)), id = HEARD_VOICEMAIL, callKind = "voicemail")
        say(jordan, null, ago(hours = 16, minutes = 35, days = 1), "Thursday at 9 works. Thanks!")

        val sam = make(messenger("sam"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Sam Okafor", listOf("sam" to "Sam Okafor"), messengerPerson)
        say(sam, "Sam Okafor", ago(hours = 4, days = 2), "lol this is us", listOf(link("Sample Games on X: \"Nobody: … Me explaining the rules for 40 minutes\"", "x.com", 4,
            "https://x.com/samplegames/status/1800000000000000000", "Nobody: … Me explaining the rules for 40 minutes", 1200 to 675)))
        say(sam, null, ago(hours = 3, minutes = 50, days = 2), "https://www.reddit.com/r/boardgames/comments/sample/what_game_finally_got_your_family_playing/",
            listOf(link("What game finally got your family playing? : r/boardgames", "reddit.com", 0,
                "https://www.reddit.com/r/boardgames/comments/sample/what_game_finally_got_your_family_playing/", "142 votes, 96 comments.")))
        say(sam, "Sam Okafor", ago(hours = 3, minutes = 40, days = 2), null, listOf(link("Reel by Sample Kitchen", "facebook.com", 5, "https://www.facebook.com/reel/1000000000000000",
            "Game night snack board in 3 minutes", 720 to 1280, play = true)))
        say(sam, "Sam Okafor", ago(hours = 3, minutes = 30, days = 2), null, listOf(link("Oak game table, seats eight", "facebook.com", 2,
            "https://www.facebook.com/marketplace/item/1000000000000000/", "", 1200 to 900, action = "View listing")))
        say(sam, "Sam Okafor", ago(hours = 12, days = 1), "Board games at mine Friday?")

        val leo = make(messenger("leo"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Leo Park", listOf("leo" to "Leo Park"), messengerPerson)
        // Older history first, so paging back has something to read.
        val older = ago(days = 30)
        for (i in 0 until 120) say(leo, if (i % 3 == 0) null else "Leo Park", older.plus(Duration.ofMinutes(i * 37L)), "Older message ${i + 1} of 120")
        say(leo, "Leo Park", ago(hours = 22, days = 1), "Are you around tonight? Thinking dinner at 8")
        say(leo, null, ago(hours = 21, days = 1), "Can't tonight, tomorrow?")
        say(leo, "Leo Park", ago(hours = 21, minutes = -3, days = 1), "Deal 🍜")

        val book = make(google("book"), GOOGLE_ACCOUNT, GOOGLE_NETWORK, "Book club", listOf("hannah" to "Hannah Wu", "omar" to "Omar Haddad", maya), googlePerson, "RCS", group = true)
        // Links as people share them, older than the book talk: a bare address is the card alone, words with one keep their bubble.
        val reel = "https://www.facebook.com/share/r/1SampleReel/"
        say(book, "Hannah Wu", ago(hours = 6, days = 4), reel, listOf(link("1.2M views · 48K reactions | Five-minute focaccia you can make tonight 🍞 #baking #focaccia | Sample Kitchen",
            "facebook.com", 3, reel, "Five-minute focaccia you can make tonight 🍞 #baking #focaccia")))
        say(book, "Omar Haddad", ago(hours = 5, minutes = 50, days = 4), "The author interview is worth it", listOf(link("A conversation about memory and quiet lives | Sample Books",
            "youtube.com", 1, "https://www.youtube.com/watch?v=sample", "The author on writing a butler who never says what he means.", 1280 to 720)))
        say(book, "Maya Chen", ago(hours = 5, minutes = 30, days = 4), "https://www.samplenews.example/culture/2026/10/why-book-clubs-are-back",
            listOf(link("Why book clubs are back, and what keeps them going", "samplenews.example", 5, "https://www.samplenews.example/culture/2026/10/why-book-clubs-are-back",
                "Membership is up for the third year running. Organizers say the snacks matter more than the books.", 1200 to 630)))
        say(book, "Hannah Wu", ago(hours = 5, minutes = 10, days = 4), "https://www.tiktok.com/@samplereads/video/7400000000000000000",
            listOf(link("Sample Reads on TikTok", "tiktok.com", 2, "https://www.tiktok.com/@samplereads/video/7400000000000000000", "Books that made me cry on the train 📚 #booktok", 720 to 1280)))
        say(book, "Hannah Wu", ago(hours = 4, days = 3), "Next pick: The Remains of the Day?")
        say(book, "Omar Haddad", ago(hours = 3, minutes = 56, days = 3), "Yes please", reactions = listOf("👍"))

        val nina = make(messenger("nina"), MESSENGER_ACCOUNT, MESSENGER_NETWORK, "Nina Alvarez", listOf("nina" to "Nina Alvarez"), messengerPerson)
        say(nina, "Nina Alvarez", ago(hours = 5, minutes = 58, days = 3), "No rush, grabbing a table")
        say(nina, "Nina Alvarez", ago(hours = 4, days = 3), null, listOf(voiceNote(23)))
        val ninaVoice = make(voice("t.+15550142"), VOICE_ACCOUNT, VOICE_NETWORK, "Nina Alvarez", listOf("nina" to "Nina Alvarez"), voicePerson)
        say(ninaVoice, null, ago(hours = 6, days = 3), "Running 5 min late")
        // Her work number: another person to Voice, with a number of its own, so Send using has two Google Voice rows to tell apart.
        val ninaWork = make(voice("t.+15550146"), VOICE_ACCOUNT, VOICE_NETWORK, "Nina Alvarez", listOf("nina-work" to "Nina Alvarez"), voicePerson)
        say(ninaWork, "Nina Alvarez", ago(hours = 2, days = 5), "This is my work number, text me here during the day")

        val grandma = make(voice("t.+15550177"), VOICE_ACCOUNT, VOICE_NETWORK, "Grandma", listOf("grandma" to "Grandma"), voicePerson)
        say(grandma, "Grandma", ago(hours = 2, days = 4), "Thank you for the flowers dear, they are beautiful")
        say(grandma, null, ago(hours = 1, days = 4), "Love you Grandma ❤️")
        say(grandma, "Grandma", ago(hours = 5), "Hi sweetheart, it's Grandma. Nothing important, I just wanted to hear your voice. Call me when you can, love you.",
            listOf(voicemail("Grandma", 18)), callKind = "voicemail")
        grandma.unread = 1

        val clinic = make(voice("t.+15550188"), VOICE_ACCOUNT, VOICE_NETWORK, "Dr. Patel's office", listOf("clinic" to "Dr. Patel's office"), voicePerson)
        say(clinic, "Dr. Patel's office", ago(hours = 3, days = 1), "Missed call", type = "system", callKind = "missed")
        say(clinic, "Dr. Patel's office", ago(hours = 3, minutes = -1, days = 1),
            "Hello, this is Dr. Patel's office calling to confirm your appointment on Friday at ten thirty. If you need to reschedule, please call us back before Thursday. Thank you.",
            listOf(voicemail("Dr. Patel's office", 31)), callKind = "voicemail")

        val alex = make(instagram("alex"), INSTAGRAM_ACCOUNT, INSTAGRAM_NETWORK, "Alex Rivera", listOf("alex" to "Alex Rivera"), instagramPerson)
        say(alex, "Alex Rivera", ago(days = 8), "did you finish the show")
        say(alex, null, ago(days = 8, minutes = -20), "haha same")
        // Three sent together and read, the newest thing in the conversation: the block carries the receipt in its corner.
        val trip = ago(hours = 2, days = 2)
        say(alex, null, trip, null, listOf(photo(2, 1440, 1080)))
        say(alex, null, trip.plusSeconds(4), null, listOf(photo(3, 1080, 1440)))
        say(alex, null, trip.plusSeconds(8), null, listOf(photo(5, 1200, 1200)))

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

        private val FACES = setOf("maya", "priya", "leo", "nina", "sam")

        fun google(id: String) = "google-direct:$id"
        fun messenger(id: String) = "messenger:$id"
        fun instagram(id: String) = "instagram:$INSTAGRAM_KEY:chat:$id"
        fun voice(id: String) = "gvoice:$VOICE_KEY:$id"

        /** The voicemail the demo treats as already played. */
        val HEARD_VOICEMAIL = voice("vm-jordan")

        /** The conversations a merge joins (Maya, Nina), and their titles. Nina texts from two numbers on the one Voice account. */
        val MERGES = listOf(
            "Maya Chen" to listOf(google("maya"), instagram("maya")),
            "Nina Alvarez" to listOf(messenger("nina"), voice("t.+15550142"), voice("t.+15550146")),
        )

        /** The labels, their colours and the conversations that wear them. */
        val LABELS = listOf(
            Triple("Family", "blue", listOf(google("maya"), instagram("maya"), google("dad"), voice("t.+15550177"))),
            Triple("Friends", "green", listOf(messenger("leo"), google("book"))),
            Triple("Work", "orange", listOf(voice("t.+15550123"), messenger("nina"), voice("t.+15550142"))),
            Triple("Climbing", "teal", listOf(messenger("crew"))),
        )

        /** Sam's unsent words. */
        val DRAFT = messenger("sam") to "Sounds good, I'll bring the"
        /** The birthday message kept for Leo, sent at eight tonight (tomorrow once eight has passed). */
        val SCHEDULED = messenger("leo") to "Happy birthday Leo! 🎂"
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
