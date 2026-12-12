package com.natvlabs.messagelink.ui.join

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.ui.settings.FORGET_SERVER_BODY
import com.natvlabs.messagelink.ui.theme.Grid

private object UnopenedWords {
    const val Title = "Opening Message Link"
    const val Body = "This phone's secure storage didn't open just now. Your phone is still joined to your Message Link Server, and Message Link is trying again."
    const val Trying = "Trying again…"
    const val TryAgain = "Try again"
    const val StillClosed = "If this keeps happening, restart the phone. Forgetting the server means asking to join again, and the server's owner approving this phone again."
    const val Forget = "Forget this server"
}

/**
 * Shown instead of the inbox while what the phone saved about its server will not open (Mode.Unopened): the keystore failing for a moment must not read as
 * "not joined", or the phone would ask to join again and leave its device on the server, orphaned. It tries again by itself; Forget is the person's own
 * choice, offered only once trying again has not helped. [tries] is how many tries failed.
 */
@Composable
fun UnopenedScreen(store: InboxStore, tries: Int) {
    var forgetting by rememberSaveable { mutableStateOf(false) }
    Surface(color = MaterialTheme.colorScheme.surface, modifier = Modifier.fillMaxSize()) {
        Column(
            Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.statusBars).navigationBarsPadding()
                .verticalScroll(rememberScrollState()).padding(horizontal = Grid.margin * 1.5f, vertical = 24.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            Spacer(Modifier.height(16.dp))
            Icon(Symbols.Dns, null, Modifier.size(40.dp), tint = MaterialTheme.colorScheme.primary)
            Text(UnopenedWords.Title, style = MaterialTheme.typography.headlineMedium)
            Spacer(Modifier.height(8.dp))
            Text(UnopenedWords.Body, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Row(verticalAlignment = Alignment.CenterVertically) {
                LoadingIndicator(Modifier.size(24.dp))
                Spacer(Modifier.size(16.dp))
                Text(UnopenedWords.Trying, style = MaterialTheme.typography.bodyLarge, modifier = Modifier.weight(1f))
                Button(onClick = { store.openAgain() }, modifier = Modifier.testTag("unopened.retry")) { Text(UnopenedWords.TryAgain) }
            }
            if (tries >= FORGET_AFTER) {
                Text(UnopenedWords.StillClosed, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                // Text buttons pad their words by 12 dp; pulled back so the words line up with the text above.
                TextButton(onClick = { forgetting = true }, modifier = Modifier.offset(x = (-12).dp).testTag("unopened.forget")) { Text(UnopenedWords.Forget) }
            }
        }
    }
    // The same words as Settings' Forget this server.
    if (forgetting) AlertDialog(
        onDismissRequest = { forgetting = false },
        title = { Text("Forget this server?") },
        text = { Text(FORGET_SERVER_BODY) },
        confirmButton = { TextButton(onClick = { forgetting = false; store.forget() }) { Text("Forget") } },
        dismissButton = { TextButton(onClick = { forgetting = false }) { Text("Cancel") } },
    )
}

/** Failed tries before Forget is offered: left alone, about half a minute (live/ServerStore.kt's reopenPause), or sooner for someone pressing Try again. */
private const val FORGET_AFTER = 6
