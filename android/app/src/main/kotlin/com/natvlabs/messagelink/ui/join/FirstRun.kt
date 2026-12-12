package com.natvlabs.messagelink.ui.join

import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SegmentedListItem
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.StartPage
import com.natvlabs.messagelink.Website
import com.natvlabs.messagelink.ui.common.WebPages
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.Symbols

// The first screens' words: what a Message Link Server is in two lines, then the three ways in, as the PC's welcome
// has its own three.
private object FirstWords {
    const val Welcome = "Welcome to Message Link"
    const val WelcomeLine1 = "Message Link on your phone works with a Message Link Server that you run."
    const val WelcomeLine2 = "The server signs in to your services for you, and this phone connects to it."
    const val HaveServer = "I have a server"
    const val HaveServerDetail = "Scan its code, or find it on Tailscale"
    const val SetUp = "Set one up"
    const val SetUpDetail = "On a Windows PC, Unraid, Proxmox, Docker or Linux"
    const val Sample = "Look around with sample conversations"
    const val SampleDetail = "A demo with example conversations. Nothing leaves this phone"

    const val SetUpTitle = "Set up a Message Link Server"
    const val SetUpBody = "A server is set up from a computer. Pick where yours will run to read its guide."
    const val SetUpAfter = "Once it runs, come back and choose I have a server."
    const val SendToComputer = "Send this to my computer"
    const val ShareSubject = "Set up a Message Link Server"
    const val ShareText = "Set up a Message Link Server for Message Link on my phone: ${Website.SETUP}"
    const val Back = "Back"

    fun host(host: Website.Host) = when (host) {
        Website.Host.WindowsPc -> "A Windows PC" to "The Message Link app, on a PC that stays on"
        Website.Host.Unraid -> "Unraid" to "A container on your Unraid server"
        Website.Host.Proxmox -> "Proxmox" to "A container made with one command"
        Website.Host.Docker -> "Docker" to "Any computer that runs Docker"
        Website.Host.Linux -> "Linux" to "A service on a Linux computer"
    }

    fun icon(host: Website.Host) = when (host) {
        Website.Host.WindowsPc -> Symbols.Computer
        Website.Host.Unraid -> Symbols.Storage
        Website.Host.Proxmox -> Symbols.Dns
        Website.Host.Docker -> Symbols.DeployedCode
        Website.Host.Linux -> Symbols.Terminal
    }
}

/** The screens while no server is joined: the welcome, setting a server up, joining one, and the camera that reads its code. */
@Composable
fun FirstRun(store: InboxStore) {
    val page = store.startPage
    // Back walks the pages back to the welcome; from there it leaves the app as usual. The join screen holds its own back while a request is under way.
    BackHandler(enabled = page == StartPage.SetUp) { store.showStart(StartPage.Welcome) }
    AnimatedContent(page, transitionSpec = { fadeIn() togetherWith fadeOut() }, label = "first-run") { now ->
        when (now) {
            StartPage.Welcome -> WelcomeScreen(store)
            StartPage.SetUp -> SetUpScreen(store)
            StartPage.Join -> JoinScreen(store, onBack = { store.cancelCode(); store.showStart(StartPage.Welcome) }, onScan = { store.showStart(StartPage.Scan) })
            StartPage.Scan -> ScanScreen(store, onBack = { store.showStart(StartPage.Join) })
        }
    }
}

@Composable
private fun WelcomeScreen(store: InboxStore) {
    FirstRunPage(Symbols.Forum, FirstWords.Welcome, onBack = null) {
        Text(FirstWords.WelcomeLine1, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Text(FirstWords.WelcomeLine2, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Spacer(Modifier.height(8.dp))
        Choices {
            Choice(0, 3, Symbols.Dns, FirstWords.HaveServer, FirstWords.HaveServerDetail, "welcome.have") { store.showStart(StartPage.Join) }
            Choice(1, 3, Symbols.AddCircleOutline, FirstWords.SetUp, FirstWords.SetUpDetail, "welcome.setup") { store.showStart(StartPage.SetUp) }
            Choice(2, 3, Symbols.Forum, FirstWords.Sample, FirstWords.SampleDetail, "welcome.sample") { store.useSample() }
        }
    }
}

@Composable
private fun SetUpScreen(store: InboxStore) {
    val context = LocalContext.current
    FirstRunPage(Symbols.Dns, FirstWords.SetUpTitle, onBack = { store.showStart(StartPage.Welcome) }) {
        Text(FirstWords.SetUpBody, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Spacer(Modifier.height(8.dp))
        val hosts = Website.Host.entries
        Choices {
            hosts.forEachIndexed { index, host ->
                val (title, detail) = FirstWords.host(host)
                Choice(index, hosts.size, FirstWords.icon(host), title, detail, "setup.${host.path}", trailing = Symbols.OpenInNew) {
                    WebPages.open(context, Website.guide(host))
                }
            }
        }
        Spacer(Modifier.height(8.dp))
        FilledTonalButton(onClick = { WebPages.share(context, FirstWords.ShareSubject, FirstWords.ShareText) }, modifier = Modifier.testTag("setup.send")) {
            Icon(Symbols.Share, null, Modifier.size(18.dp))
            Spacer(Modifier.size(8.dp))
            Text(FirstWords.SendToComputer)
        }
        Text(FirstWords.SetUpAfter, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        // Text buttons pad their words by 12 dp; pulled back so the words line up with the text above, as the join screen's are.
        TextButton(onClick = { store.showStart(StartPage.Join) }, modifier = Modifier.offset(x = (-12).dp).testTag("setup.have")) { Text(FirstWords.HaveServer) }
    }
}

/**
 * One first screen: Back when there is somewhere to go back to, the screen's icon and title, then its content, scrolling as a whole. The join screen has the
 * same shape, so moving between them only changes what is said.
 */
@Composable
internal fun FirstRunPage(icon: ImageVector, title: String, onBack: (() -> Unit)?, content: @Composable ColumnScope.() -> Unit) {
    Surface(color = MaterialTheme.colorScheme.surface, modifier = Modifier.fillMaxSize()) {
        Column(
            Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.statusBars).navigationBarsPadding().imePadding()
                .verticalScroll(rememberScrollState()).padding(horizontal = Grid.margin * 1.5f, vertical = 24.dp),
        ) {
            // The back arrow in the top bar's place (its 48 dp target pulled to the margin), or the same room left empty so every first screen starts alike.
            if (onBack != null) IconButton(onClick = onBack, modifier = Modifier.offset(x = (-12).dp, y = (-16).dp).testTag("first.back")) {
                Icon(Symbols.ArrowBack, FirstWords.Back)
            } else Spacer(Modifier.height(48.dp))
            Icon(icon, null, Modifier.size(40.dp), tint = MaterialTheme.colorScheme.primary)
            Spacer(Modifier.height(16.dp))
            Text(title, style = MaterialTheme.typography.headlineMedium)
            Spacer(Modifier.height(24.dp))
            Column(verticalArrangement = Arrangement.spacedBy(16.dp), content = content)
        }
    }
}

/** A group of choices: Material's segmented list, rounded cards joined into one, as Settings' sections are. */
@Composable
private fun Choices(rows: @Composable ColumnScope.() -> Unit) =
    Column(verticalArrangement = Arrangement.spacedBy(ListItemDefaults.SegmentedGap), content = rows)

@Composable
private fun Choice(index: Int, count: Int, icon: ImageVector, title: String, detail: String, tag: String, trailing: ImageVector? = null, onClick: () -> Unit) {
    SegmentedListItem(
        onClick = onClick,
        shapes = ListItemDefaults.segmentedShapes(index, count),
        // A step above the page's surface, so the group shows as cards on it.
        colors = ListItemDefaults.segmentedColors(containerColor = MaterialTheme.colorScheme.surfaceContainer),
        modifier = Modifier.testTag(tag),
        leadingContent = { Icon(icon, null, tint = MaterialTheme.colorScheme.primary) },
        trailingContent = trailing?.let { { Icon(it, null, tint = MaterialTheme.colorScheme.onSurfaceVariant) } },
        supportingContent = { Text(detail) },
        verticalAlignment = Alignment.CenterVertically,
    ) { Text(title) }
}
