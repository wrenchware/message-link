package com.natvlabs.messagelink.ui.common

import androidx.compose.material3.PlainTooltip
import androidx.compose.material3.Text
import androidx.compose.material3.TooltipAnchorPosition
import androidx.compose.material3.TooltipBox
import androidx.compose.material3.TooltipDefaults
import androidx.compose.material3.rememberTooltipState
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier

/**
 * Material's plain tooltip: a long press (or a mouse resting) on an icon-only button names what it does. Not for a button whose own long press does
 * something else, such as Send's Send later.
 */
@Composable
fun Tip(words: String, modifier: Modifier = Modifier, above: Boolean = true, content: @Composable () -> Unit) {
    TooltipBox(
        positionProvider = TooltipDefaults.rememberTooltipPositionProvider(if (above) TooltipAnchorPosition.Above else TooltipAnchorPosition.Below),
        tooltip = { PlainTooltip { Text(words) } },
        state = rememberTooltipState(),
        modifier = modifier,
        content = content,
    )
}
