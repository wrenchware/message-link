package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.protocol.ChatSummary

enum class MergeMatch(val reason: String) { SamePhone("Same phone number"), SameName("Same name"), SimilarName("Similar name") }
/** A conversation the merge picker offers: as the list draws it, the server's row it was made from (for [MergeSuggestions.phonesCaution]), and why it is suggested. */
data class MergeOption(val chat: Chat, val summary: ChatSummary, val reason: String? = null)
/** What the merge picker offers for one conversation: what is together already ([merge], held against what is chosen), and the options. */
data class MergeChoices(val merge: List<ChatSummary>, val options: List<MergeOption>)

/**
 * Hints only, from already known rows; never select a hint for the user. The rule's cases are the table in
 * tests/MessageLink.ContractTests/Fixtures/merge-suggestion-cases.json, which MergeSuggestionsTest and the PC's harness both hold to.
 */
object MergeSuggestions {
    data class Suggestion(val chat: ChatSummary, val kind: MergeMatch, val score: Int)
    private val honorifics = setOf("mr", "mrs", "ms", "dr", "jr", "sr", "ii", "iii")

    /**
     * What the picker offers: the rows the inbox has, then the server's saved Google Messages rows ([saved], accounts.google.knownConversations, which can be
     * older than the loaded list). A loaded row is the current copy of one also saved; offering a saved row never opens its history, starts a conversation or
     * marks it read.
     */
    fun candidates(anchor: List<ChatSummary>, loaded: Collection<ChatSummary>, merged: Set<String>, saved: Collection<ChatSummary> = emptyList()): List<ChatSummary> =
        (loaded + saved).distinctBy { it.id }.filter { c -> anchor.none { it.id == c.id } && MergeEdits.canMerge(c) && c.id !in merged &&
            anchor.none { MergeEdits.sameVoicePerson(it, c) || MergeEdits.sameVoicePerson(c, it) } }
        .groupBy { c -> if (MergeEdits.isCall(c)) "calls:${c.accountId}\n" + c.participants.filter { it.isSelf != true }.map { it.id }.sorted().joinToString("\n") else c.id }
        .values.map { rows -> rows.maxBy { it.lastActivity ?: java.time.Instant.EPOCH } }

    fun find(anchor: List<ChatSummary>, candidates: List<ChatSummary>): List<Suggestion> {
        val phones = anchor.flatMap(::phones).toSet()
        val names = anchor.flatMap(::names)
        val routes = anchor.map { it.network to it.accountId }.toSet()
        return candidates.mapNotNull { c ->
            if (phones(c).any { it in phones }) Suggestion(c, MergeMatch.SamePhone, 100)
            else if ((c.network to c.accountId) in routes) null
            else names.flatMap { a -> names(c).map { b -> score(a, b) } }.maxByOrNull { it.second }
                ?.takeIf { it.second >= 55 }?.let { Suggestion(c, it.first, it.second) }
        }.sortedWith(compareByDescending<Suggestion> { it.score }.thenByDescending { it.chat.lastActivity }.thenBy { it.chat.id }).take(5)
    }

    /**
     * Whether the picker cautions that the chosen conversations have different phone numbers: something in [chosen] carries a number the service gave, and
     * another conversation in [merge] or [chosen] carries numbers it shares none of. [merge] is what is together already (the starting conversation, or the
     * merge being added to); pairs within it never count, so a merge made across two numbers does not caution against every addition. The PC's
     * MergeSuggestions.PhonesCaution owns the same rule.
     */
    fun phonesCaution(merge: List<ChatSummary>, chosen: List<ChatSummary>): Boolean {
        val newcomers = chosen.map { it.id }.toSet()
        val numbered = (merge + chosen).distinctBy { it.id }.map { it.id to phones(it) }.filter { it.second.isNotEmpty() }
        return numbered.any { (id, mine) -> id in newcomers && numbered.any { (other, theirs) -> other != id && mine.none { it in theirs } } }
    }

    fun phoneKey(value: String?): String? = value?.filter(Char::isDigit)?.takeIf { it.length >= 7 }?.takeLast(10)
    internal fun others(chat: ChatSummary) = chat.participants.filter { it.isSelf != true &&
        (!chat.network.equals("Google Messages", true) || !it.phone.isNullOrBlank()) }
    private fun phones(chat: ChatSummary) = others(chat).mapNotNull { phoneKey(it.phone) }.distinct()
    private fun names(chat: ChatSummary) = (listOf(chat.title) + others(chat).map { it.displayName }).map(::tokens).filter { it.isNotEmpty() }.distinct()

    fun tokens(name: String): List<String> {
        var depth = 0
        val plain = buildString {
            name.forEach { c -> when (c) {
                '(', '[' -> depth++
                ')', ']' -> if (depth > 0) depth--
                else -> if (depth == 0) append(c)
            } }
        }
        return SearchText.words(plain).filter { !it.all(Char::isDigit) && it !in honorifics }
    }

    private fun score(a: List<String>, b: List<String>): Pair<MergeMatch, Int> {
        if ((a.size >= 2 || b.size >= 2) && a.joinToString("") == b.joinToString("")) return MergeMatch.SameName to 90
        if (a.size >= 2 && b.size >= 2) {
            if (!sameGiven(a.first(), b.first())) return MergeMatch.SimilarName to 0
            if (a.last() == b.last()) return MergeMatch.SimilarName to 80
            if (a.last().length >= 5 && b.last().length >= 5 && oneEdit(a.last(), b.last())) return MergeMatch.SimilarName to 60
            return MergeMatch.SimilarName to 0
        }
        if (a.size == 1 && b.size == 1) return MergeMatch.SameName to if (a[0].length >= 3 && a[0] == b[0]) 70 else 0
        val (single, full) = if (a.size == 1) a[0] to b else b[0] to a
        return MergeMatch.SimilarName to if (single.length >= 3 && full[0].length >= 3 && sameGiven(single, full[0])) 55 else 0
    }

    private fun sameGiven(a: String, b: String) = a == b || nicknameFamilies.any { a in it && b in it }
    private fun oneEdit(a: String, b: String): Boolean {
        if (a == b) return true
        if (kotlin.math.abs(a.length - b.length) > 1) return false
        var i = 0
        while (i < minOf(a.length, b.length) && a[i] == b[i]) i++
        return if (a.length == b.length) a.drop(i + 1) == b.drop(i + 1) ||
            i + 1 < a.length && a[i] == b[i + 1] && a[i + 1] == b[i] && a.drop(i + 2) == b.drop(i + 2)
        else if (a.length > b.length) a.drop(i + 1) == b.drop(i) else a.drop(i) == b.drop(i + 1)
    }

    // The table's givenNames, as the PC's MergeSuggestions.Nicknames.cs are; overlapping short forms do not equate their full names.
    internal val nicknameFamilies: List<Set<String>> = listOf(
        setOf("james", "jim", "jimmy", "jamie", "jimbo"),
        setOf("robert", "rob", "robbie", "bob", "bobby", "bert", "robby"),
        setOf("william", "will", "bill", "billy", "liam", "willie", "willy"),
        setOf("elizabeth", "liz", "lizzie", "beth", "betty", "eliza", "libby", "lisa", "betsy"),
        setOf("katherine", "catherine", "kathryn", "kate", "katie", "kathy", "cathy", "kat", "kay"),
        setOf("michael", "mike", "mikey", "mick", "mickey"),
        setOf("margaret", "maggie", "meg", "peggy", "marge", "greta"),
        setOf("richard", "rick", "ricky", "rich", "dick", "richie"),
        setOf("joseph", "joe", "joey"),
        setOf("thomas", "tom", "tommy"),
        setOf("jonathan", "john", "jon", "johnny", "jack"),
        setOf("christopher", "chris", "kit", "topher"),
        setOf("christine", "christina", "chris", "chrissy", "tina", "kristin", "kristen"),
        setOf("alexander", "alex", "al", "xander", "sasha", "lex"),
        setOf("alexandra", "alex", "alexa", "lexi", "sandra", "sasha"),
        setOf("samuel", "sam", "sammy"),
        setOf("samantha", "sam", "sammy"),
        setOf("patrick", "pat", "paddy"),
        setOf("patricia", "pat", "patty", "trish", "tricia"),
        setOf("edward", "ed", "eddie", "ted", "teddy", "ned"),
        setOf("theodore", "ted", "teddy", "theo"),
        setOf("harold", "harry", "hal"),
        setOf("henry", "harry", "hank", "hal"),
        setOf("daniel", "dan", "danny"),
        setOf("david", "dave", "davey"),
        setOf("matthew", "matt", "matty"),
        setOf("andrew", "andy", "drew"),
        setOf("anthony", "tony"),
        setOf("benjamin", "ben", "benny", "benji"),
        setOf("nicholas", "nick", "nicky", "nico"),
        setOf("nicole", "nicky", "nikki", "nic"),
        setOf("steven", "stephen", "steve", "stevie"),
        setOf("stephanie", "steph", "stephie"),
        setOf("charles", "charlie", "chuck", "chas"),
        setOf("charlotte", "charlie", "lottie"),
        setOf("jennifer", "jen", "jenny", "jenn"),
        setOf("jessica", "jess", "jessie"),
        setOf("rebecca", "becky", "becca", "bec"),
        setOf("deborah", "debra", "deb", "debbie"),
        setOf("susan", "sue", "susie", "suzy"),
        setOf("victoria", "vicky", "tori", "vic"),
        setOf("gregory", "greg"),
        setOf("jeffrey", "geoffrey", "jeff", "geoff"),
        setOf("kenneth", "ken", "kenny"),
        setOf("ronald", "ron", "ronnie"),
        setOf("donald", "don", "donny"),
        setOf("timothy", "tim", "timmy"),
        setOf("peter", "pete"),
        setOf("philip", "phillip", "phil"),
        setOf("raymond", "ray"),
        setOf("lawrence", "laurence", "larry"),
        setOf("gerald", "gerry", "jerry"),
        setOf("jeremy", "jerry"),
        setOf("frederick", "fred", "freddie", "freddy"),
        setOf("francis", "frank", "frankie", "fran"),
        setOf("frances", "fran", "frannie", "francie"),
        setOf("zachary", "zach", "zack"),
        setOf("joshua", "josh"),
        setOf("jacob", "jake"),
        setOf("nathaniel", "nathan", "nate", "nat"),
        setOf("abigail", "abby", "abbie"),
        setOf("amanda", "mandy", "manda"),
        setOf("barbara", "barb", "barbie"),
        setOf("dorothy", "dot", "dottie", "dolly"),
        setOf("kimberly", "kim"),
        setOf("megan", "meg"),
        setOf("pamela", "pam"),
        setOf("sandra", "sandy"),
        setOf("cynthia", "cindy"),
        setOf("judith", "judy", "jude"),
        setOf("douglas", "doug"),
        setOf("leonard", "leo", "len", "lenny"),
        setOf("walter", "walt", "wally"),
        setOf("albert", "al", "bert", "bertie"),
        setOf("gabriel", "gabe"),
        setOf("gabrielle", "gabby", "gabi"),
        setOf("madeline", "madeleine", "maddie", "maddy"),
        setOf("benedict", "ben"),
    )
}
