package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.ListItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TimeInput
import androidx.compose.material3.TimePicker
import androidx.compose.material3.TimePickerDialog
import androidx.compose.material3.TimePickerDialogDefaults
import androidx.compose.material3.TimePickerDisplayMode
import androidx.compose.material3.rememberTimePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.RepeatDays
import com.natvlabs.messagelink.live.RepeatRow
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.protocol.RepeatStatus
import com.natvlabs.messagelink.ui.common.SheetRowColours
import com.natvlabs.messagelink.ui.common.clockTime
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import com.natvlabs.messagelink.ui.theme.Symbols
import kotlinx.coroutines.launch
import java.time.LocalDate
import java.time.LocalTime

// Repeats (protocol 31): a prompt the server sends to a Hermes thread on chosen days at one time of its own clock, so a morning brief comes with the phone
// off. Only Hermes threads take them, and only from a server that keeps them (HostLimits.repeats); the server's rows say what there is, so nothing here is
// drawn before the server has made it.

/** A repeat's time as the phone writes times ("7:00 AM"). */
fun repeatClock(time: LocalTime): String = clockTime(LocalDate.now().atTime(time))

/** The day choices, as people say them. [Chosen] picks the days one by one. */
private enum class DayChoice(val words: String, val mask: Int) {
    Everyday("Every day", RepeatDays.EVERY_DAY), Weekdays("Weekdays", RepeatDays.WEEKDAYS), Weekends("Weekends", RepeatDays.WEEKENDS), Chosen("Choose days", 0),
}

/**
 * A Hermes thread's repeats, each with Cancel, and a new one below them. [prompt]: words from the composer, which open the new repeat's form with them
 * ([onMade] then lets the composer let go of them).
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun RepeatsSheet(store: InboxStore, chat: Chat, prompt: String? = null, onMade: () -> Unit = {}, onDismiss: () -> Unit) {
    var adding by remember { mutableStateOf(prompt != null) }
    val scope = rememberCoroutineScope()
    // A repeat being cancelled, so a second tap asks nothing more.
    var cancelling by remember { mutableStateOf<String?>(null) }
    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = rememberWholeSheetState(), modifier = Modifier.testTag("repeats")) {
        if (adding) NewRepeat(prompt.orEmpty(), full = chat.repeats.size >= RepeatStatus.MAX, onBack = if (prompt == null) ({ adding = false }) else null, onRepeat = { text, days, minute ->
            val made = store.createRepeat(chat.members.single().chatId ?: chat.id, text, days, minute)
            if (made) { onMade(); if (prompt != null) onDismiss() else adding = false }
        })
        else Column(Modifier.navigationBarsPadding().padding(bottom = 8.dp)) {
            Text("Repeats", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Medium, modifier = Modifier.padding(horizontal = 24.dp, vertical = 8.dp))
            Text(
                "Message Link Server sends each prompt to ${chat.title} at its time, even with this phone off.",
                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(start = 24.dp, end = 24.dp, bottom = 8.dp),
            )
            chat.repeats.forEach { repeat ->
                ListItem(
                    onClick = {},
                    leadingContent = { Icon(Symbols.Schedule, null) },
                    supportingContent = outcomeWords(repeat)?.let { { Text(it) } },
                    trailingContent = {
                        TextButton(
                            onClick = {
                                if (cancelling == null) {
                                    cancelling = repeat.id
                                    scope.launch { try { store.cancelRepeat(repeat.id) } finally { cancelling = null } }
                                }
                            },
                            enabled = cancelling == null,
                            modifier = Modifier.testTag("repeats.cancel"),
                        ) { Text("Cancel") }
                    },
                    colors = SheetRowColours(),
                ) { Text(repeat.summary(::repeatClock), maxLines = 2, overflow = TextOverflow.Ellipsis) }
            }
            ListItem(
                onClick = { adding = true },
                leadingContent = { Icon(Symbols.Add, null) },
                colors = SheetRowColours(),
                modifier = Modifier.testTag("repeats.add"),
            ) { Text("Add a repeat") }
        }
    }
}

// What the last time did, when it did not simply send.
private fun outcomeWords(repeat: RepeatRow): String? = when (repeat.lastOutcome) {
    "skipped" -> "Last time was skipped."
    "failed" -> "Last time didn't send."
    else -> null
}

/** The new repeat's form: the prompt, the days and the time, then Repeat. [onBack] null: there is no list to go back to. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun NewRepeat(prompt: String, full: Boolean, onBack: (() -> Unit)?, onRepeat: suspend (String, Int, Int) -> Unit) {
    var text by remember { mutableStateOf(prompt.take(RepeatStatus.MAX_TEXT)) }
    var choice by remember { mutableStateOf(DayChoice.Weekdays) }
    var chosen by remember { mutableIntStateOf(0) }
    var time by remember { mutableStateOf(LocalTime.of(7, 0)) }
    var picking by remember { mutableStateOf(false) }
    var asking by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val days = if (choice == DayChoice.Chosen) chosen else choice.mask
    if (picking) PickTime(time, onPick = { time = it; picking = false }, onDismiss = { picking = false })
    Column(Modifier.navigationBarsPadding().imePadding().verticalScroll(rememberScrollState()).padding(bottom = 16.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = if (onBack != null) 4.dp else 24.dp, end = 24.dp)) {
            if (onBack != null) androidx.compose.material3.IconButton(onClick = onBack) { Icon(Symbols.ArrowBack, "Back") }
            Text("Repeat", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Medium, modifier = Modifier.padding(vertical = 8.dp))
        }
        OutlinedTextField(
            text, { text = it.take(RepeatStatus.MAX_TEXT) },
            label = { Text("Prompt") },
            minLines = 2, maxLines = 6,
            modifier = Modifier.fillMaxWidth().padding(horizontal = 24.dp).testTag("repeat.prompt"),
        )
        Spacer(Modifier.height(16.dp))
        Text("Days", style = MaterialTheme.typography.titleSmall, modifier = Modifier.padding(horizontal = 24.dp))
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(horizontal = 24.dp)) {
            DayChoice.entries.forEach { option ->
                FilterChip(selected = choice == option, onClick = { choice = option }, label = { Text(option.words) },
                    modifier = Modifier.testTag("repeat.days.${option.name}"))
            }
        }
        if (choice == DayChoice.Chosen) FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(horizontal = 24.dp)) {
            RepeatDays.week.forEach { day ->
                val bit = RepeatDays.bitOf(day)
                FilterChip(
                    selected = chosen and bit != 0, onClick = { chosen = chosen xor bit },
                    label = { Text(day.getDisplayName(java.time.format.TextStyle.SHORT, java.util.Locale.getDefault())) },
                )
            }
        }
        ListItem(
            onClick = { picking = true },
            supportingContent = { Text("On Message Link Server's clock") },
            leadingContent = { Icon(Symbols.Schedule, null) },
            colors = SheetRowColours(),
            modifier = Modifier.padding(top = 8.dp).testTag("repeat.time"),
        ) { Text(repeatClock(time)) }
        if (full) Text(
            "You have ${RepeatStatus.MAX} repeats, the most Message Link Server keeps. Cancel one to add another.",
            style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.error, modifier = Modifier.padding(horizontal = 24.dp, vertical = 8.dp),
        )
        Row(Modifier.fillMaxWidth().padding(horizontal = 24.dp, vertical = 8.dp), horizontalArrangement = Arrangement.End) {
            Button(
                onClick = {
                    if (!asking) {
                        asking = true
                        scope.launch { try { onRepeat(text.trim(), days, time.hour * 60 + time.minute) } finally { asking = false } }
                    }
                },
                enabled = !asking && !full && text.isNotBlank() && days != 0,
                modifier = Modifier.testTag("repeat.create"),
            ) { Text("Repeat") }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun PickTime(time: LocalTime, onPick: (LocalTime) -> Unit, onDismiss: () -> Unit) {
    val state = rememberTimePickerState(initialHour = time.hour, initialMinute = time.minute)
    var mode by remember { mutableStateOf(TimePickerDisplayMode.Picker) }
    TimePickerDialog(
        onDismissRequest = onDismiss,
        title = { Text("Send at") },
        confirmButton = { TextButton(onClick = { onPick(LocalTime.of(state.hour, state.minute)) }) { Text("OK") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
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
