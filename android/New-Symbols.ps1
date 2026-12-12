# Writes app\src\main\kotlin\com\natvlabs\messagelink\ui\theme\Symbols.kt: the app's icons from Google's Material Symbols (Rounded, weight 400,
# 24 px), the set Google's own apps draw with, in place of the older Material Icons library, which Google no longer adds to.
# Each is read from Google's material-design-icons repository (Apache License 2.0) and kept as Kotlin, as the Material Icons
# library keeps its icons, so an icon is Symbols.Name where that library has Icons.Rounded.Name. Run it again after adding a
# row to the table.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$out = Join-Path $here 'app\src\main\kotlin\com\natvlabs\messagelink\ui\theme\Symbols.kt'
$base = 'https://raw.githubusercontent.com/google/material-design-icons/master/symbols/android'

# Name in the app, the symbol, filled (1) or outlined (0), and whether it turns round in a right-to-left language. Outlined is the set's own default and
# Google Messages' look; filled where the fill says something (a star given, a pick made), for the media controls and Send, as Google Messages has them,
# and for the small badges, which read better solid. A fifth column, when there is one, is the weight in place of 400: the receipts' ticks are drawn at
# 600, which read too thin at their small size at 400; the PC's ReceiptIcon draws the same paths.
$table = @'
Add add 0 0
AddCircleOutline add_circle 0 0
AddComment add_comment 0 0
AddReaction add_reaction 0 0
AccountCircle account_circle 0 0
AllInbox all_inbox 0 0
Archive archive 0 0
ArrowBack arrow_back 0 1
ArrowDownward arrow_downward 0 0
AttachFile attach_file 0 0
Bedtime bedtime 0 0
Bookmark bookmark 0 0
BrightnessAuto brightness_auto 0 0
CalendarMonth calendar_month 0 0
Call call 0 0
CallMissed call_missed 0 1
Cameraswitch cameraswitch 0 0
Check check 0 0
CheckCircle check_circle 1 0
CheckCircleOutline check_circle 0 0
Close close 0 0
Computer computer 0 0
ContentCopy content_copy 0 0
DarkMode dark_mode 0 0
Delete delete 0 0
DeleteOutline delete 0 0
DeleteSweep delete_sweep 0 0
DeployedCode deployed_code 0 0
Dialpad dialpad 0 0
Dns dns 0 0
DoneAll done_all 0 0
Download download 0 0
Drafts drafts 0 0
Edit edit 0 0
ErrorOutline error 0 0
FlashAuto flash_auto 0 0
FlashOff flash_off 0 0
FlashOn flash_on 0 0
Forum forum 0 0
Forward forward 0 1
GraphicEq graphic_eq 0 0
GroupAdd group_add 0 0
Image image 0 0
Inbox inbox 0 0
Info info 0 0
InsertDriveFile draft 0 1
Label label 0 1
LightMode light_mode 0 0
Link link 0 0
LinkOff link_off 0 0
Lock lock 1 0
LockOutline lock 0 0
Logout logout 0 1
MarkChatRead mark_chat_read 0 0
MarkChatUnread mark_chat_unread 0 0
Menu menu 0 0
Merge merge 0 0
Mic mic 0 0
MoreHoriz more_horiz 0 0
MoreVert more_vert 0 0
Notifications notifications 0 0
NotificationsOff notifications_off 0 0
OpenInNew open_in_new 0 1
Pause pause 1 0
Person person 0 0
PersonFilled person 1 0
PersonAdd person_add 0 0
PhotoCamera photo_camera 0 0
PlayArrow play_arrow 1 0
PushPin push_pin 0 0
QrCodeScanner qr_code_scanner 0 0
RadioButtonUnchecked radio_button_unchecked 0 0
ReceiptDelivered done_all 0 0 600
ReceiptSending schedule 0 0 600
ReceiptSent check 0 0 600
Remove remove 0 0
Reply reply 0 1
Report report 0 0
Route route 0 0
Schedule schedule 0 0
ScheduleSend schedule_send 0 1
Search search 0 0
Send send 1 1
Settings settings 0 0
Share share 0 0
Smartphone smartphone 0 0
Snooze snooze 0 0
Star star 1 0
StarOutline star 0 0
Stop stop 1 0
Storage storage 0 0
SwapHoriz swap_horiz 0 0
SwitchAccount switch_account 0 0
Terminal terminal 0 0
Unarchive unarchive 0 0
Videocam videocam 0 0
Voicemail voicemail 0 0
VpnKey vpn_key 0 0
WbSunny wb_sunny 0 0
WbTwilight wb_twilight 0 0
'@

$fetched = @{}
$rows = foreach ($line in ($table -split "`r?`n" | Where-Object { $_.Trim() })) {
    $name, $symbol, $fill, $mirror, $weight = $line.Trim() -split '\s+'
    $style = (@(if ($weight) { "wght$weight" }) + @(if ($fill -eq '1') { 'fill1' })) -join ''
    $file = if ($style) { "${symbol}_${style}_24px.xml" } else { "${symbol}_24px.xml" }
    if (-not $fetched.ContainsKey($file)) {
        $xml = [xml](Invoke-WebRequest -UseBasicParsing "$base/$symbol/materialsymbolsrounded/$file").Content
        $ns = 'http://schemas.android.com/apk/res/android'
        # Most are drawn on a 960 grid, a few on 24; square either way.
        $grid = $xml.vector.GetAttribute('viewportWidth', $ns)
        if ($grid -ne $xml.vector.GetAttribute('viewportHeight', $ns)) { throw "$file is not square." }
        $fetched[$file] = @{ Grid = $grid; Paths = @($xml.vector.path | ForEach-Object { $_.GetAttribute('pathData', $ns) }) }
    }
    $paths = ($fetched[$file].Paths | ForEach-Object { "`"$_`"" }) -join ', '
    $mirrored = if ($mirror -eq '1') { 'true' } else { 'false' }
    "    val ${name}: ImageVector by lazy { symbol(`"$name`", $mirrored, $($fetched[$file].Grid)f, $paths) }"
}

$kotlin = @"
// Written by android\New-Symbols.ps1 from Google's Material Symbols (Rounded, weight 400 unless the table says otherwise, 24 px; Apache License 2.0). Run it again rather than editing here.
package com.natvlabs.messagelink.ui.theme

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.graphics.vector.addPathNodes
import androidx.compose.ui.unit.dp

/** The app's icons: Material Symbols, the set Google's own apps draw with, under the names the older Material Icons gave them. */
object Symbols {
$($rows -join "`n")
}

private fun symbol(name: String, mirrored: Boolean, grid: Float, vararg paths: String): ImageVector =
    ImageVector.Builder(name, 24.dp, 24.dp, grid, grid, autoMirror = mirrored).apply {
        paths.forEach { addPath(addPathNodes(it), fill = SolidColor(Color.Black)) }
    }.build()

"@
[IO.File]::WriteAllText($out, $kotlin.Replace("`r`n", "`n"), (New-Object Text.UTF8Encoding $false))
"Wrote $($rows.Count) symbols to $out"
