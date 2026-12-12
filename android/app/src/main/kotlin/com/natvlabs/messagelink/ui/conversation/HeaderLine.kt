package com.natvlabs.messagelink.ui.conversation

import android.telephony.PhoneNumberUtils
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.platform.LocalViewConfiguration
import androidx.compose.ui.platform.ViewConfiguration
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.DpSize
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.live.MergeSuggestions
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.ui.theme.Symbols
import java.util.Locale

// The bar's second line (the PC's ConversationHeaderText): the person's number, and for a merge how many conversations it
// links.

/**
 * A group's size, you among them, as the PC says it (its people's first names would repeat the title, and a member saved by
 * no name would show as "(555)"); otherwise the person's number, an RCS conversation's first, and how many more there are;
 * with no number, their Instagram name; with neither, the service (one conversation) or its services (a merged one: the
 * badge beside it already says how many it links). A number that already is the title is not said twice. Beside the link
 * count (a merge of more than one), the first number stands alone: "+1 number" is cut short there, and would be a second
 * count beside the link's. Details lists them all.
 */
fun headerLine(chat: Chat): String {
    if (chat.group) return "${chat.people.size + 1} people"
    val numbers = (chat.members
        .sortedBy { m -> when { m.service == Service.GoogleMessages && m.route == Route.Rcs -> 0; m.service == Service.GoogleMessages -> 1; m.service == Service.GoogleVoice -> 2; else -> 3 } } + chat.callOnly)
        .mapNotNull { it.phone?.takeIf(String::isNotBlank) }
        .distinctBy { MergeSuggestions.phoneKey(it) ?: it }
    val titleKey = MergeSuggestions.phoneKey(chat.title)
    val linkCounted = chat.merged && linkedCount(chat) > 1
    return when {
        numbers.isNotEmpty() && !(numbers.size == 1 && titleKey != null && titleKey == MergeSuggestions.phoneKey(numbers[0])) ->
            phoneText(numbers[0]) + when (val more = numbers.size - 1) { 0 -> ""; else -> if (linkCounted) "" else if (more == 1) " +1 number" else " +$more numbers" }
        else -> chat.members.firstNotNullOfOrNull { it.instagramName }?.let { "@$it" }
            ?: if (chat.merged) (chat.members + chat.callOnly).map { it.service.title }.distinct().joinToString(" · ") else chat.members.first().routeName()
    }
}

/** As the person's own phone writes it. */
internal fun phoneText(number: String): String = PhoneNumberUtils.formatNumber(number, Locale.getDefault().country) ?: number

/** A press that stops at its own edges. Compose stretches a small one to 48dp, which here would take the name above it, whose press opens the details. */
@Composable
fun ExactPress(content: @Composable () -> Unit) {
    val base = LocalViewConfiguration.current
    val exact = remember(base) { object : ViewConfiguration by base { override val minimumTouchTargetSize: DpSize get() = DpSize.Zero } }
    CompositionLocalProvider(LocalViewConfiguration provides exact, content = content)
}

/**
 * How many conversations a merge links, counted as Details lists them: each route, and each number only called on. Call records at a number the person
 * also texts from are already folded into that conversation, so a text and its calls count once (the PC's LinkedKey folds them too, though it keys a
 * Voice person by account and this does not).
 */
fun linkedCount(chat: Chat): Int = chat.members.size + chat.callOnly.size

/**
 * A merged conversation's mark beside the number: the link glyph and how many conversations it links, not its list of
 * services, which Details already lists. The link is the mark a merged avatar wears, so one idea has one symbol, and the
 * Merge glyph stays on the merge actions. The number's grey. Its press opens the details, as the name's does; kept to its
 * own edges so it does not take the name's.
 */
@Composable
fun LinkedBadge(count: Int, onDetails: () -> Unit) {
    val words = if (count == 1) "1 linked conversation" else "$count linked conversations"
    val ink = MaterialTheme.colorScheme.onSurfaceVariant
    ExactPress {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            modifier = Modifier.clip(CircleShape).clickable(onClickLabel = "Show details", onClick = onDetails)
                .semantics(mergeDescendants = true) { contentDescription = words }.padding(horizontal = 4.dp).testTag("bar.linked"),
        ) {
            // A thin, wide mark reads lighter than the digits at one size, so it is a step larger.
            Icon(Symbols.Link, null, Modifier.size(16.dp), ink)
            Spacer(Modifier.width(3.dp))
            Text("$count", style = MaterialTheme.typography.bodySmall, color = ink, modifier = Modifier.clearAndSetSemantics { })
        }
    }
}
