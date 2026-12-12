package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.DatePicker
import androidx.compose.material3.DatePickerDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.ListItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.SelectableDates
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TimeInput
import androidx.compose.material3.TimePicker
import androidx.compose.material3.TimePickerDialog
import androidx.compose.material3.TimePickerDialogDefaults
import androidx.compose.material3.TimePickerDisplayMode
import androidx.compose.material3.rememberDatePickerState
import androidx.compose.material3.rememberTimePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.ui.common.SheetRowColours
import com.natvlabs.messagelink.ui.common.clockTime
import com.natvlabs.messagelink.ui.common.whenWords
import com.natvlabs.messagelink.ui.theme.Grid
import java.time.Instant
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.LocalTime
import java.time.ZoneOffset

/** When the next send goes, above the field, with a tap to choose again and an x to send now instead. */
@Composable
fun SendsAt(at: LocalDateTime, onEdit: () -> Unit, onClear: () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier
            .padding(start = Grid.control + 8.dp, bottom = 6.dp)
            .clip(CircleShape)
            .clickable(onClick = onEdit)
            .padding(start = 12.dp, top = 2.dp, bottom = 2.dp)
            .testTag("compose.later"),
    ) {
        Icon(Symbols.Schedule, null, Modifier.size(16.dp), tint = MaterialTheme.colorScheme.primary)
        Spacer(Modifier.width(6.dp))
        Text("Sends ${whenWords(at)}", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary)
        Box(Modifier.size(36.dp).clip(CircleShape).clickable(onClick = onClear), contentAlignment = Alignment.Center) {
            Icon(Symbols.Close, "Send now instead", Modifier.size(16.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

/**
 * Google Messages' choices for later: this evening and tonight while they are still ahead, tomorrow morning, or a day and time of one's own. Each is a
 * whole time, as a person would say it.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SendLaterSheet(onPick: (LocalDateTime) -> Unit, onDismiss: () -> Unit, onRepeat: (() -> Unit)? = null) {
    var picking by remember { mutableStateOf(false) }
    if (picking) {
        PickDayAndTime(onPick = onPick, onDismiss = { picking = false; onDismiss() })
        return
    }
    val now = LocalDateTime.now()
    val today = now.toLocalDate()
    ModalBottomSheet(onDismissRequest = onDismiss) {
        Column(Modifier.navigationBarsPadding().padding(bottom = 8.dp)) {
            Text(
                "Send later", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Medium,
                modifier = Modifier.padding(horizontal = 24.dp, vertical = 8.dp),
            )
            @Composable
            fun choice(icon: ImageVector, label: String, at: LocalDateTime) = ListItem(
                onClick = { onPick(at) },
                supportingContent = { Text(clockTime(at)) },
                leadingContent = { Icon(icon, null) },
                colors = SheetRowColours(),
            ) { Text(label) }
            val evening = today.atTime(18, 0)
            val night = today.atTime(21, 0)
            if (now.isBefore(evening.minusMinutes(30))) choice(Symbols.WbTwilight, "Later today", evening)
            if (now.isBefore(night.minusMinutes(30))) choice(Symbols.Bedtime, "Tonight", night)
            choice(Symbols.WbSunny, "Tomorrow morning", today.plusDays(1).atTime(8, 0))
            ListItem(
                onClick = { picking = true },
                leadingContent = { Icon(Symbols.CalendarMonth, null) },
                colors = SheetRowColours(),
            ) { Text("Pick a day and time") }
            // A Hermes thread on a server that keeps repeats: the same words on chosen days, at one time (Repeats.kt).
            if (onRepeat != null) ListItem(
                onClick = onRepeat,
                supportingContent = { Text("Send these words on the days you choose") },
                leadingContent = { Icon(Symbols.Schedule, null) },
                colors = SheetRowColours(),
                modifier = Modifier.testTag("later.repeat"),
            ) { Text("Repeat") }
        }
    }
}

// The day, then the time, in Material's own pickers. A day before today cannot be chosen; a time already past today is refused by the server's own
// check, with its words, so only the day is held here.
@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun PickDayAndTime(onPick: (LocalDateTime) -> Unit, onDismiss: () -> Unit) {
    var day by remember { mutableStateOf<LocalDate?>(null) }
    val chosen = day
    if (chosen == null) {
        val todayUtc = LocalDate.now().atStartOfDay().toInstant(ZoneOffset.UTC).toEpochMilli()
        val state = rememberDatePickerState(
            initialSelectedDateMillis = todayUtc,
            selectableDates = object : SelectableDates {
                override fun isSelectableDate(utcTimeMillis: Long) = utcTimeMillis >= todayUtc
            },
        )
        DatePickerDialog(
            onDismissRequest = onDismiss,
            confirmButton = {
                TextButton(onClick = {
                    // The picker's millis are the day at midnight UTC, whatever the phone's zone.
                    day = state.selectedDateMillis?.let { Instant.ofEpochMilli(it).atZone(ZoneOffset.UTC).toLocalDate() }
                }) { Text("Next") }
            },
            dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
        ) { DatePicker(state) }
    } else {
        val next = LocalTime.now().plusHours(1).withMinute(0)
        val state = rememberTimePickerState(initialHour = next.hour, initialMinute = 0)
        // The dial, or typed digits by the dialog's keyboard button.
        var mode by remember { mutableStateOf(TimePickerDisplayMode.Picker) }
        TimePickerDialog(
            onDismissRequest = onDismiss,
            title = { Text("Send at") },
            confirmButton = { TextButton(onClick = { onPick(chosen.atTime(state.hour, state.minute)) }) { Text("Schedule") } },
            dismissButton = { TextButton(onClick = { day = null }) { Text("Back") } },
            modeToggleButton = {
                TimePickerDialogDefaults.DisplayModeToggle(
                    onDisplayModeChange = { mode = if (mode == TimePickerDisplayMode.Picker) TimePickerDisplayMode.Input else TimePickerDisplayMode.Picker },
                    displayMode = mode,
                )
            },
        ) {
            if (mode == TimePickerDisplayMode.Input) TimeInput(state) else TimePicker(state)
        }
    }
}
