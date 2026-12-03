package com.wrenchware.messages.ui.conversation

import com.wrenchware.messages.ui.theme.Symbols
import com.wrenchware.messages.live.DraftRows
import android.Manifest
import android.content.pm.PackageManager
import android.os.SystemClock
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.togetherWith
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.MutableTransitionState
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.Image
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.gestures.detectDragGesturesAfterLongPress
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.zIndex
import androidx.compose.ui.semantics.customActions
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.content.MediaType
import androidx.compose.foundation.content.consume
import androidx.compose.foundation.content.contentReceiver
import androidx.compose.foundation.content.hasMediaType
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.input.TextFieldLineLimits
import androidx.compose.foundation.text.input.TextFieldState
import androidx.compose.foundation.layout.statusBars
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInWindow
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.TextButton
import androidx.compose.foundation.selection.toggleable
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.withStyle
import androidx.compose.material3.IconButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.foundation.indication
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.ripple
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.ui.layout.layout
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.foundation.layout.windowInsetsPadding
import kotlinx.coroutines.withContext
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntRect
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Popup
import androidx.compose.ui.window.PopupPositionProvider
import androidx.compose.ui.window.PopupProperties
import com.wrenchware.messages.contacts.SharedContact
import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.DraftReply
import com.wrenchware.messages.model.Member
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.model.OutgoingFile
import com.wrenchware.messages.model.Route
import com.wrenchware.messages.model.RouteWait
import com.wrenchware.messages.model.Service
import com.wrenchware.messages.ui.common.Menu
import com.wrenchware.messages.ui.common.MenuChoice
import com.wrenchware.messages.ui.common.ServiceGlyph
import com.wrenchware.messages.ui.common.Tip
import com.wrenchware.messages.ui.common.decodePicture
import com.wrenchware.messages.ui.common.ChipPictures
import com.wrenchware.messages.ui.common.CHIP_PICTURE_SIDE
import com.wrenchware.messages.ui.common.sizeWords
import com.wrenchware.messages.ui.common.previewOf
import com.wrenchware.messages.ui.theme.BubbleColours
import com.wrenchware.messages.ui.theme.Grid
import com.wrenchware.messages.ui.theme.LocalDark
import java.time.LocalDateTime

fun Member.routeName(): String = when {
    service == Service.GoogleMessages && route == Route.Rcs -> "RCS"
    service == Service.GoogleMessages && route == Route.Sms -> "SMS"
    else -> service.title
}

/** A merge's route as Send using and Details name it: Google's with its route, the rest by service. */
fun Member.serviceName(): String = if (service == Service.GoogleMessages) "Google Messages · ${routeName()}" else service.title

/**
 * What tells a route from another of a merge's that Send using would name the same: a person's two numbers on one Voice
 * account would otherwise be two identical "Google Voice" rows. The field's words stay the service's alone: the route
 * button beside it shows no service, and in a phone's width even "Google Voice · …0168" is cut off before the digits that
 * differ, so the number is said in the menu and the button's words instead.
 */
class RouteDetail(
    /** On one line, under the route's name in Send using ("+1 312-555-0168"). */
    val line: String,
    /** After the route's name in words ("Google Voice to +1 312-555-0168"): the button's spoken label and tooltip, and the pin row. */
    val suffix: String,
)

/**
 * [member]'s [RouteDetail], or null when no other route reads the same or nothing tells them apart. The account when the person is on two of that
 * service's, as the PC's ServiceRouteLabel adds one ("Account 2": the phone is told no account's name); then the number or Instagram name where the
 * routes' differ; else the PC's fallbacks, kind then name: a Messenger chat beside its private one, two of Google's threads at one number (Google can
 * list one person under several identities).
 */
fun routeDetail(chat: Chat, member: Member): RouteDetail? {
    val name = member.serviceName()
    val twins = chat.members.filter { (if (member.chatId != null) it.chatId != member.chatId else it !== member) && it.serviceName() == name }
    if (twins.isEmpty()) return null
    val accounts = (chat.members + chat.callOnly).filter { it.service == member.service }.mapNotNull { it.accountId }.distinct().sorted()
    val account = member.accountId?.takeIf { accounts.size > 1 }?.let { "Account ${accounts.indexOf(it) + 1}" }
    fun key(m: Member) = m.phone?.takeIf(String::isNotBlank)?.let { com.wrenchware.messages.live.MergeSuggestions.phoneKey(it) ?: it }
    val number = key(member)?.takeIf { own -> twins.any { key(it) != own } }?.let { phoneText(member.phone!!) }
    val handle = member.instagramName?.takeIf { own -> number == null && twins.any { it.instagramName != own } }?.let { "@$it" }
    val kind = "Private chat".takeIf { number == null && handle == null && member.encrypted && twins.any { !it.encrypted } }
    val title = member.title?.takeIf { own -> account == null && number == null && handle == null && kind == null && own.isNotBlank() && twins.any { it.title != own } }
    val reach = number ?: handle
    val apart = kind ?: title
    if (account == null && reach == null && apart == null) return null
    return RouteDetail(
        line = listOfNotNull(account, reach ?: apart).joinToString(" · "),
        suffix = (account?.let { " · $it" } ?: "") + (reach?.let { " to $it" } ?: "") + (apart?.let { " · $it" } ?: ""),
    )
}

/** The field's words before anything is typed, naming the route the next message goes by as Google Messages' field does. */
fun Member.placeholder(): String = when {
    service == Service.GoogleMessages && route == Route.Rcs -> "RCS message"
    service == Service.GoogleMessages && route == Route.Sms -> "Text message"
    // Not yet known whether RCS or SMS: neither is claimed.
    service == Service.GoogleMessages -> "Message"
    else -> service.title
}

/**
 * The field's words for [via], or with no route yet (a merge's look-back under way) none claimed; when that look-back could not tell where the
 * person last wrote ([RouteWait.Unchecked]), the PC's words to choose one.
 */
fun placeholderOf(via: Member?, wait: RouteWait?): String = via?.placeholder() ?: if (wait == RouteWait.Unchecked) "Choose a service in Send using" else "Message"

/**
 * The composer, on the conversation's margins: the pill from the left margin and Send (or the mic) on the right one, in
 * line with the bubbles' edges. Both are 48 dp tall, so they share one centre line until the field grows. Send takes
 * the sent bubbles' colour.
 */
@android.annotation.SuppressLint("NewApi")
@Composable
fun Composer(
    chat: Chat,
    /** The route the next message goes by; null with none yet (ComposerSession.via): no service named, and Send says to choose one. */
    via: Member?,
    onVia: (Member) -> Unit,
    /** The words, with the cursor: the screen holds them (a draft, words given back, a send that empties them) and shares them as they change. */
    field: TextFieldState,
    /** The message the next send answers (kept with the draft): drawn from the thread when it is loaded, from the draft's one line when not. */
    replyTo: DraftReply?,
    onCancelReply: () -> Unit,
    /** The words of the message being edited, with the box holding them; null when not editing. Send saves the edit, and nothing else can go with it. */
    editing: String? = null,
    onCancelEdit: () -> Unit = {},
    savingEdit: Boolean = false,
    onSend: () -> Unit,
    modifier: Modifier = Modifier,
    /** Files picked to go with the next send, shown above the field. */
    attached: List<OutgoingFile> = emptyList(),
    onPhotos: () -> Unit = {},
    onFiles: () -> Unit = {},
    /** + → Contact: the phone's contact picker, whose pick joins [attached] as a contact card (SharedContact). */
    onContact: () -> Unit = {},
    onRemoveAttached: (OutgoingFile) -> Unit = {},
    /** A file waiting to go moved from one place among [attached] to another (a long press and a drag): they go in that order. */
    onMoveAttached: (Int, Int) -> Unit = { _, _ -> },
    /** When the next send goes, chosen with a long press on Send; null to send now. [onSchedule] null: Send later is not offered (the server does not keep it). */
    schedule: LocalDateTime? = null,
    onSchedule: ((LocalDateTime?) -> Unit)? = null,
    /** Send later takes the files attached too (a server of protocol 37); false keeps it for words alone, and files go now. */
    laterTakesFiles: Boolean = false,
    /** A voice message recorded here, handed back to wait with the next send; null: the mic is not offered. */
    onVoice: ((OutgoingFile) -> Unit)? = null,
    /** "Always send with" for a merged conversation: the member chat id to pin, or null to take the pin off; null offers none. */
    onPin: ((String?) -> Unit)? = null,
    /** Words about something that did not go as asked (the microphone refused, a recording too short). */
    onNotice: (String) -> Unit = {},
    /** Pictures the keyboard put in (Gboard's GIFs and stickers, a pasted image), to join the next send as picked files do. */
    onReceived: (List<android.net.Uri>, Any) -> Unit = { _, _ -> },
    /** The camera and photos screen's picks (CameraScreen): tapped photos arrive by [onGalleryPicked] and leave by [onGalleryUnpicked]; null keeps its picker away. */
    gallery: GalleryPicks? = null,
    onGalleryPicked: (List<android.net.Uri>) -> Unit = {},
    onGalleryUnpicked: (List<android.net.Uri>) -> Unit = {},
    /** A photo or clip the app's own camera took (InAppCamera.kt), in its cache, to join the next send as a picked one does. */
    onShot: (android.net.Uri) -> Unit = {},
    /** The largest clip the conversation takes, as its service says (ComposerSession.clipLimit): the camera offers Video only with one, and stops there. */
    clipLimit: Long? = null,
    /** The camera screen opened: what it may record is asked again. */
    onCameraOpened: () -> Unit = {},
    /** Send later's Repeat, for a Hermes thread on a server that keeps repeats: the words go to [onRepeat]; null offers none. */
    onRepeat: ((String) -> Unit)? = null,
    /**
     * Send's change-of-service card, shown in the reply bar's place while Send waits on it: [onRouteSend] sends, keeping the route as "Always use"
     * when asked; [onRouteCancel] (or Back) leaves everything as it was. Send beside the field answers it as the card's Send does.
     */
    routeAsk: RouteAsk? = null,
    onRouteSend: (keep: Boolean) -> Unit = {},
    onRouteCancel: () -> Unit = {},
) {
    val text = field.text
    var choosing by remember { mutableStateOf(false) }
    // The card's "Always use" box, fresh for each card: Send beside the field answers with it too.
    var keepRoute by remember(routeAsk) { mutableStateOf(false) }
    if (choosing && onSchedule != null) SendLaterSheet(onPick = { onSchedule(it); choosing = false }, onDismiss = { choosing = false },
        // A repeat is words alone: not offered while files wait to go.
        onRepeat = onRepeat?.takeIf { attached.isEmpty() }?.let { repeat -> { choosing = false; repeat(field.text.toString().trim()) } })
    // With no route yet, no service's colour is claimed either.
    val bubble = via?.let { BubbleColours.sent(it.service, it.route, LocalDark.current) } ?: MaterialTheme.colorScheme.primary
    val bubbleInk = BubbleColours.sentInk(bubble)
    // No emoji button or panel of its own: the keyboard's emoji key does that, and the field keeps the room for words. A panel
    // swapped with the keyboard would also move the composer each time one took the other's place.
    val keyboard = LocalSoftwareKeyboardController.current
    val focusManager = LocalFocusManager.current
    // The camera and photos screen (CameraScreen.kt), open from the photo button or the + menu's Camera.
    // Its embedded picker keeps its checks while the screen comes and goes; a phone without one gets the full picker in its place.
    var cameraScreen by remember { mutableStateOf(false) }
    var cameraPressed by remember { mutableLongStateOf(0L) }
    var galleryFailed by remember { mutableStateOf(false) }
    var galleryDone by remember { mutableIntStateOf(0) }
    val pickerState = if (embeddedPickerAvailable && gallery != null)
        rememberGalleryState(gallery, onGalleryPicked, onGalleryUnpicked, onFailed = { galleryFailed = true }, onDone = { galleryDone++ }) else null
    // The app's own camera (InAppCamera.kt): asked for the first time the screen opens, as Google Messages asks.
    val camera = rememberCameraAccess()
    fun openCamera() {
        cameraPressed = SystemClock.uptimeMillis()
        keyboard?.hide(); focusManager.clearFocus()
        if (!camera.granted && !camera.refused && !camera.asked) camera.ask()
        // A picker whose checks no longer match the chips (one taken away, or sent, while it was closed) is started afresh with those still attached.
        if (pickerState != null && gallery != null && pickerState.selectedMedia != gallery.wanted) gallery.generation++
        cameraScreen = true
        onCameraOpened()
    }
    // Closed, it goes back to the conversation with what was picked waiting by the field, and the keyboard stays down: Send
    // is beside them, and calling the keyboard back as the picker lets go of the focus makes it come up, drop and come up again.
    if (cameraScreen) {
        CameraScreen(
            clipLimit = clipLimit, access = camera, picker = pickerState, picks = gallery, pickerFailed = galleryFailed,
            onShot = onShot, onNotice = onNotice, onAllPhotos = onPhotos,
            done = galleryDone, onDismiss = { cameraScreen = false }, openedAt = cameraPressed,
        )
    }
    // The microphone: asked for once, when the mic is first tapped.
    val context = LocalContext.current
    val recorder = remember { VoiceRecorder(context) }
    var recording by remember { mutableStateOf(false) }
    DisposableEffect(recorder) { onDispose { recorder.cancel() } }
    // Leaving the app ends a recording: Android silences the microphone in the background, and Stop would send a silent tail.
    LifecycleEventEffect(Lifecycle.Event.ON_STOP) { if (recording) { recorder.cancel(); recording = false; onNotice(VoiceRecorder.STOPPED_AWAY) } }
    // Send answers with the phone's confirm feel; a recording that cannot be made, or the microphone refused, with its reject feel.
    val haptics = LocalHapticFeedback.current
    fun refused(words: String) { haptics.performHapticFeedback(HapticFeedbackType.Reject); onNotice(words) }
    fun finish() {
        recording = false
        recorder.stop().fold(
            onSuccess = { file -> if (file == null) refused(VoiceRecorder.TOO_SHORT) else onVoice?.invoke(file) },
            onFailure = { refused(VoiceRecorder.COULD_NOT_FINISH) },
        )
    }
    fun record() {
        keyboard?.hide()
        recording = recorder.start(onLimit = { finish(); onNotice(VoiceRecorder.LIMIT_REACHED) })
        if (!recording) refused(VoiceRecorder.COULD_NOT_START)
    }
    val microphone = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) record() else refused(VoiceRecorder.NO_PERMISSION)
    }
    Column(modifier.fillMaxWidth()) {
        Column(Modifier.fillMaxWidth().padding(horizontal = Grid.margin).padding(top = 4.dp, bottom = 8.dp)) {
            // Each of these shrinks away showing what it last showed: drawn from what is there now, it would be empty as it began
            // to close, so the composer would lose its height in one frame and the thread drop by it (171 px for the reply bar).
            val shownEdit = lastShown(editing)
            AnimatedVisibility(editing != null) { shownEdit?.let { EditBar(it, onCancelEdit) } }
            val shownReply = lastShown(replyTo)
            AnimatedVisibility(replyTo != null) {
                shownReply?.let { reply -> ReplyBar(reply, chat.messages.firstOrNull { it.id == reply.messageId }, chat.group, onCancelReply) }
            }
            // In the reply bar's place, which a reply never needs (its route is fixed). Shown at once, without motion.
            if (routeAsk != null) RouteAskCard(chat, routeAsk, keepRoute, onKeep = { keepRoute = it }, onSend = { onRouteSend(keepRoute) }, onCancel = onRouteCancel)
            BackHandler(enabled = routeAsk != null) { onRouteCancel() }
            val shownAttached = lastShown(attached.takeIf { it.isNotEmpty() })
            AnimatedVisibility(attached.isNotEmpty()) { shownAttached?.let { Attached(it, onRemoveAttached, onMoveAttached) } }
            // A send kept for later says when it goes, above the field, until it is sent or set aside; with files too, so a time chosen on a server that keeps
            // words only can be cleared (Send then says why it waits).
            val later = schedule
            val shownLater = lastShown(later)
            AnimatedVisibility(later != null) { if (shownLater != null && onSchedule != null) SendsAt(shownLater, onEdit = { choosing = true }, onClear = { onSchedule(null) }) }
            Row(verticalAlignment = Alignment.Bottom) {
                // Photos and videos (Android's photo picker, which needs no permission) or any file.
                var attach by remember { mutableStateOf(false) }
                // A tap on + while the menu is open reaches the menu first, as a touch outside it, and closes it: that same tap must not open it again.
                var closedAt by remember { mutableLongStateOf(0L) }
                BackHandler(enabled = attach) { attach = false }
                // One pill, as Google Messages' composer (2026): + at its start, the words, then emoji and the gallery at its end, with Send outside it.
                // Its buttons sit on its bottom line, so they stay by the last line as the words grow.
                Surface(
                    color = MaterialTheme.colorScheme.surfaceContainerHigh,
                    shape = RoundedCornerShape(Grid.control / 2),
                    modifier = Modifier.weight(1f).animateContentSize(MaterialTheme.motionScheme.defaultSpatialSpec()).testTag("compose.field"),
                ) { Row(verticalAlignment = Alignment.Bottom, modifier = Modifier.heightIn(min = Grid.control)) {
                    Box {
                        // Google's outlined add-circle, squishing as Material's icon buttons do while pressed. While recording, it is where the recording is
                        // thrown away. While the menu is open the + turns into a cross that closes it.
                        val turn by animateFloatAsState(if (attach) 45f else 0f, MaterialTheme.motionScheme.defaultSpatialSpec(), label = "attach turn")
                        Tip(if (recording) "Discard the recording" else "Attach") {
                            IconButton(
                                onClick = {
                                    if (recording) { recorder.cancel(); recording = false }
                                    else if (SystemClock.uptimeMillis() - closedAt > 300) attach = !attach
                                },
                                shapes = IconButtonDefaults.shapes(),
                                modifier = Modifier.size(Grid.control).testTag(if (recording) "compose.discard" else "compose.add"),
                            ) {
                                val tint = MaterialTheme.colorScheme.onSurfaceVariant
                                if (recording) Icon(Symbols.DeleteOutline, "Discard the recording", tint = tint)
                                else Icon(Symbols.AddCircleOutline, "Attach", Modifier.rotate(turn), tint = tint)
                            }
                        }
                        AttachMenu(
                            open = attach && !recording,
                            onDismiss = { attach = false; closedAt = SystemClock.uptimeMillis() },
                            onCamera = { attach = false; openCamera() },
                            onPhotos = { attach = false; onPhotos() },
                            onFiles = { attach = false; onFiles() },
                            onContact = { attach = false; onContact() },
                        )
                    }
                    if (recording) RecordingField(recorder, Modifier.weight(1f).heightIn(min = Grid.control).testTag("compose.recording"))
                    else {
                        // A merged conversation's route is chosen with a round button at the pill's end, out of the words'
                        // way. A reply goes through the conversation its message came in on, so while one is held the button
                        // shows that service and is not pressed (the PC's CanChooseRoute); it stays in its place, so the words
                        // do not move.
                        val routed = chat.merged && chat.members.size > 1
                        val choosable = routed && replyTo == null
                        var routes by remember { mutableStateOf(false) }
                        // A reply held while the menu is open closes it for good, rather than leaving it to come back when the reply is cancelled.
                        LaunchedEffect(choosable) { if (!choosable) routes = false }
                        // The menu keeps the keyboard, so it does not take Back itself: Back closes it rather than the conversation.
                        BackHandler(enabled = routes) { routes = false }
                        val pinned = via != null && chat.pinnedRoute == via.chatId
                        // A person's two routes that read the same are told apart by the number the next message goes to.
                        val detail = if (routed && via != null) routeDetail(chat, via) else null
                        val told = detail?.suffix.orEmpty()
                        val typed = text.isNotEmpty()
                        val placeholderShown by animateFloatAsState(if (typed) 0f else 1f, MaterialTheme.motionScheme.defaultEffectsSpec(), label = "placeholder")
                        Box(Modifier.weight(1f)) {
                            BasicTextField(
                                state = field,
                                inputTransformation = EmoticonInput,
                                textStyle = MaterialTheme.typography.bodyLarge.copy(color = MaterialTheme.colorScheme.onSurface),
                                cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                                lineLimits = TextFieldLineLimits.MultiLine(maxHeightInLines = 6),
                                // Sentences start with a capital and words are corrected as typed, as in Google Messages.
                                // Enter stays a new line.
                                keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(
                                    capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Sentences, autoCorrectEnabled = true,
                                    keyboardType = androidx.compose.ui.text.input.KeyboardType.Text,
                                ),
                                // The field tells the keyboard it takes pictures, so Gboard's GIF and sticker buttons put
                                // theirs in; anything else it hands on as words.
                                modifier = Modifier.padding(top = 12.dp, bottom = 12.dp).fillMaxWidth()
                                    .contentReceiver { content ->
                                        if (!content.hasMediaType(MediaType.Image) && !content.clipMetadata.clipDescription.hasMimeType("video/*")) return@contentReceiver content
                                        val uris = mutableListOf<android.net.Uri>()
                                        val rest = content.consume { item -> item.uri?.let { uris += it } != null }
                                        // The content goes with them: the keyboard's right to read them lasts as long as it does.
                                        if (uris.isNotEmpty()) onReceived(uris, content)
                                        rest
                                    },
                            )
                            // The route the next message goes by, as Google's field names it ("RCS message", "Text message"). A tap on the words falls
                            // through to the field under them: they are where a thumb lands to start typing.
                            if (placeholderShown > 0f) Text(
                                placeholderOf(via, chat.routeWait),
                                style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1, overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.padding(vertical = 12.dp).graphicsLayer { alpha = placeholderShown }.testTag("compose.placeholder"),
                            )
                        }
                        // The camera and the phone's photos, on a screen of their own (CameraScreen.kt), as Google Messages'.
                        Tip("Camera and photos") {
                            IconButton(
                                onClick = { openCamera() },
                                shapes = IconButtonDefaults.shapes(),
                                modifier = Modifier.size(Grid.control).testTag("compose.gallery"),
                            ) { Icon(Symbols.Image, "Camera and photos", tint = MaterialTheme.colorScheme.onSurfaceVariant) }
                        }
                        // The service, last in the pill, beside Send: the menu opens from it.
                        if (routed) Box {
                            RouteButton(via, told, pinned, enabled = choosable, onClick = { routes = true })
                            RouteMenu(chat, via, open = routes && choosable, onDismiss = { routes = false },
                                onVia = { onVia(it); routes = false }, onPin = onPin?.let { pin -> { id: String? -> pin(id); routes = false } })
                        }
                    }
                } }
                Spacer(Modifier.width(8.dp))
                val hasText = text.isNotBlank() || attached.isNotEmpty()
                // With nothing to send it is the voice message button, in the same service colour as Send and the sent
                // bubbles (the wallpaper's third accent, Google Messages' choice since June 2026, clashes beside them), so
                // only its glyph changes as words arrive.
                val fill by animateColorAsState(bubble, MaterialTheme.motionScheme.defaultEffectsSpec(), label = "send")
                // A long press on Send keeps the message for later, as Google Messages does: with its files where the server keeps them, else words only.
                val canLater = onSchedule != null && if (attached.isEmpty()) text.isNotBlank() else laterTakesFiles
                SendButton(
                    if (recording) bubble else fill, Modifier.testTag("compose.send"),
                    enabled = !savingEdit && (hasText || recording || onVoice != null),
                    onClick = {
                        when {
                            recording -> finish()
                            routeAsk != null -> { haptics.performHapticFeedback(HapticFeedbackType.Confirm); onRouteSend(keepRoute) }
                            editing != null || hasText -> { haptics.performHapticFeedback(HapticFeedbackType.Confirm); onSend() }
                            context.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED -> record()
                            else -> microphone.launch(Manifest.permission.RECORD_AUDIO)
                        }
                    },
                    onLongClick = if (canLater && !recording && editing == null) ({ choosing = true }) else null,
                ) {
                    // The voice message's waveform (Google's mark for it) turns into Send as the first letter arrives, with a quick turn and scale; while
                    // recording it is Stop.
                    AnimatedContent(
                        if (editing != null) 4 else if (recording) 3 else if (!hasText) 0 else if (later != null) 2 else 1,
                        transitionSpec = { (scaleIn(initialScale = 0.6f) + fadeIn()) togetherWith (scaleOut(targetScale = 0.6f) + fadeOut()) },
                        label = "send icon",
                    ) { state ->
                        when (state) {
                            4 -> Icon(Symbols.Check, "Save the edit", tint = bubbleInk)
                            3 -> Icon(Symbols.Stop, "Stop recording", tint = bubbleInk)
                            2 -> Icon(Symbols.ScheduleSend, "Schedule", tint = bubbleInk)
                            1 -> Icon(Symbols.Send, "Send", tint = bubbleInk)
                            else -> Icon(Symbols.GraphicEq, "Record a voice message", tint = bubbleInk)
                        }
                    }
                }
            }
        }
    }
}

/** [value] while there is one, and after it goes the last there was, for something to show as it animates away. */
@Composable
private fun <T : Any> lastShown(value: T?): T? {
    val last = remember { arrayOfNulls<Any>(1) }
    if (value != null) last[0] = value
    @Suppress("UNCHECKED_CAST")
    return (value ?: last[0]) as T?
}

/**
 * Send, kept its own button for the long press (Send later) that Material's icon buttons do not take; pressed, it squishes from a circle to a rounded
 * square as they do (their small pressed corner).
 */
@Composable
private fun SendButton(fill: Color, modifier: Modifier, enabled: Boolean = true, onClick: () -> Unit, onLongClick: (() -> Unit)? = null, content: @Composable () -> Unit) {
    val interactions = remember { MutableInteractionSource() }
    val pressed by interactions.collectIsPressedAsState()
    val corner by animateDpAsState(if (pressed) 8.dp else Grid.control / 2, MaterialTheme.motionScheme.fastSpatialSpec(), label = "send corner")
    Box(
        modifier.size(Grid.control).clip(RoundedCornerShape(corner)).background(fill)
            .combinedClickable(interactionSource = interactions, indication = ripple(), enabled = enabled, onClick = onClick, onLongClick = onLongClick),
        contentAlignment = Alignment.Center,
    ) { content() }
}

/**
 * What + attaches, as Google Messages' + menu: a container of its own holding a pill button, icon and words, for each
 * thing the app really attaches. It springs up from + with the expressive motion and shrinks back into it; a touch outside
 * or Back closes it. It does not take the focus, so the keyboard stays up behind it.
 */
@Composable
private fun AttachMenu(open: Boolean, onDismiss: () -> Unit, onCamera: () -> Unit, onPhotos: () -> Unit, onFiles: () -> Unit, onContact: () -> Unit) {
    val shown = remember { MutableTransitionState(false) }
    shown.targetState = open
    // Kept in the window until it has finished shrinking away.
    if (!shown.currentState && !shown.targetState) return
    val gap = with(LocalDensity.current) { 8.dp.roundToPx() }
    val rtl = LocalLayoutDirection.current == LayoutDirection.Rtl
    val motion = MaterialTheme.motionScheme
    Popup(popupPositionProvider = remember(gap) { AboveStart(gap) }, onDismissRequest = onDismiss, properties = PopupProperties(focusable = false)) {
        // From the + it rises out of: its bottom corner on that side.
        val origin = TransformOrigin(if (rtl) 1f else 0f, 1f)
        AnimatedVisibility(
            shown,
            enter = scaleIn(motion.defaultSpatialSpec(), initialScale = 0.6f, transformOrigin = origin) + fadeIn(motion.defaultEffectsSpec()),
            exit = scaleOut(motion.fastSpatialSpec(), targetScale = 0.6f, transformOrigin = origin) + fadeOut(motion.fastEffectsSpec()),
        ) {
            val colours = MaterialTheme.colorScheme
            // The pills' corners and the container's are concentric: the container's radius is a pill's plus the space around it.
            val padding = 8.dp
            val height = ButtonDefaults.MediumContainerHeight
            Surface(
                color = colours.surfaceContainer,
                shape = RoundedCornerShape(height / 2 + padding),
                shadowElevation = 3.dp,
                modifier = Modifier.testTag("compose.attach"),
            ) {
                // As wide as the longest words, both pills the same width with their icons in one line.
                Column(Modifier.width(IntrinsicSize.Max).padding(padding), verticalArrangement = Arrangement.spacedBy(padding)) {
                    // The camera on its own, as Google Messages added it in July 2025, so the gallery need not open the camera to be used.
                    AttachPill(Symbols.PhotoCamera, "Camera", onCamera, Modifier.testTag("compose.attach.camera"))
                    AttachPill(Symbols.Image, "Photos and videos", onPhotos, Modifier.testTag("compose.attach.photos"))
                    AttachPill(Symbols.AttachFile, "Files", onFiles, Modifier.testTag("compose.attach.files"))
                    // A contact card from the phone's contacts (SharedContact), as Google Messages' + menu has.
                    AttachPill(Symbols.Person, "Contact", onContact, Modifier.testTag("compose.attach.contact"))
                }
            }
        }
    }
}

/** One of the + menu's choices: Material's medium pill button on the brightest surface, as Settings' rows are on their ground, squishing while pressed. */
@Composable
private fun AttachPill(icon: androidx.compose.ui.graphics.vector.ImageVector, words: String, onClick: () -> Unit, modifier: Modifier = Modifier) {
    val height = ButtonDefaults.MediumContainerHeight
    Button(
        onClick = onClick,
        shapes = ButtonDefaults.shapesFor(height),
        colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.surfaceBright, contentColor = MaterialTheme.colorScheme.onSurface),
        contentPadding = ButtonDefaults.contentPaddingFor(height),
        modifier = modifier.fillMaxWidth().heightIn(min = height),
    ) {
        Icon(icon, null, Modifier.size(ButtonDefaults.iconSizeFor(height)))
        Spacer(Modifier.width(ButtonDefaults.iconSpacingFor(height)))
        Text(words, style = ButtonDefaults.textStyleFor(height), maxLines = 1)
        // The button centres what it holds; this keeps the icons and words of both pills on one starting line.
        Spacer(Modifier.weight(1f))
    }
}

/** Puts a popup just above its anchor, lined up with the anchor's start edge. */
private class AboveStart(private val gap: Int) : PopupPositionProvider {
    override fun calculatePosition(anchorBounds: IntRect, windowSize: IntSize, layoutDirection: LayoutDirection, popupContentSize: IntSize): IntOffset {
        val x = if (layoutDirection == LayoutDirection.Rtl) anchorBounds.right - popupContentSize.width else anchorBounds.left
        val y = anchorBounds.top - gap - popupContentSize.height
        return IntOffset(x.coerceIn(0, (windowSize.width - popupContentSize.width).coerceAtLeast(0)), y.coerceAtLeast(0))
    }
}

/** The message being edited, margin to margin above the composer, with the PC's accent edge as a rounded bar. */
@Composable
private fun EditBar(original: String, onCancel: () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier
            .fillMaxWidth()
            .padding(bottom = 8.dp)
            .clip(RoundedCornerShape(Grid.radius))
            .background(MaterialTheme.colorScheme.surfaceContainer)
            .padding(start = 12.dp)
            .testTag("composer.editing"),
    ) {
        Box(Modifier.width(4.dp).height(36.dp).clip(CircleShape).background(MaterialTheme.colorScheme.primary))
        Column(Modifier.weight(1f).padding(start = 12.dp, top = 8.dp, bottom = 8.dp)) {
            Text("Editing message", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary)
            Text(original, style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = androidx.compose.ui.text.style.TextOverflow.Ellipsis)
        }
        IconButton(onClick = onCancel, modifier = Modifier.testTag("composer.editing.cancel")) { Icon(Symbols.Close, "Cancel the edit") }
    }
}

/**
 * Send's change-of-service card: "Send with Messenger?", what the last message went by (or, for a pinned route, that the person last wrote by
 * another service), each service named in its colour as it reads on the card, then Cancel and Send in the route's send colour. A change offers
 * "Always use for <name>", which keeps the route as it sends.
 */
@Composable
private fun RouteAskCard(chat: Chat, ask: RouteAsk, keep: Boolean, onKeep: (Boolean) -> Unit, onSend: () -> Unit, onCancel: () -> Unit) {
    val dark = LocalDark.current
    // A filled card's own colour, which the names are made readable on.
    val card = MaterialTheme.colorScheme.surfaceContainerHighest
    val route = ask.route.route
    val title = buildAnnotatedString {
        append("Send with ")
        withStyle(SpanStyle(color = BubbleColours.tagInk(ask.route.service, route, dark, card))) { append(routeWords(chat, ask.route, route)) }
        append("?")
    }
    val line = buildAnnotatedString {
        append(if (ask.kind == RouteAskKind.Change) "Your last message went by " else "\"Always use\" is on for ${chat.title}. Their last message came by ")
        withStyle(SpanStyle(color = BubbleColours.tagInk(ask.other.service, ask.otherRoute, dark, card), fontWeight = FontWeight.SemiBold)) {
            append(routeWords(chat, ask.other, ask.otherRoute))
        }
        append(".")
    }
    val bubble = BubbleColours.sent(ask.route.service, route, dark)
    Card(
        colors = CardDefaults.cardColors(containerColor = card),
        modifier = Modifier.fillMaxWidth().padding(bottom = 8.dp).testTag("compose.routeAsk")
            .semantics { liveRegion = LiveRegionMode.Polite },
    ) {
        Column(Modifier.padding(start = 16.dp, end = 8.dp, top = 12.dp, bottom = 4.dp)) {
            Text(title, style = MaterialTheme.typography.titleSmall, modifier = Modifier.padding(end = 8.dp))
            Text(line, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(top = 2.dp, end = 8.dp))
            if (ask.kind == RouteAskKind.Change) Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.padding(top = 4.dp).clip(RoundedCornerShape(Grid.radius))
                    .toggleable(keep, role = Role.Checkbox, onValueChange = onKeep).padding(end = 8.dp).testTag("compose.routeAsk.keep"),
            ) {
                Checkbox(checked = keep, onCheckedChange = null, modifier = Modifier.padding(12.dp))
                // The number in place of the name where another route has the same service, as Send using's pin says it.
                Text("Always use for ${routeDetail(chat, ask.route)?.line ?: chat.title}", style = MaterialTheme.typography.bodyMedium)
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp, Alignment.End)) {
                TextButton(onClick = onCancel, modifier = Modifier.testTag("compose.routeAsk.cancel")) { Text("Cancel") }
                Button(
                    onClick = onSend,
                    colors = ButtonDefaults.buttonColors(containerColor = bubble, contentColor = BubbleColours.sentInk(bubble)),
                    modifier = Modifier.testTag("compose.routeAsk.send"),
                ) { Text("Send") }
            }
        }
    }
}

@Composable
private fun ReplyBar(reply: DraftReply, loaded: Message?, group: Boolean, onCancel: () -> Unit) {
    // Decided as the bar appears: a saved reply whose message loads a moment later keeps the words it opened with rather than changing under the eye.
    val message = remember(reply.messageId) { loaded }
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier
            .fillMaxWidth()
            .padding(bottom = 8.dp)
            .clip(RoundedCornerShape(Grid.radius))
            .background(MaterialTheme.colorScheme.surfaceContainer)
            .padding(start = 12.dp),
    ) {
        Box(Modifier.width(4.dp).height(36.dp).clip(CircleShape).background(MaterialTheme.colorScheme.primary))
        Column(Modifier.weight(1f).padding(start = 12.dp, top = 8.dp, bottom = 8.dp)) {
            Text(
                when {
                    // Chosen on the PC, or in an older page not read here yet: the draft's own line of it, under the PC's words ("Replying to message").
                    message == null -> "Replying to a message"
                    message.outgoing -> "Replying to yourself"
                    else -> "Replying to ${message.sender?.name ?: ""}"
                },
                style = MaterialTheme.typography.labelMedium, fontWeight = FontWeight.Bold,
                color = MaterialTheme.colorScheme.primary,
            )
            Text(
                message?.let { previewOf(it.copy(outgoing = false, sender = null), group) } ?: DraftRows.shownPreview(reply.preview),
                style = MaterialTheme.typography.bodyMedium, maxLines = 1, overflow = TextOverflow.Ellipsis,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        Box(Modifier.size(Grid.control).clip(CircleShape).clickable(onClick = onCancel), contentAlignment = Alignment.Center) {
            Icon(Symbols.Close, "Cancel reply", tint = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

/**
 * The way to change the service the next message goes by, at the pill's end beside Send: a ⇄ on a dial a step darker than the pill, squishing while
 * pressed and turning over when the service changes. Pinned ("Always send with"), a small pin sits on its corner. While a reply is held it is faded and
 * not pressed: the reply goes through the conversation its message came in on.
 */
@Composable
private fun RouteButton(via: Member?, told: String, pinned: Boolean, enabled: Boolean, onClick: () -> Unit) {
    val words = if (via == null) "Choose a service" else "Send using ${via.routeName()}$told" + if (pinned) ", always" else ""
    // Faded rather than greyed while a reply is held: it still says which service the reply goes by.
    val shown by animateFloatAsState(if (enabled) 1f else 0.38f, MaterialTheme.motionScheme.defaultEffectsSpec(), label = "route enabled")
    val interactions = remember { MutableInteractionSource() }
    val pressed by interactions.collectIsPressedAsState()
    // Squishes while pressed, as Material's icon buttons do.
    val squish by animateFloatAsState(if (pressed) 0.88f else 1f, MaterialTheme.motionScheme.fastSpatialSpec(), label = "route press")
    val pill = MaterialTheme.colorScheme.surfaceContainerHigh
    Tip(words) {
        // The whole 48 dp end of the pill is its touch; the dial inside is a step darker than the pill, so it reads as part
        // of the field rather than as a second Send (a tonal fill would match Send's own colour beside it).
        Box(
            Modifier.size(Grid.control).graphicsLayer { alpha = shown }.clip(CircleShape)
                .clickable(interactionSource = interactions, indication = null, enabled = enabled, onClickLabel = "Choose how to send", onClick = onClick)
                .semantics(mergeDescendants = true) { contentDescription = words }.testTag("compose.route"),
            contentAlignment = Alignment.Center,
        ) {
            Box(
                Modifier.size(ROUTE_DIAL).graphicsLayer { scaleX = squish; scaleY = squish }.clip(CircleShape)
                    .background(MaterialTheme.colorScheme.surfaceContainerHighest).indication(interactions, ripple()),
                contentAlignment = Alignment.Center,
            ) {
                // A plain ⇄ rather than the service's mark, which looks out of place in the field; the field's own words
                // name the service. It turns over when the service changes, so a change is seen where it was made.
                val turns = remember { intArrayOf(0) }
                val last = remember { arrayOf(via?.chatId to via?.service) }
                if (last[0] != (via?.chatId to via?.service)) { last[0] = via?.chatId to via?.service; turns[0]++ }
                val turn by animateFloatAsState(turns[0] * 180f, MaterialTheme.motionScheme.defaultSpatialSpec(), label = "route turn")
                Icon(Symbols.SwapHoriz, null, Modifier.size(20.dp).rotate(turn), tint = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            // Pinned: it stays the route whatever arrives elsewhere, until the pin is taken off. On the dial's lower corner, ringed in the pill's colour.
            AnimatedVisibility(
                pinned, Modifier.align(Alignment.BottomEnd).padding(end = 3.dp, bottom = 3.dp),
                enter = scaleIn() + fadeIn(), exit = scaleOut() + fadeOut(),
            ) {
                Box(
                    Modifier.size(16.dp).clip(CircleShape).background(pill).padding(2.dp).clip(CircleShape).background(MaterialTheme.colorScheme.onSurfaceVariant),
                    contentAlignment = Alignment.Center,
                ) { Icon(Symbols.PushPin, null, Modifier.size(8.dp), tint = pill) }
            }
        }
    }
}

/**
 * The PC's "Send using" for a merged conversation: each route, then "Always send with" for the one chosen. A route named
 * the same as another carries a second line saying which it is, so two Google Voice numbers do not read "Google Voice" twice.
 */
@Composable
private fun RouteMenu(chat: Chat, via: Member?, open: Boolean, onDismiss: () -> Unit, onVia: (Member) -> Unit, onPin: ((String?) -> Unit)?) {
    val pinned = via != null && chat.pinnedRoute == via.chatId
    // "Always send with" names the route chosen: with none yet, there is nothing to keep.
    val pin = onPin?.takeIf { via != null }
    val count = chat.members.size + if (pin != null) 1 else 0
    Menu(expanded = open, onDismiss = onDismiss, keepKeyboard = true) {
        chat.members.forEachIndexed { i, member ->
            MenuChoice(
                member.serviceName(),
                selected = member == via, index = i, count = count, supporting = routeDetail(chat, member)?.line,
                onClick = { onVia(member) },
                leading = { ServiceGlyph(member.service, MaterialTheme.colorScheme.onSurfaceVariant, size = 24.dp) },
            )
        }
        // The PC's "Always send with": the route stays this service until the pin is taken off, on every device.
        if (pin != null && via != null) MenuChoice(
            "Always send with ${via.routeName()}${routeDetail(chat, via)?.suffix.orEmpty()}", selected = pinned, index = chat.members.size, count = count,
            onClick = { pin(if (pinned) null else via.chatId) },
            leading = { Icon(Symbols.PushPin, null, tint = MaterialTheme.colorScheme.onSurfaceVariant) },
        )
    }
}

/**
 * The files picked for the next send, in a row above the field: a picture as its own small tile, anything else as its name on a card, each with a small
 * round x that takes it out again. A tap opens a picture full screen; a long press picks a file up, and a drag puts it elsewhere among them, as the PC's
 * waiting photos move: they go in the order shown.
 */
@Composable
private fun Attached(files: List<OutgoingFile>, onRemove: (OutgoingFile) -> Unit, onMove: (Int, Int) -> Unit) {
    val list = androidx.compose.foundation.lazy.rememberLazyListState()
    val haptics = LocalHapticFeedback.current
    val filesNow by rememberUpdatedState(files)
    val moveNow by rememberUpdatedState(onMove)
    // The file picked up, and how far it is from its own place in the row, under the finger.
    var dragged by remember { mutableStateOf<OutgoingFile?>(null) }
    var dragX by remember { mutableFloatStateOf(0f) }
    var viewing by remember { mutableStateOf<OutgoingFile?>(null) }
    // The row's places run from its start, the right in a right-to-left language; a finger moves on the screen.
    val rtl = androidx.compose.ui.platform.LocalLayoutDirection.current == androidx.compose.ui.unit.LayoutDirection.Rtl
    val along = if (rtl) -1f else 1f
    viewing?.let { file -> WaitingPictures(files.filter { it.isPicture }, file, onClose = { viewing = null }) }
    LazyRow(
        state = list,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
        modifier = Modifier.fillMaxWidth().padding(bottom = 8.dp).testTag("compose.attached"),
    ) {
        // Keyed by the file itself: keyed by place, taking one out would animate the last tile away and move the pictures
        // across the others.
        itemsIndexed(files, key = { _, file -> System.identityHashCode(file) }) { index, file ->
            val moving = dragged === file
            Box(
                Modifier
                    .then(if (moving) Modifier.zIndex(1f).graphicsLayer { translationX = dragX; scaleX = 1.06f; scaleY = 1.06f } else Modifier.animateItem())
                    .pointerInput(file) {
                        detectDragGesturesAfterLongPress(
                            onDragStart = { haptics.performHapticFeedback(HapticFeedbackType.LongPress); dragged = file; dragX = 0f },
                            onDrag = { change, amount ->
                                change.consume()
                                dragX += amount.x
                                val shown = list.layoutInfo.visibleItemsInfo
                                val me = shown.firstOrNull { it.key == System.identityHashCode(file) } ?: return@detectDragGesturesAfterLongPress
                                val middle = me.offset + me.size / 2f + dragX * along
                                val over = shown.firstOrNull { it.key != me.key && middle >= it.offset.toFloat() && middle < (it.offset + it.size).toFloat() }
                                if (over != null) {
                                    // Its place moves to the other's, and it stays under the finger.
                                    val lands = if (over.index > me.index) over.offset + over.size - me.size else over.offset
                                    dragX -= (lands - me.offset) * along
                                    moveNow(me.index, over.index)
                                }
                            },
                            onDragEnd = { dragged = null; dragX = 0f },
                            onDragCancel = { dragged = null; dragX = 0f },
                        )
                    }
                    .semantics {
                        val last = filesNow.lastIndex
                        customActions = buildList {
                            if (index > 0) add(androidx.compose.ui.semantics.CustomAccessibilityAction(if (rtl) "Move right" else "Move left") { moveNow(index, index - 1); true })
                            if (index < last) add(androidx.compose.ui.semantics.CustomAccessibilityAction(if (rtl) "Move left" else "Move right") { moveNow(index, index + 1); true })
                        }
                    },
            ) {
                if (file.isPicture) {
                    // A tile is 72 dp: decoded at a fraction of a phone camera's size, not the whole picture, and kept for the collage a send draws.
                    val image by produceState<ImageBitmap?>(null, file) { value = (ChipPictures.of(file) ?: decodePicture(file.bytes, CHIP_PICTURE_SIDE)?.also { ChipPictures.put(file, it) }) }
                    Box(Modifier.size(72.dp).clip(RoundedCornerShape(Grid.radius)).background(MaterialTheme.colorScheme.surfaceContainerHigh)
                        .clickable(onClickLabel = "View") { viewing = file }.testTag("compose.attached.picture")) {
                        image?.let { Image(it, file.name, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize()) }
                    }
                } else {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        modifier = Modifier.height(72.dp).widthIn(max = 200.dp).clip(RoundedCornerShape(Grid.radius))
                            .background(MaterialTheme.colorScheme.surfaceContainerHigh).padding(start = 12.dp, end = 28.dp),
                    ) {
                        val card = SharedContact.isCard(file.name, file.mimeType)
                        // A card picked from Files or shared in may be named otherwise than its person: its own name, as its bubble shows.
                        val cardName = remember(file) {
                            if (card && file.bytes.size <= SharedContact.READ_LIMIT) SharedContact.nameIn(String(file.bytes, Charsets.UTF_8)) else null
                        }
                        Icon(if (file.isVoiceNote) Symbols.Mic else if (card) Symbols.Person else Symbols.InsertDriveFile, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
                        Spacer(Modifier.width(8.dp))
                        Column {
                            Text(if (file.isVoiceNote) "Voice message" else if (card) cardName ?: SharedContact.shownName(file.name) else file.name,
                                style = MaterialTheme.typography.labelLarge, maxLines = 2, overflow = TextOverflow.Ellipsis)
                            val seconds = file.voiceSeconds?.toInt()
                            Text(if (seconds != null) "%d:%02d".format(seconds / 60, seconds % 60) else if (card) "Contact" else sizeWords(file.bytes.size.toLong()),
                                style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                }
                Box(
                    Modifier.align(Alignment.TopEnd).padding(4.dp).size(22.dp).clip(CircleShape)
                        .background(MaterialTheme.colorScheme.inverseSurface.copy(alpha = 0.8f)).clickable { onRemove(file) },
                    contentAlignment = Alignment.Center,
                ) {
                    Icon(Symbols.Close, "Remove ${file.name}", tint = MaterialTheme.colorScheme.inverseOnSurface, modifier = Modifier.size(14.dp))
                }
            }
        }
    }
}

/**
 * The pictures waiting to go, full screen from the one tapped, swiped between: a look before sending, as the PC opens a waiting photo in its viewer. Each is
 * decoded at the screen's size from the bytes picked; nothing is read from the server.
 */
@Composable
private fun WaitingPictures(pictures: List<OutgoingFile>, start: OutgoingFile, onClose: () -> Unit) {
    if (pictures.isEmpty()) { onClose(); return }
    androidx.compose.ui.window.Dialog(onDismissRequest = onClose, properties = androidx.compose.ui.window.DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        val pager = androidx.compose.foundation.pager.rememberPagerState(pictures.indexOfFirst { it === start }.coerceAtLeast(0)) { pictures.size }
        val side = with(androidx.compose.ui.platform.LocalDensity.current) { androidx.compose.ui.platform.LocalConfiguration.current.screenHeightDp.dp.roundToPx() }
        Box(Modifier.fillMaxSize().background(Color.Black).testTag("compose.waiting")) {
            androidx.compose.foundation.pager.HorizontalPager(pager, key = { System.identityHashCode(pictures[it]) }, pageSpacing = 12.dp, modifier = Modifier.fillMaxSize()) { page ->
                val file = pictures[page]
                val image by produceState<ImageBitmap?>(null, file) { value = withContext(kotlinx.coroutines.Dispatchers.Default) { decodePicture(file.bytes, side) } }
                Box(Modifier.fillMaxSize().clickable(onClickLabel = "Close", indication = null, interactionSource = null) { onClose() }, contentAlignment = Alignment.Center) {
                    image?.let { Image(it, file.name, contentScale = ContentScale.Fit, modifier = Modifier.fillMaxSize()) }
                }
            }
            IconButton(onClick = onClose, Modifier.align(Alignment.TopStart).windowInsetsPadding(WindowInsets.statusBars).padding(4.dp)) {
                Icon(Symbols.Close, "Close", tint = Color.White)
            }
            if (pictures.size > 1) Text("${pager.currentPage + 1} / ${pictures.size}", style = MaterialTheme.typography.labelLarge, color = Color.White.copy(alpha = 0.8f),
                modifier = Modifier.align(Alignment.TopEnd).windowInsetsPadding(WindowInsets.statusBars).padding(16.dp))
        }
    }
}

/** The service dial inside the pill's last 48 dp: as large as it can be with the pill's own 4 dp edge kept around it. */
private val ROUTE_DIAL = 38.dp
