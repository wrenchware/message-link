package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import com.natvlabs.messagelink.ui.theme.Mono
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.protocol.AgentApproval
import com.natvlabs.messagelink.protocol.ApprovalState
import com.natvlabs.messagelink.ui.theme.Symbols
import kotlinx.coroutines.launch
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

/**
 * The words for a command Hermes holds for approval, as the PC's AgentApprovals has them. Approve runs it once; Deny
 * refuses it. Nothing broader is offered: "for this session" and "always" reach past the one command shown.
 */
object Approvals {
    fun title(sender: String?) = (sender?.takeIf { it.isNotBlank() } ?: "Hermes") + " wants to run a command"
    fun reason(approval: AgentApproval) = approval.description?.takeIf { it.isNotBlank() }?.let { "Reason: $it" }
    const val ADVISED = "Hermes's safety check advised against running it."
    const val CUT = "This command can't be shown in full here, so it can only be denied. To run it, approve it in Hermes."

    fun answerable(approval: AgentApproval, now: Instant = Instant.now()) = approval.pending && (approval.expires?.isAfter(now) ?: true)
    /** Approve is offered only when the whole command is shown: a command cut short would run what nobody saw. The server refuses it too. */
    fun approvable(approval: AgentApproval, now: Instant = Instant.now()) = answerable(approval, now) && !approval.cut

    fun status(approval: AgentApproval, now: Instant = Instant.now(), zone: ZoneId = ZoneId.systemDefault()): String = when (approval.state) {
        ApprovalState.Pending -> approval.expires?.takeIf { it.isAfter(now) }
            ?.let { "Hermes waits until ${DateTimeFormatter.ofLocalizedTime(FormatStyle.SHORT).format(it.atZone(zone))}, then denies it." }
            ?: "Hermes is waiting for your answer."
        ApprovalState.Unknown -> "Your answer may not have reached Hermes. Answer again while it waits."
        ApprovalState.Approved -> "Approved to run once."
        ApprovalState.Denied -> "Denied. Hermes didn't run it."
        ApprovalState.Expired -> "No answer in time. Hermes didn't run it."
        else -> "Hermes is no longer waiting for an answer."
    }

    /** What an answer came to, when it wasn't the one asked for: Hermes had stopped waiting, or the outcome is unknown. */
    fun outcome(state: String): String? = when (state) {
        ApprovalState.Approved, ApprovalState.Denied -> null
        ApprovalState.Expired -> "Too late: Hermes had stopped waiting and didn't run it."
        ApprovalState.Unknown -> "Your answer may not have reached Hermes. Answer again while it waits."
        else -> "Hermes was no longer waiting for an answer."
    }
}

/**
 * A command Hermes holds for approval, in place of a bubble: the whole command (scrolls past a few lines), why Hermes held it, how the request stands, and
 * Approve and Deny while Hermes waits. The safer answer leads: Approve unless Hermes's own safety check advised against it. [answer] goes to the server and
 * returns the request's state, or null when nothing was settled (the store's notice says why); the card itself changes when the server's copy does.
 */
@Composable
internal fun ApprovalCard(message: Message, maxWidth: Dp, answer: suspend (Boolean) -> String?) {
    val approval = message.approval ?: return
    val scope = rememberCoroutineScope()
    var busy by remember(message.id) { mutableStateOf(false) }
    var said by remember(message.id, approval.state) { mutableStateOf<String?>(null) }
    val answerable = Approvals.answerable(approval)
    Surface(
        shape = RoundedCornerShape(16.dp),
        color = MaterialTheme.colorScheme.surfaceContainerHigh,
        modifier = Modifier.widthIn(max = maxWidth).padding(vertical = 4.dp).testTag("thread.approval"),
    ) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Icon(Symbols.Terminal, contentDescription = null, tint = MaterialTheme.colorScheme.tertiary, modifier = Modifier.size(20.dp))
                Text(Approvals.title(message.sender?.name), style = MaterialTheme.typography.titleSmall, modifier = Modifier.semantics { heading() })
            }
            Surface(shape = RoundedCornerShape(8.dp), color = MaterialTheme.colorScheme.surfaceContainerHighest, modifier = Modifier.fillMaxWidth()) {
                SelectionContainer {
                    Text(
                        approval.command,
                        style = MaterialTheme.typography.bodySmall,
                        fontFamily = Mono,
                        modifier = Modifier.heightIn(max = 200.dp).verticalScroll(rememberScrollState()).padding(horizontal = 10.dp, vertical = 8.dp)
                            .testTag("thread.approval.command"),
                    )
                }
            }
            Approvals.reason(approval)?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            if (approval.advised) Text(Approvals.ADVISED, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            if (approval.cut) Text(Approvals.CUT, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            Text(Approvals.status(approval), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.testTag("thread.approval.status"))
            if (answerable) {
                fun send(approve: Boolean) {
                    if (busy) return
                    busy = true
                    said = null
                    scope.launch {
                        val state = try { answer(approve) } finally { busy = false }
                        said = state?.let { Approvals.outcome(it) }
                    }
                }
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (approval.advised || approval.cut) {
                        if (Approvals.approvable(approval)) OutlinedButton(onClick = { send(true) }, enabled = !busy, modifier = Modifier.testTag("thread.approval.approve")) { Text("Approve") }
                        Button(onClick = { send(false) }, enabled = !busy, modifier = Modifier.testTag("thread.approval.deny")) { Text("Deny") }
                    } else {
                        Button(onClick = { send(true) }, enabled = !busy, modifier = Modifier.testTag("thread.approval.approve")) { Text("Approve") }
                        OutlinedButton(onClick = { send(false) }, enabled = !busy, modifier = Modifier.testTag("thread.approval.deny")) { Text("Deny") }
                    }
                }
            }
            said?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
        }
    }
}
