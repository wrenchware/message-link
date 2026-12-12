package com.natvlabs.messagelink.ui.voicemail

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.animation.animateContentSize
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.runtime.remember
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.ui.common.LocalRecordings
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.conversation.callWays
import com.natvlabs.messagelink.ui.conversation.place
import com.natvlabs.messagelink.ui.conversation.rememberPlaceCall
import com.natvlabs.messagelink.ui.common.dayName
import com.natvlabs.messagelink.ui.common.relativeTime
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * Every voicemail on one screen, newest first and grouped by day: who called and when, the transcript in full-size
 * text, and the player. The same voicemails stay in their conversations; this is a second way in.
 */
@Composable
fun VoicemailList(store: InboxStore, onOpen: (String) -> Unit, modifier: Modifier = Modifier) {
    val matcher = com.natvlabs.messagelink.live.SearchText.Matcher(store.query.trim())
    val voicemails = store.voicemails().filter { (chat, message) ->
        (store.service == null || store.service == message.service) &&
            (store.query.isBlank() || matcher.names(chat) || matcher.matches(listOf(com.natvlabs.messagelink.live.SearchText.text(message.body))))
    }
    LazyColumn(
        modifier = modifier.fillMaxSize(),
        contentPadding = PaddingValues(start = Grid.margin, end = Grid.margin, bottom = 88.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        voicemails.groupBy { it.second.time.toLocalDate() }.forEach { (day, group) ->
            item(key = "day-$day") {
                Text(
                    dayName(day, com.natvlabs.messagelink.ui.common.LocalMinute.current.toLocalDate()),
                    style = MaterialTheme.typography.titleSmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(top = 8.dp, bottom = 4.dp),
                )
            }
            items(group, key = { it.second.id }) { (chat, message) ->
                VoicemailCard(chat, message, heard = !store.isNewVoicemail(chat, message), onPlay = { store.markHeard(message.id) }, onOpen = { onOpen(chat.id) },
                    modifier = Modifier.animateItem())
            }
        }
    }
}

@Composable
private fun VoicemailCard(chat: Chat, message: Message, heard: Boolean, onPlay: () -> Unit, onOpen: () -> Unit, modifier: Modifier = Modifier) {
    val call = message.body as Body.Call
    val p = Playbacks.of(message.id, secondsOf(call.detail), recordingOf(call.media, LocalRecordings.current))
    LaunchedEffect(message.id) { Playbacks.prepare(p, call.media?.key) }
    var expanded by rememberSaveable(message.id) { mutableStateOf(false) }
    val colours = MaterialTheme.colorScheme
    val card = colours.surfaceContainerLow
    Surface(color = card, shape = RoundedCornerShape(24.dp), modifier = modifier.fillMaxWidth().testTag("voicemail")) {
        Column(Modifier.padding(Grid.margin).animateContentSize(MaterialTheme.motionScheme.defaultSpatialSpec())) {
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.clip(RoundedCornerShape(12.dp)).clickable(onClick = onOpen)) {
                ChatAvatar(chat, Grid.avatar, ring = card)
                Spacer(Modifier.width(16.dp))
                Column(Modifier.weight(1f)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(
                            chat.title, style = MaterialTheme.typography.titleMedium,
                            fontWeight = if (heard) FontWeight.Medium else FontWeight.Bold, maxLines = 1,
                            modifier = Modifier.weight(1f),
                        )
                        Text(
                            relativeTime(message.time, com.natvlabs.messagelink.ui.common.LocalMinute.current), style = MaterialTheme.typography.labelMedium,
                            color = if (heard) colours.onSurfaceVariant else colours.primary,
                        )
                    }
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(top = 2.dp)) {
                        if (!heard) {
                            Text(
                                "New", style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.Bold,
                                color = colours.onPrimary,
                                modifier = Modifier.clip(CircleShape).background(colours.primary).padding(horizontal = 8.dp, vertical = 1.dp),
                            )
                            Spacer(Modifier.width(8.dp))
                        }
                        Text("Voicemail · ${call.detail}", style = MaterialTheme.typography.bodyMedium, color = colours.onSurfaceVariant)
                    }
                }
            }
            call.transcript?.let { words ->
                Spacer(Modifier.height(14.dp))
                Transcript(
                    words, p, MaterialTheme.typography.bodyLarge, colours.onSurface,
                    maxLines = if (expanded || p.started) Int.MAX_VALUE else 3,
                    modifier = Modifier.clickable { expanded = !expanded },
                )
            }
            Spacer(Modifier.height(14.dp))
            VoicemailPlayer(p, onPlay)
            Spacer(Modifier.height(12.dp))
            // Two equal buttons, so the card's foot is as even as its sides.
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                // Called straight away, as the conversation's Call is (rememberPlaceCall).
                val context = LocalContext.current
                val callBack = remember(chat.members, chat.callOnly, chat.automaticRoute) { callWays(context, chat, chat.automaticRoute).firstOrNull { !it.video } }
                val place = rememberPlaceCall()
                FilledTonalButton(
                    onClick = { callBack?.let { place(it) } }, enabled = callBack != null,
                    modifier = Modifier.weight(1f), contentPadding = ButtonDefaults.ButtonWithIconContentPadding,
                ) {
                    Icon(Symbols.Call, null, Modifier.size(ButtonDefaults.IconSize))
                    Spacer(Modifier.width(ButtonDefaults.IconSpacing))
                    Text("Call back")
                }
                OutlinedButton(onClick = onOpen, modifier = Modifier.weight(1f), contentPadding = ButtonDefaults.ButtonWithIconContentPadding) {
                    Icon(Symbols.Reply, null, Modifier.size(ButtonDefaults.IconSize))
                    Spacer(Modifier.width(ButtonDefaults.IconSpacing))
                    Text("Reply")
                }
            }
        }
    }
}
