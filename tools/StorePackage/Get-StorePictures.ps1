# Downloads the pictures for the Store screenshots (tools\Run-DevBuild.ps1 -Preview -StoreShots, which runs this when they are
# missing): a face for each invented one-to-one person, and the photos sent in their conversations (SampleConversations.StorePeople).
#
#   powershell -NoProfile -File tools\StorePackage\Get-StorePictures.ps1 -Out <folder>
#
# All are from Unsplash under the Unsplash License (https://unsplash.com/license): free for commercial use, no permission or credit
# needed, and not to be sold as they are. Only images.unsplash.com photos are used; plus.unsplash.com ones are paid and excluded. The
# people pictured are real, so they carry invented names and nothing in the screenshots suggests they use or endorse the app.
# Businesses keep the app's own initials. Writes <folder>\<name>.jpg (512 px), <folder>\member-<name>.jpg (256 px) for the groups'
# members, and <folder>\photo-<photo>.jpg (1200 x 900).
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
$faces = [ordered]@{
    'Maya Chen' = '1548142813-c348350df52b'; 'Priya Patel' = '1567532939604-b6b5b0db2604'; 'Jordan Rivera' = '1507003211169-0a1dd7228f2d'
    'Sam Okafor' = '1566492031773-4f4e44671857'; 'Grandma' = '1566616213894-2d4e1baee5d8'; 'Dad' = '1472099645785-5658abf4ff4e'
    'Alex Kim' = '1542909168-82c3e7fdca5c'; 'Lena Fischer' = '1508214751196-bcfd4ca60f91'; 'Taylor Brooks' = '1494790108377-be9c29b29330'
    'Nate Wallace' = '1599566150163-29194dcaad36'; 'Riley Nguyen' = '1580489944761-15a19d654956'
}
# The groups' members, whose faces make up the groups' pictures (named apart from the one-to-one people's).
$members = [ordered]@{
    'Ana' = '1438761681033-6461ffad8d80'; 'Leo' = '1506794778202-cad84cf45f1d'; 'Grace' = '1531123897727-8f129e1688ce'
    'Ellen' = '1573496359142-b8d87734a5a2'; 'Marcus' = '1547425260-76bcadfb4f2c'; 'Jo' = '1554151228-14d9def656e4'
    'Noor' = '1607746882042-944635dfe10e'; 'Ben' = '1633332755192-727a05c4013d'; 'Kai' = '1535713875002-d1d0cf377fde'
}
# The photos sent in the conversations, by the name a line's Photo gives (all landscape, cropped to the same 4:3).
$photos = [ordered]@{
    'thai' = '1559314809-0d155014e29e'; 'hike' = '1464822759023-fed622ff2c3b'; 'lake' = '1501785888041-af3ef285b470'
    'biscuit' = '1543466835-00a7907e9de1'; 'wedding' = '1511285560929-80b456fea0bc'; 'flowers' = '1490750967868-88aa4486c946'
}
function Get-Picture([string]$id, [string]$query, [string]$path) {
    Invoke-WebRequest -UseBasicParsing -Uri "https://images.unsplash.com/photo-$id`?$query&fm=jpg&q=85" -OutFile $path
}
foreach ($name in $faces.Keys) { Get-Picture $faces[$name] 'w=512&h=512&fit=crop&crop=faces' (Join-Path $Out "$name.jpg") }
foreach ($name in $members.Keys) { Get-Picture $members[$name] 'w=256&h=256&fit=crop&crop=faces' (Join-Path $Out "member-$name.jpg") }
foreach ($name in $photos.Keys) { Get-Picture $photos[$name] 'w=1200&h=900&fit=crop' (Join-Path $Out "photo-$name.jpg") }
# The recordings: Dad's voicemail and Lena's voice message, spoken by Windows' own voices from their words, so they play and
# draw a waveform. System.Speech is Windows PowerShell's, hence the second shell.
$clips = @(
    @('dad-voicemail', 'Male', "Hey, it's Dad. Your mother and I are doing Sunday dinner around five. Bring Biscuit's tennis ball. Call me back."),
    @('lena', 'Female', "Hey! Thank you so much. We're back from the honeymoon on Sunday. Let's get dinner soon!")
)
foreach ($clip in $clips) {
    $path = Join-Path ([IO.Path]::GetFullPath($Out)) "audio-$($clip[0]).wav"
    # The words go by the environment: quotes in them would not survive the command line.
    $env:STORE_CLIP_WORDS = $clip[2]; $env:STORE_CLIP_VOICE = $clip[1]; $env:STORE_CLIP_PATH = $path
    & powershell.exe -NoProfile -Command 'Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; $s.SelectVoiceByHints($env:STORE_CLIP_VOICE); $s.Rate = -1; $s.SetOutputToWaveFile($env:STORE_CLIP_PATH); $s.Speak($env:STORE_CLIP_WORDS); $s.Dispose()'
    if (-not (Test-Path -LiteralPath $path)) { throw "No recording was made for $($clip[0])." }
}
"Wrote $($faces.Count + $members.Count) faces, $($photos.Count) photos and $($clips.Count) recordings to $Out"
