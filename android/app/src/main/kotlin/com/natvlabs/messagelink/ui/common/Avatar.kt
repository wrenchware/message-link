package com.natvlabs.messagelink.ui.common

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Face
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.ui.theme.AvatarColours

/** How the screens reach the faces: the one kept on the phone, and the server's when it differs (InboxStore). Null where none are given (a preview). */
interface Faces {
    suspend fun kept(face: Face): ByteArray?
    suspend fun fresh(face: Face): ByteArray?
}

val LocalFaces = staticCompositionLocalOf<Faces?> { null }

/**
 * The person's face, or one initial on its tonal circle (AvatarColours), where the PC's AvatarText draws one in white. A face kept on the phone is drawn at
 * once; the server's replaces it only when its source changed, so a known face never starts as an initial. Decoded for the circle's size step, and kept
 * decoded ([DecodedFaces]): an avatar back on screen draws its face in its first frame, and one already read from its current source is not read again.
 */
@Composable
fun PersonAvatar(person: Person, size: Dp, modifier: Modifier = Modifier, hermes: Boolean = false) {
    val face = faceOf(person.face, size)
    // Read here rather than in the Box (inline: the same recomposition either way), so the diary is told what this composition draws.
    val drawn = face.image.value
    val follow = followDraws(face.first, drawn != null)
    val (fill, ink) = AvatarColours.of(person.tint, com.natvlabs.messagelink.ui.theme.LocalDark.current)
    Box(
        modifier.size(size).clip(CircleShape).background(fill).then(follow),
        contentAlignment = Alignment.Center,
    ) {
        val letter = initialOf(person.name)
        if (drawn != null) Image(drawn, contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
        // Hermes has no picture of its own: its app icon (THIRD_PARTY_NOTICES.md), under any photo set for the conversation, as on the PC.
        else if (hermes) Image(androidx.compose.ui.res.painterResource(com.natvlabs.messagelink.R.drawable.hermes_picture), contentDescription = null,
            contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
        // A name with no letter (a number not in the contacts) shows the person glyph, as the PC's PersonPicture does, not its first digit.
        else if (letter.isEmpty()) Icon(Symbols.PersonFilled, contentDescription = null, tint = ink,
            modifier = Modifier.size(size * 0.6f))
        // One line exactly the letter's height, centred: the theme's taller line sinks the letter in a group's smaller faces.
        else Text(letter, color = ink, fontWeight = FontWeight.Medium, fontSize = (size.value * 0.42f).sp, maxLines = 1, softWrap = false,
            style = androidx.compose.ui.text.TextStyle(lineHeight = (size.value * 0.42f).sp,
                lineHeightStyle = androidx.compose.ui.text.style.LineHeightStyle(androidx.compose.ui.text.style.LineHeightStyle.Alignment.Center, androidx.compose.ui.text.style.LineHeightStyle.Trim.Both)))
    }
}

// A face read for one circle: the [image] to draw, and the diary's watch on it ([first]; null where none is read: no face, or no faces given).
private class ShownFace(val image: androidx.compose.runtime.State<ImageBitmap?>, val first: LateDraws.Circle?)

// [face] decoded for a circle of [size]: the one kept on the phone at once, the server's when its source changed; null until one is read, or for none.
// [group]: a group's own picture, its members' faces drawn until it is read (only the diary asks).
@Composable
private fun faceOf(face: Face?, size: Dp, group: Boolean = false): ShownFace {
    val faces = LocalFaces.current
    val side = bucketOf(with(LocalDensity.current) { size.roundToPx() })
    val key = face?.let { it.keepAs + "@" + side }
    val image = remember(key) { mutableStateOf(key?.let { DecodedFaces[it]?.image }) }
    // The diary's watch on the circle from its first drawn frame, the face in it or not (LateDraws). Only where a face is read: a
    // person with none, or no faces given, would otherwise be told as gone when it leaves.
    val first = remember(key) { if (key != null && faces != null) LateDraws.Circle(size, group) else null }
    LaunchedEffect(key, face?.source) {
        if (face == null || faces == null || key == null) return@LaunchedEffect
        val decoded = DecodedFaces[key]
        if (decoded?.source == face.source) { image.value = decoded.image; first?.arrived(LateDraws.From.Shared); return@LaunchedEffect }
        if (decoded == null) faces.kept(face)?.let { decode(it, side) }?.let { image.value = it; first?.arrived(LateDraws.From.Kept); DecodedFaces[key] = DecodedFaces.Face(it, null) }
        faces.fresh(face)?.let { decode(it, side) }?.let { image.value = it; first?.arrived(LateDraws.From.Server); DecodedFaces[key] = DecodedFaces.Face(it, face.source) }
        // Neither read gave a face: the circle keeps its initial, told as failed rather than as gone when it leaves.
        if (image.value == null) first?.failed()
    }
    return ShownFace(image, first)
}

/**
 * A group's avatar: its own picture when it has one that reads, otherwise its members' faces arranged as the PC arranges them ([GroupFaces]), with nothing
 * behind them. The overlapping face of two is ringed in [ring], so the two stay apart.
 */
@Composable
private fun GroupAvatar(chat: Chat, size: Dp, ring: Color) {
    val read = faceOf(chat.picture, size, group = true)
    val own = read.image.value
    // On whichever is drawn, the picture or the members' faces, so the diary sees the first frame and the picture replacing the faces.
    val follow = followDraws(read.first, own != null)
    if (own != null) {
        Image(own, contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.size(size).clip(CircleShape).then(follow))
        return
    }
    val people = GroupFaces.shown(chat.people)
    Box(Modifier.size(size).then(follow)) {
        GroupFaces.spots(people.size).zip(people).forEachIndexed { index, (spot, person) ->
            val face = size * spot.diameter
            val at = Modifier.offset(size * spot.x - face / 2, size * spot.y - face / 2)
            if (people.size == 2 && index == 1) {
                val ringed = face + 3.dp
                Box(Modifier.offset(size * spot.x - ringed / 2, size * spot.y - ringed / 2).size(ringed).clip(CircleShape).background(ring), Alignment.Center) {
                    PersonAvatar(person, face)
                }
            } else PersonAvatar(person, face, at)
        }
    }
}

// Just large enough to fill the circle, cropped to it.
private suspend fun decode(bytes: ByteArray, side: Int): ImageBitmap? = decodeCovering(bytes, IntSize(side, side), side * 4, "face")?.image

/**
 * A conversation's avatar: the person, or for a group its picture or up to four members' faces ([GroupAvatar]), with the service badge (the merged link
 * mark for a merged conversation) centred on the circle's lower right edge, ringed in [ring]. [showBadge] false leaves it off where something beside the
 * avatar already says it (the conversation bar's linked count).
 */
@Composable
fun ChatAvatar(chat: Chat, size: Dp, ring: Color, modifier: Modifier = Modifier, showBadge: Boolean = true) {
    Box(modifier.size(size)) {
        if (chat.group && GroupFaces.shown(chat.people).size > 1) {
            GroupAvatar(chat, size, ring)
        } else {
            PersonAvatar(chat.people.first(), size, hermes = chat.hermes)
        }
        // The badge's centre sits on the circle at 45 degrees, r(1 + 1/sqrt 2) from the top left corner.
        val badge = if (size >= 40.dp) 16.dp else 14.dp
        val outer = badge + 4.dp
        val at = size * 0.8536f - outer / 2
        if (showBadge && LocalServiceBadges.current) ServiceBadge(
            service = if (chat.merged) null else chat.services.first(),
            ring = ring,
            size = badge,
            modifier = Modifier.offset(at, at),
        )
    }
}
