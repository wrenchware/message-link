package com.natvlabs.messagelink.ui.common

import androidx.compose.material3.ListItemColors
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.SheetState
import androidx.compose.material3.SheetValue
import androidx.compose.material3.rememberBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

/** A bottom sheet that opens straight to its whole height, without the half-way stop. */
@Composable
fun rememberWholeSheetState(): SheetState = rememberBottomSheetState(SheetValue.Hidden, setOf(SheetValue.Hidden, SheetValue.Expanded))

/** List rows drawn on the sheet's own colour. */
@Composable
fun SheetRowColours(): ListItemColors = ListItemDefaults.colors(containerColor = Color.Transparent)
