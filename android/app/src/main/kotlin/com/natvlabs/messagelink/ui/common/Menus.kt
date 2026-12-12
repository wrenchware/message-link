package com.natvlabs.messagelink.ui.common

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.material3.DropdownMenuGroup
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.DropdownMenuPopup
import androidx.compose.material3.Icon
import androidx.compose.material3.MenuDefaults
import androidx.compose.material3.SelectableDropdownMenuItem
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable

// Material 3's expressive menus: a rounded card whose first and last items follow its corners, the chosen item a
// tinted pill, and the menu's own spring when it opens. Every dropdown in the app goes through these.

@Composable
fun Menu(expanded: Boolean, onDismiss: () -> Unit, keepKeyboard: Boolean = false, content: @Composable ColumnScope.() -> Unit) {
    // [keepKeyboard]: a menu that does not take the focus, so the keyboard of the field beside it stays up (the composer's Send using).
    DropdownMenuPopup(expanded = expanded, onDismissRequest = onDismiss, properties = androidx.compose.ui.window.PopupProperties(focusable = !keepKeyboard)) {
        DropdownMenuGroup(shapes = MenuDefaults.groupShape(0, 1), content = content)
    }
}

/** One of a set of choices; the chosen one is drawn as a tinted pill and ticked. [supporting]: a second line under it, Material's supporting text. */
@Composable
fun MenuChoice(
    text: String, selected: Boolean, index: Int, count: Int, onClick: () -> Unit, leading: (@Composable () -> Unit)? = null,
    supporting: String? = null,
) {
    SelectableDropdownMenuItem(
        selected = selected,
        onClick = onClick,
        text = { Text(text) },
        shapes = MenuDefaults.itemShape(index, count),
        leadingIcon = leading,
        trailingContent = if (selected) ({ Icon(Symbols.Check, null) }) else null,
        supportingText = supporting?.let { words -> { Text(words) } },
    )
}

/** An action in a menu. */
@Composable
fun MenuAction(text: String, index: Int, count: Int, onClick: () -> Unit, leading: (@Composable () -> Unit)? = null) {
    DropdownMenuItem(
        onClick = onClick,
        text = { Text(text) },
        shape = MenuDefaults.itemShape(index, count).shape,
        leadingIcon = leading,
    )
}
