package com.natvlabs.messagelink.ui.theme

import androidx.compose.ui.unit.dp

/**
 * One grid for every screen, from Material 3's measurements, so edges line up from the search bar down through the
 * list and the conversation, and both sides of the screen mirror each other.
 *
 * - Content sits [margin] from both edges.
 * - Leading things (avatars, the search bar's menu icon) are centred on [leadCentre]; trailing ones on the mirror line.
 * - Text that follows them (names, the search text, list headers) starts at [textStart].
 * - The conversation list draws its photos larger, as Google Messages' home list does since its 2025 redesign: there they are centred on
 *   [listLeadCentre] and the names start at [listTextStart], and the search bar above the list follows those lines instead.
 * - Controls are [control] tall, so the composer's buttons and field share one line.
 * - Small things are pills, containers use [radius] or more, avatars are circles: no small corners anywhere.
 */
object Grid {
    val margin = 16.dp
    val avatar = 40.dp
    val leadCentre = margin + avatar / 2
    val textStart = margin + avatar + 16.dp
    val row = 72.dp
    val search = 56.dp
    val control = 48.dp
    val radius = 16.dp

    // The conversation list: 52 dp photos in 80 dp rows, measured from Google Messages' own home list (2025 screenshots at 1080 px, 2.625 px a dp).
    val listAvatar = 52.dp
    val listLeadCentre = margin + listAvatar / 2
    val listTextStart = margin + listAvatar + 16.dp
    val listRow = 80.dp
    /** The rounded top of the container a list sits in, under its screen's top layer: Material's extra-large corner, as Google Messages' list. */
    val container = 28.dp

    // Bubbles: Google Messages' rounded bubbles, with tight corners where two in one run meet.
    val bubble = 20.dp
    val bubbleJoin = 6.dp
    val bubblePadH = 16.dp
    val bubblePadV = 10.dp
    /** A bubble never comes nearer the far side than this, so the two sides read as two sides. */
    val bubbleFarGap = 48.dp
    val runGap = 2.dp
    val groupGap = 12.dp
    val groupAvatar = 32.dp
    /** Photos and link cards: about two thirds of a phone's width, never taller than wide by more than a little. */
    val photo = 240.dp
    /** A link card: wider than a photo, as Google Messages' (about 276 dp, measured on a Facebook reel's card). */
    val linkCard = 280.dp
    /** A link card's picture is never taller than this, whatever its shape: an upright reel's still stays clear of a screen's height. */
    val linkMediaMax = 440.dp
}
