package com.natvlabs.messagelink.ui.join

import com.natvlabs.messagelink.ui.theme.Symbols
import android.content.pm.PackageManager
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.Button
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import com.natvlabs.messagelink.ui.theme.Mono
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.ContextCompat
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.JoinStep
import com.natvlabs.messagelink.TailnetStep
import com.natvlabs.messagelink.protocol.ConnectionLost
import com.natvlabs.messagelink.protocol.JoinFailure
import com.natvlabs.messagelink.protocol.JoinLink
import com.natvlabs.messagelink.protocol.OpenFailure
import com.natvlabs.messagelink.protocol.PairFailure
import com.natvlabs.messagelink.protocol.ServerAddress
import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.tailnetReason
import com.natvlabs.messagelink.tailnet.PhoneTailnet
import com.natvlabs.messagelink.ui.common.WebPages

// The PC's Message Link Server dialog (src/MessageLink.App/Services/Move/ServerWords.cs, ServerSetup.cs), on the phone: the same steps and the same words,
// with "this phone" for "this PC". The phone reaches the server through Tailscale first; a typed address stays for a server on the
// same network and for the sample server on the PC. On screen it is "your Tailscale network", never "tailnet".
private object JoinWords {
    const val Title = "Connect to your Message Link Server"
    // One line, with scanning the way in: the other ways sit under it, each under its own heading.
    const val Intro = "Scan the code on your server's page to connect this phone."
    const val OrTailscale = "Or find it on your Tailscale network"
    const val OrAddress = "Or enter its address"
    const val Scan = "Scan your server's code"
    const val ScanAgain = "Scan a new code"
    const val SignIn = "Sign in to Tailscale"
    const val SignInBody = "Sign in with the Tailscale account your server uses. Message Link runs Tailscale itself, so you don't need the Tailscale app."
    const val Starting = "Starting Tailscale…"
    const val InBrowser = "Finish signing in to Tailscale on its page, then come back here."
    const val WaitingForTailscale = "Waiting for Tailscale…"
    const val OpenAgain = "Open the sign-in page"
    const val Unapproved = "Your Tailscale network asks for new devices to be approved. Approve this phone in Tailscale's admin console, under Machines, then come back here."
    const val OpenConsole = "Open the admin console"
    const val Locked = "Your Tailscale network uses Tailnet Lock. On a device that can sign, run this, then come back here:"
    const val Looking = "Looking for your server…"
    const val ServerName = "Server's name on your Tailscale network"
    const val LookAgain = "Look again"
    const val OtherAccount = "Use another account"
    const val Failed = "Tailscale couldn't start on this phone."
    const val TryAgain = "Try again"
    const val UseAddress = "Use an address instead"
    const val UseTailscale = "Use Tailscale instead"
    const val UseHomeAddress = "Use its home address instead"
    const val Address = "Address"
    const val AddressHint = "server.lan:8787"
    const val AskToJoin = "Ask to join"
    const val Join = "Join"
    const val Sample = "Look around with sample conversations"
    const val Nearby = "When you ask, Android will also ask to let Message Link reach devices on your network. Allow it, and Message Link talks to your server directly when you're home, rather than through Tailscale's relay."
    const val NoLocalNetwork = "Message Link needs permission to reach devices on your network to find the server. Allow it when asked, or in the app's settings."
    const val Asking = "Asking the server…"
    const val Joining = "Joining your server…"
    const val Waiting = "Waiting for approval"
    const val WaitingBody = "Approve this phone on the server's page. Check that it shows this code:"
    const val WaitingNote = "The request holds for 10 minutes. Cancel stops asking."
    const val Approved = "Approved"
    const val FinishBody = "Approved. Enter the finish code provided by the Message Link server."
    const val FinishHeader = "Finish code"
    const val FinishWrong = "That code doesn't match the one on the Message Link server. Enter it again."
    const val Finish = "Finish"
    const val FinishNote = "The code works for 5 minutes. Cancel stops joining."
    const val Cancel = "Cancel"
    const val BadAddress = "That isn't a server address. Type its name or address, with its port if it isn't 8787."
    const val CodeIntro = "Join only if you opened this code from your own server's page. This server will provide your conversations and receive messages you send."

    fun signedIn(user: String?) = if (user.isNullOrBlank()) "Signed in to Tailscale" else "Signed in to Tailscale as $user"
    fun signInFor(user: String) = "Sign in with the Tailscale account your server uses, $user. Message Link runs Tailscale itself, so you don't need the Tailscale app."
    fun found(server: String, online: Boolean) = if (online) "Found $server on your Tailscale network" else "$server is on your Tailscale network, but offline. Check that the server is running."
    fun notFound(server: String) = "There's no $server on your Tailscale network. Check that the server's Tailscale is on, and signed in to the same account as this phone."
    fun otherAccount(phone: String, server: String) = "This phone is signed in to Tailscale as $phone; your server belongs to $server."
    fun lockSign(nodeKey: String?) = "tailscale lock sign ${nodeKey ?: "<this phone's key>"}"
    fun joiningAt(address: ServerAddress) = "Server: $address"

    fun failure(e: Throwable): String = when (e) {
        is JoinFailure.Declined -> "The server's owner turned the request away."
        is JoinFailure.Expired -> "Nobody approved the request within 10 minutes. Ask again when someone can approve it."
        is JoinFailure.NotOffered -> when {
            e.notHome -> "The server takes requests to join only from its home network. Ask from there."
            e.noApprover -> "Nobody can approve a request on this server yet. Set a password for its page."
            else -> "This server can't take requests to join. Update the server."
        }
        is JoinFailure.Untrusted -> "The server answered in a way Message Link didn't expect, so it stopped and saved nothing. Check the address, then ask again."
        is JoinFailure.FinishMismatch -> "The finish code didn't match, so nothing was saved. Ask to join again."
        is JoinFailure.Paced -> "Too many devices are asking to join right now, or this phone just asked. Try again in a minute."
        is JoinFailure.Failed -> "The server approved this phone but couldn't add it. Ask again, or remove a device the server no longer needs."
        is OpenFailure.WrongCertificate -> "The server answered differently the second time, so Message Link stopped. Ask again."
        is OpenFailure.TooOld -> "This version of Message Link can't talk to that server. Update the server, then try again."
        is OpenFailure, is ConnectionLost -> tailnetWords(e) ?: "Message Link couldn't reach the server. Check the address, and that the server is running."
        else -> "Joined, but this phone couldn't save the server's details. Try again."
    }

    /** Why joining with a server's code ended without a device: [byAddress] whether it went to the server's home address rather than through Tailscale. */
    fun codeFailure(e: Throwable, byAddress: Boolean): String = when (e) {
        is PairFailure.CodeRefused -> "Your server didn't take this code: it was used already, or it's more than 10 minutes old. Show a new code on your server, then scan it again."
        is PairFailure.Paced -> "Your server asked to wait a moment before another try. Try again in a minute."
        is PairFailure.Full -> "Your server has reached its limit of devices. Remove one you no longer use on the server's page, then scan a new code."
        is OpenFailure.WrongCertificate -> "The server that answered isn't the one in the code, so Message Link stopped and sent it nothing. Check that you scanned your own server's code."
        is OpenFailure.TooOld -> "This version of Message Link can't talk to that server. Update the server, then try again."
        is OpenFailure.Refused -> "Your server turned this phone away. Show a new code on your server, then scan it again."
        is OpenFailure, is ConnectionLost ->
            if (byAddress) "Message Link couldn't reach your server at its home address. Check that this phone is on the same network as the server, and that the server is running."
            else tailnetWords(e) ?: "Message Link couldn't reach your server through Tailscale. Check that the server is running and its Tailscale is on."
        else -> "Joined, but this phone couldn't save the server's details. Show a new code on your server, then scan it again."
    }

    private fun tailnetWords(e: Throwable): String? = when (tailnetReason(e)) {
        TailnetUnavailable.Reason.SignedOut -> "Tailscale signed this phone out. Sign in again, then try again."
        TailnetUnavailable.Reason.Locked -> "Sign this phone for Tailnet Lock first, then try again."
        TailnetUnavailable.Reason.NoDevice -> "Message Link couldn't find the server on your Tailscale network. Check that its Tailscale is on, then try again."
        TailnetUnavailable.Reason.NoConnection -> "The server is on your Tailscale network but didn't answer. Check that it's running, then try again."
        TailnetUnavailable.Reason.Unapproved -> "Approve this phone in Tailscale's admin console, then try again."
        TailnetUnavailable.Reason.Busy -> "This phone has too many connections open. Try again in a moment."
        TailnetUnavailable.Reason.Off -> "Tailscale isn't running on this phone. Try again."
        // Only a phone that kept a server's device hears this, and asking to join keeps none yet.
        TailnetUnavailable.Reason.OtherDevice -> "Another device answered to the server's name. Check the name, then try again."
        null -> null
    }
}

/** Whether the phone's Tailscale account and the server's are both known and differ (logins compare without case). */
private fun accountsDiffer(phone: String?, server: String?) = !phone.isNullOrBlank() && !server.isNullOrBlank() && !phone.equals(server, ignoreCase = true)

/**
 * Joining a server: Tailscale and the server found on it (or a typed address), Ask to join, the server's owner's approval,
 * the finish code; or, with a server's code scanned ([InboxStore.joinCode]), straight to joining with it. [onBack] returns to the welcome, [onScan] opens the camera.
 */
@Composable
fun JoinScreen(store: InboxStore, onBack: () -> Unit, onScan: () -> Unit) {
    val context = LocalContext.current
    // On the emulator the PC's sample server is the likely one (tools\Start-SampleServer.ps1), by address; a phone starts with Tailscale.
    val emulator = remember { Build.HARDWARE == "ranchu" || Build.FINGERPRINT.contains("generic") }
    var byAddress by rememberSaveable { mutableStateOf(emulator) }
    var address by rememberSaveable { mutableStateOf(if (emulator) "10.0.2.2:8790" else "") }
    var serverName by rememberSaveable { mutableStateOf(DEFAULT_SERVER) }
    var finish by rememberSaveable { mutableStateOf("") }
    // A problem found before anything was asked (the address, the permission); the server's answers come from the store.
    var problem by remember { mutableStateOf<String?>(null) }
    val code = store.joinCode
    val error = problem ?: store.joinFailure?.takeIf { code == null }?.let { JoinWords.failure(it) }
    val step = store.joinStep
    val deviceName = remember {
        Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() } ?: Build.MODEL
    }

    // A phone that signed in to Tailscale before shows straight away where it stands; a new one waits for Sign in.
    LaunchedEffect(byAddress, code) {
        if (code == null && !byAddress && store.tailnet == TailnetStep.Idle && PhoneTailnet.known) store.followTailnet(serverName.trim(), signIn = false)
    }

    fun ask() {
        val server = ServerAddress.parse(address) ?: run { problem = JoinWords.BadAddress; return }
        problem = null
        finish = ""
        store.askToJoin(server, deviceName)
    }

    fun askThroughTailscale(server: String) {
        problem = null
        finish = ""
        store.askToJoin(ServerAddress(server, ServerAddress.DEFAULT_PORT, tailnet = true), deviceName)
    }

    // Through Tailscale the same permission decides whether, at home, the phone reaches the server across the home network
    // or through Tailscale's relays (relayed without it, direct within seconds of allowing it). It is asked here, at Ask to
    // join; a refusal still joins, through the relays.
    var tailnetServer by rememberSaveable { mutableStateOf<String?>(null) }
    val allowNearby = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) PhoneTailnet.look()
        tailnetServer?.let { askThroughTailscale(it) }
    }
    fun askThroughTailscaleAllowed(server: String) {
        if (needsLocalNetwork(context)) { tailnetServer = server; allowNearby.launch(LOCAL_NETWORK) }
        else askThroughTailscale(server)
    }

    // Android 17 drops connections to private addresses without the person's leave: asked for here, when they ask to join by address, and not before.
    val allow = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) ask() else problem = JoinWords.NoLocalNetwork
    }
    fun askAllowed() {
        if (needsLocalNetwork(context)) allow.launch(LOCAL_NETWORK) else ask()
    }

    // Joining with a code asks for the same permission: needed for the home address, and through Tailscale only for the direct path at home.
    var codeByAddress by rememberSaveable { mutableStateOf(false) }
    val allowForCode = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) PhoneTailnet.look()
        if (granted || !codeByAddress) store.joinWithCode(deviceName, codeByAddress) else problem = JoinWords.NoLocalNetwork
    }
    fun joinWithCode(viaAddress: Boolean) {
        problem = null
        codeByAddress = viaAddress
        if (needsLocalNetwork(context)) allowForCode.launch(LOCAL_NETWORK) else store.joinWithCode(deviceName, viaAddress)
    }

    fun cancel() = store.cancelJoin()

    // Back steps out of a request under way (withdrawing it), and otherwise back to the welcome.
    BackHandler { if (step == JoinStep.Address) onBack() else cancel() }

    FirstRunPage(Symbols.Dns, JoinWords.Title, onBack = if (step == JoinStep.Address) onBack else null) {
        AnimatedContent(step, label = "join") { now ->
            Column(verticalArrangement = Arrangement.spacedBy(16.dp)) {
                when (now) {
                    JoinStep.Address -> {
                        store.codeProblem?.let { Problem(it) }
                        if (code != null) CodePanel(store, code, problem, onJoin = { joinWithCode(it) }, onScan = onScan)
                        else {
                            Text(JoinWords.Intro, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            Button(onClick = { store.clearCodeProblem(); onScan() }, modifier = Modifier.fillMaxWidth().testTag("join.scan")) {
                                Icon(Symbols.QrCodeScanner, null, Modifier.size(18.dp))
                                Spacer(Modifier.size(8.dp))
                                Text(JoinWords.Scan)
                            }
                            Text(if (byAddress) JoinWords.OrAddress else JoinWords.OrTailscale, style = MaterialTheme.typography.titleSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 16.dp))
                            if (byAddress) {
                                OutlinedTextField(
                                    value = address, onValueChange = { address = it; problem = null; store.refuseJoin(null) },
                                    label = { Text(JoinWords.Address) }, placeholder = { Text(JoinWords.AddressHint) },
                                    singleLine = true, isError = error != null,
                                    supportingText = error?.let { { Text(it) } },
                                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Go, autoCorrectEnabled = false),
                                    keyboardActions = KeyboardActions(onGo = { askAllowed() }),
                                    modifier = Modifier.fillMaxWidth().testTag("join.address"),
                                )
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Spacer(Modifier.weight(1f))
                                    FilledTonalButton(onClick = { askAllowed() }, enabled = address.isNotBlank(), modifier = Modifier.testTag("join.ask")) { Text(JoinWords.AskToJoin) }
                                }
                            } else TailscalePanel(
                                store, store.tailnet, serverName, onServerName = { serverName = it; store.refuseJoin(null) }, error = error,
                                onAsk = { askThroughTailscaleAllowed(it) },
                            )
                            // Text buttons pad their words by 12 dp; pulled back so the words line up with the text above.
                            Column(Modifier.offset(x = (-12).dp)) {
                                TextButton(onClick = { byAddress = !byAddress; problem = null; store.refuseJoin(null) }, modifier = Modifier.testTag("join.switch")) {
                                    Text(if (byAddress) JoinWords.UseTailscale else JoinWords.UseAddress)
                                }
                                TextButton(onClick = { store.useSample() }, modifier = Modifier.testTag("join.sample")) { Text(JoinWords.Sample) }
                            }
                        }
                    }
                    JoinStep.Asking -> Working(if (code != null) JoinWords.Joining else JoinWords.Asking)
                    is JoinStep.Waiting -> {
                        Text(JoinWords.Waiting, style = MaterialTheme.typography.titleLarge)
                        Text(JoinWords.WaitingBody, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        Text(
                            now.code, fontFamily = Mono, fontSize = 40.sp, letterSpacing = 4.sp,
                            textAlign = TextAlign.Center, color = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp).testTag("join.code"),
                        )
                        Text(JoinWords.WaitingNote, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        Row { Spacer(Modifier.weight(1f)); TextButton(onClick = { cancel() }) { Text(JoinWords.Cancel) } }
                    }
                    is JoinStep.Finish -> {
                        Text(JoinWords.Approved, style = MaterialTheme.typography.titleLarge)
                        Text(JoinWords.FinishBody, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        // Ready to type into as the step opens, the keyboard up: the code is the only thing left to do here.
                        val typing = remember { androidx.compose.ui.focus.FocusRequester() }
                        val keyboard = androidx.compose.ui.platform.LocalSoftwareKeyboardController.current
                        LaunchedEffect(Unit) { runCatching { typing.requestFocus() }; keyboard?.show() }
                        OutlinedTextField(
                            value = finish, onValueChange = { finish = it.uppercase() },
                            label = { Text(JoinWords.FinishHeader) }, singleLine = true, isError = now.wrong,
                            supportingText = { Text(if (now.wrong) JoinWords.FinishWrong else JoinWords.FinishNote) },
                            textStyle = MaterialTheme.typography.headlineSmall.copy(fontFamily = Mono, letterSpacing = 3.sp),
                            keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Characters, autoCorrectEnabled = false, imeAction = ImeAction.Done),
                            keyboardActions = KeyboardActions(onDone = { store.typeFinish(finish) }),
                            modifier = Modifier.fillMaxWidth().focusRequester(typing).testTag("join.finish"),
                        )
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            TextButton(onClick = { cancel() }) { Text(JoinWords.Cancel) }
                            Spacer(Modifier.weight(1f))
                            Button(onClick = { store.typeFinish(finish) }, enabled = finish.count { it.isLetterOrDigit() } == 6,
                                modifier = Modifier.testTag("join.done")) { Text(JoinWords.Finish) }
                        }
                    }
                }
            }
        }
    }
}

/**
 * Joining with a scanned code: through Tailscale to the server's machine name when the code has one (signing in first, with the server's account named
 * when the code carries it), or to its home address. It goes ahead by itself once the server is found, unless the phone's Tailscale account is not the
 * server's; then the person decides. [permissionProblem] is the screen's own (Android's permission refused).
 */
@Composable
private fun CodePanel(store: InboxStore, link: JoinLink, permissionProblem: String?, onJoin: (byAddress: Boolean) -> Unit, onScan: () -> Unit) {
    val name = link.tailnetName
    // Opening a link is not consent to pair: show its destination and wait for Join, even after Tailscale is ready.
    val byAddress = store.codeByAddress
    val failure = store.joinFailure
    val needsNewCode = failure is PairFailure.CodeRefused || failure is PairFailure.Full || failure is OpenFailure.WrongCertificate
    val error = permissionProblem ?: store.joinFailure?.let { JoinWords.codeFailure(it, byAddress) }
    Text(JoinWords.CodeIntro, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
    if (!byAddress && name != null) {
        Text(JoinWords.joiningAt(link.tailnetAddress!!), style = MaterialTheme.typography.bodyLarge)
        LaunchedEffect(link) { if (store.tailnet == TailnetStep.Idle && PhoneTailnet.known) store.followTailnet(name, signIn = false) }
        TailscalePanel(store, store.tailnet, name, onServerName = {}, error = error, onAsk = { onJoin(false) }, serverUser = link.tailscaleUser, code = true)
    } else {
        val at = link.address
        if (at != null) Text(JoinWords.joiningAt(at), style = MaterialTheme.typography.bodyLarge)
        error?.let { Problem(it) }
        if (!needsNewCode) Actions { Button(onClick = { onJoin(true) }, modifier = Modifier.testTag("join.code.retry")) { Text(if (failure == null) JoinWords.Join else JoinWords.TryAgain) } }
    }
    // Trying the same code again cannot help: the server turned it away, or the code was another server's.
    if (needsNewCode) Actions { Button(onClick = { store.cancelCode(); onScan() }, modifier = Modifier.testTag("join.code.rescan")) { Text(JoinWords.ScanAgain) } }
    Column(Modifier.offset(x = (-12).dp)) {
        if (name != null && link.address != null) TextButton(onClick = { store.codeByAddress = !byAddress; store.refuseJoin(null) }, modifier = Modifier.testTag("join.code.switch")) {
            Text(if (byAddress) JoinWords.UseTailscale else JoinWords.UseHomeAddress)
        }
        TextButton(onClick = { store.cancelCode() }, modifier = Modifier.testTag("join.code.cancel")) { Text(JoinWords.Cancel) }
    }
}

/**
 * Tailscale's steps, each shown as done or as what to do: sign in (in a Custom Tab), the network's own asks (an approval, Tailnet Lock), then the server
 * found by name and Ask to join. [serverUser] is the Tailscale account the server belongs to when a code said so; otherwise the found device's Tailscale
 * account is compared. With [code], the server's name is the code's and is not typed, and the button joins rather than asks. [tailnet] is the step shown,
 * [InboxStore.tailnet] on screen; [store] takes the actions.
 */
@Composable
internal fun TailscalePanel(
    store: InboxStore, tailnet: TailnetStep, serverName: String, onServerName: (String) -> Unit, error: String?, onAsk: (String) -> Unit,
    serverUser: String? = null, code: Boolean = false,
) {
    val context = LocalContext.current
    val askWords = if (code) JoinWords.Join else JoinWords.AskToJoin
    Column(verticalArrangement = Arrangement.spacedBy(16.dp), modifier = Modifier.testTag("join.tailnet")) {
        when (tailnet) {
            TailnetStep.Idle -> {
                Text(serverUser?.let { JoinWords.signInFor(it) } ?: JoinWords.SignInBody, style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                Actions { Act(code, onClick = { store.followTailnet(serverName.trim(), signIn = true) }, modifier = Modifier.testTag("join.signin")) { Text(JoinWords.SignIn) } }
            }
            TailnetStep.Starting -> Working(JoinWords.Starting)
            is TailnetStep.SignIn -> {
                // Android can refuse the app's return from behind the browser, so the step keeps saying it waits until the node reports.
                Working(JoinWords.WaitingForTailscale)
                Text(JoinWords.InBrowser, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Actions { Act(code, onClick = { store.followTailnet(serverName.trim(), signIn = true) }, modifier = Modifier.testTag("join.signin")) { Text(JoinWords.OpenAgain) } }
            }
            TailnetStep.Unapproved -> {
                Text(JoinWords.Unapproved, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Actions { TextButton(onClick = { WebPages.open(context, ADMIN_CONSOLE) }) { Text(JoinWords.OpenConsole) } }
            }
            is TailnetStep.Locked -> {
                Text(JoinWords.Locked, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                SelectionContainer { Text(JoinWords.lockSign(tailnet.nodeKey), fontFamily = Mono, style = MaterialTheme.typography.bodyMedium) }
            }
            is TailnetStep.Looking -> {
                Done(JoinWords.signedIn(tailnet.user))
                Working(JoinWords.Looking)
            }
            is TailnetStep.Found -> {
                val owner = serverUser ?: tailnet.owner
                val differ = accountsDiffer(tailnet.user, owner)
                Done(JoinWords.signedIn(tailnet.user))
                if (tailnet.online) Done(JoinWords.found(tailnet.server, true)) else Problem(JoinWords.found(tailnet.server, false))
                if (differ) Problem(JoinWords.otherAccount(tailnet.user!!, owner!!))
                error?.let { Problem(it) }
                if (needsLocalNetwork(context)) Text(JoinWords.Nearby, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Actions {
                    if (differ) TextButton(onClick = { store.useAnotherAccount(serverName.trim()) }, modifier = Modifier.testTag("join.otheraccount")) { Text(JoinWords.OtherAccount) }
                    if (!tailnet.online) TextButton(onClick = { store.followTailnet(serverName.trim(), signIn = false) }) { Text(JoinWords.LookAgain) }
                    Act(code, onClick = { onAsk(tailnet.server) }, modifier = Modifier.testTag("join.ask")) { Text(askWords) }
                }
            }
            is TailnetStep.NotFound -> {
                Done(JoinWords.signedIn(tailnet.user))
                if (accountsDiffer(tailnet.user, serverUser)) Problem(JoinWords.otherAccount(tailnet.user!!, serverUser!!))
                else Problem(JoinWords.notFound(tailnet.server))
                if (!code) OutlinedTextField(
                    value = serverName, onValueChange = onServerName, label = { Text(JoinWords.ServerName) }, singleLine = true,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Search, autoCorrectEnabled = false),
                    keyboardActions = KeyboardActions(onSearch = { store.followTailnet(serverName.trim(), signIn = false) }),
                    modifier = Modifier.fillMaxWidth().testTag("join.servername"),
                )
                Actions {
                    // The server is on the Tailscale network of the account its door signed in with; another account sees none of it.
                    TextButton(onClick = { store.useAnotherAccount(serverName.trim()) }, modifier = Modifier.testTag("join.otheraccount")) { Text(JoinWords.OtherAccount) }
                    Act(code, onClick = { store.followTailnet(serverName.trim(), signIn = false) }, enabled = serverName.isNotBlank()) { Text(JoinWords.LookAgain) }
                }
            }
            TailnetStep.Failed -> {
                Problem(JoinWords.Failed)
                Actions { Act(code, onClick = { store.followTailnet(serverName.trim(), signIn = true) }) { Text(JoinWords.TryAgain) } }
            }
        }
    }
}

/** A step's main button: filled where it is the screen's one way on, tonal where scanning the server's code is (the screen's filled button). */
@Composable
private fun Act(primary: Boolean, onClick: () -> Unit, modifier: Modifier = Modifier, enabled: Boolean = true, content: @Composable androidx.compose.foundation.layout.RowScope.() -> Unit) {
    if (primary) Button(onClick = onClick, modifier = modifier, enabled = enabled, content = content)
    else FilledTonalButton(onClick = onClick, modifier = modifier, enabled = enabled, content = content)
}

@Composable
private fun Actions(content: @Composable () -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Spacer(Modifier.weight(1f))
        content()
    }
}

@Composable
private fun Working(text: String) = Row(verticalAlignment = Alignment.CenterVertically) {
    // Material's loading indicator in the steps' 24 dp icon place: its shape draws at about an icon's glyph size, and the words stay in line.
    LoadingIndicator(Modifier.size(24.dp))
    Spacer(Modifier.size(16.dp))
    Text(text, style = MaterialTheme.typography.bodyLarge)
}

@Composable
private fun Done(text: String) = Line(Symbols.CheckCircle, MaterialTheme.colorScheme.primary, text)

@Composable
private fun Problem(text: String) = Line(Symbols.ErrorOutline, MaterialTheme.colorScheme.error, text)

@Composable
private fun Line(icon: ImageVector, tint: androidx.compose.ui.graphics.Color, text: String) = Row(verticalAlignment = Alignment.Top) {
    Icon(icon, null, Modifier.size(24.dp), tint = tint)
    Spacer(Modifier.size(16.dp))
    Text(text, style = MaterialTheme.typography.bodyLarge, modifier = Modifier.padding(top = 1.dp))
}

/** The name the server's door asks Tailscale for (helpers/Tailnet/door). */
private const val DEFAULT_SERVER = "messagelink-server"
private const val ADMIN_CONSOLE = "https://login.tailscale.com/admin/machines"

/** Whether Android 17's local network permission is still to be given. */
private fun needsLocalNetwork(context: android.content.Context) =
    Build.VERSION.SDK_INT >= LOCAL_NETWORK_SDK && ContextCompat.checkSelfPermission(context, LOCAL_NETWORK) != PackageManager.PERMISSION_GRANTED

/** The permission Android 17 asks before an app reaches a private address (the PC's Manifest: ACCESS_LOCAL_NETWORK, API 37). */
const val LOCAL_NETWORK = "android.permission.ACCESS_LOCAL_NETWORK"
const val LOCAL_NETWORK_SDK = 37
