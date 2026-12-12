package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.Manifest
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.telecom.TelecomManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Box
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.live.MergeSuggestions
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.ui.common.Menu
import com.natvlabs.messagelink.ui.common.MenuChoice
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.common.Tip

/**
 * A way to call the person of a conversation. A phone number is called at once through the phone's own calling ([number]), not
 * left typed in the dialer for another tap, or, without the permission to place calls, handed to the phone's own dialer (a Voice
 * conversation's too). A video call goes to Google Meet by number, or to the Messenger or Instagram app, opened on the conversation with the
 * person, where their own call button is one tap away.
 */
class CallWay(val label: String, val service: Service, val video: Boolean, val intent: Intent, val number: Uri? = null)

private const val MEET = "com.google.android.apps.tachyon"
private const val VOICE = "com.google.android.apps.googlevoice"
private const val MESSENGER = "com.facebook.orca"
private const val INSTAGRAM = "com.instagram.android"

/**
 * The ways [chat] can be called on this phone, the service it sends through now ([preferred]) first: each member of a merged conversation brings its
 * own. A way whose app is not installed is left out, since no web page places a call.
 */
fun callWays(context: Context, chat: Chat, preferred: Member): List<CallWay> {
    if (chat.group) return emptyList()
    val members = chat.members.sortedByDescending { it.chatId == preferred.chatId } + chat.callOnly
    val ways = mutableListOf<CallWay>()
    fun installed(intent: Intent) = intent.resolveActivity(context.packageManager) != null
    for (member in members) {
        member.phone?.let { number ->
            val tel = Uri.fromParts("tel", number, null)
            if (ways.none { !it.video && sameNumber(it, number) }) {
                // Always the phone's own dialer, a Voice conversation's number too, never Google Voice. Named by package,
                // since Voice also takes a dial request and Android could otherwise ask which app or let Voice have it.
                val dialer = Intent(Intent.ACTION_DIAL, tel).apply { defaultDialer(context)?.let(::setPackage) }
                val way = dialer.takeIf(::installed) ?: Intent(Intent.ACTION_DIAL, tel).takeIf(::installed)
                way?.let { ways += CallWay("Call", member.service, false, it, tel) }
            }
            // Google Meet keeps Duo's package and its call request by number.
            val meet = Intent("$MEET.action.CALL", tel).setPackage(MEET)
            if (ways.none { it.video && it.intent.`package` == MEET } && installed(meet)) ways += CallWay("Video call with Google Meet", member.service, true, meet)
        }
        member.messengerId?.let { id ->
            val messenger = Intent(Intent.ACTION_VIEW, Uri.parse("fb-messenger://user/$id")).setPackage(MESSENGER)
            if (installed(messenger)) ways += CallWay("Video call in Messenger", Service.Messenger, true, messenger)
        }
        member.instagramName?.let { name ->
            val instagram = Intent(Intent.ACTION_VIEW, Uri.parse("https://ig.me/m/" + Uri.encode(name))).setPackage(INSTAGRAM)
            if (installed(instagram)) ways += CallWay("Video call in Instagram", Service.Instagram, true, instagram)
        }
    }
    return ways
}

/** The way that calls [number], however each conversation happens to write it. */
fun callWayTo(ways: List<CallWay>, number: String): CallWay? = ways.firstOrNull { sameNumber(it, number) }

private fun sameNumber(way: CallWay, number: String): Boolean {
    val called = way.number?.schemeSpecificPart ?: return false
    return called == number || MergeSuggestions.phoneKey(called)?.let { it == MergeSuggestions.phoneKey(number) } == true
}

private fun defaultDialer(context: Context): String? =
    runCatching { context.getSystemService(android.telecom.TelecomManager::class.java)?.defaultDialerPackage }.getOrNull()?.takeIf { it != VOICE }

fun place(context: Context, way: CallWay): Boolean = try {
    context.startActivity(way.intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
    true
} catch (e: ActivityNotFoundException) {
    false
} catch (e: SecurityException) {
    // An app that takes the request but will not be started by another (a call screen that wants its own permission).
    false
}

/**
 * Places a call: a number is called straight away through the phone's own calling (the SIM, or the calling account the phone is set to use or
 * ask for), the permission asked the first time Call is tapped. Refused, or a phone that cannot place it, the number opens in the dialer instead.
 */
@Composable
fun rememberPlaceCall(): (CallWay) -> Unit {
    val context = LocalContext.current
    var waiting by remember { mutableStateOf<CallWay?>(null) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        waiting?.let { way -> if (!allowed || !call(context, way.number!!)) place(context, way) }
        waiting = null
    }
    return { way ->
        val number = way.number
        when {
            number == null -> place(context, way)
            context.checkSelfPermission(Manifest.permission.CALL_PHONE) == PackageManager.PERMISSION_GRANTED ->
                if (!call(context, number)) place(context, way)
            else -> { waiting = way; permission.launch(Manifest.permission.CALL_PHONE) }
        }
    }
}

private fun call(context: Context, number: Uri): Boolean = runCatching {
    context.getSystemService(TelecomManager::class.java)!!.placeCall(number, null)
}.isSuccess

/**
 * The bar's call buttons: Call and Video call, each shown only when there is such a way. One way is taken at once; several open a menu, the service the
 * conversation sends through first.
 */
@Composable
fun CallButtons(chat: Chat, preferred: Member) {
    val context = LocalContext.current
    val ways = remember(chat.members, chat.callOnly, chat.group, preferred.chatId) { callWays(context, chat, preferred) }
    CallButton(ways.filter { !it.video }, Symbols.Call, "Call", "bar.call")
    CallButton(ways.filter { it.video }, Symbols.Videocam, "Video call", "bar.video")
}

@Composable
private fun CallButton(ways: List<CallWay>, icon: ImageVector, label: String, tag: String) {
    if (ways.isEmpty()) return
    val place = rememberPlaceCall()
    var open by remember { mutableStateOf(false) }
    Box {
        Tip(label, above = false) {
            IconButton(onClick = { if (ways.size == 1) place(ways[0]) else open = true }, Modifier.testTag(tag)) { Icon(icon, label) }
        }
        CallMenu(ways, open, { open = false }, place)
    }
}

/** A choice between ways, each number named: a merged conversation's can differ, and every one of them would otherwise just say Call. */
@Composable
fun CallMenu(ways: List<CallWay>, open: Boolean, onDismiss: () -> Unit, place: (CallWay) -> Unit) {
    Menu(expanded = open, onDismiss = onDismiss) {
        ways.forEachIndexed { i, way ->
            MenuChoice(
                way.number?.let { "Call " + phoneText(it.schemeSpecificPart) } ?: way.label, selected = false, index = i, count = ways.size,
                onClick = { onDismiss(); place(way) },
                leading = { ServiceGlyph(way.service, MaterialTheme.colorScheme.onSurfaceVariant, size = 24.dp) },
            )
        }
    }
}
