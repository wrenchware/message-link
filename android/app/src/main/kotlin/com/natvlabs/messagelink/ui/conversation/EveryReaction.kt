package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.rememberNestedScrollInteropConnection
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.paneTitle
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.emoji2.emojipicker.EmojiPickerView
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * Every emoji, to react with any of them: what Google Messages' smile+ at the end of its reaction row opens, for a service that takes any
 * (MessageActionOptions.anyReaction). AndroidX's emoji picker, with its own categories, recently used row and skin tones (touch and hold). Picking one is the
 * whole gesture.
 */
@Composable
fun EveryReactionSheet(onPick: (String) -> Unit, onDismiss: () -> Unit) {
    val pick by rememberUpdatedState(onPick)
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
        sheetState = rememberWholeSheetState(),
        modifier = Modifier.semantics { paneTitle = "More reactions" }.testTag("reactions.every"),
    ) {
        Column(Modifier.fillMaxWidth().padding(bottom = 16.dp)) {
            Text("More reactions", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(horizontal = Grid.margin, vertical = 8.dp))
            AndroidView(
                factory = { context -> EmojiPickerView(context).apply { emojiGridColumns = 8; setOnEmojiPickedListener { pick(it.emoji) } } },
                // The picker's own list scrolls inside the sheet before the sheet itself moves.
                modifier = Modifier.fillMaxWidth().height(380.dp).padding(horizontal = 8.dp).nestedScroll(rememberNestedScrollInteropConnection()),
            )
        }
    }
}
