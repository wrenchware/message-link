# Gathers the pictures for the Store screenshots (tools\Run-DevBuild.ps1 -Preview -StoreShots, which runs this when they are
# missing): a face for each invented one-to-one person, and the photos sent in their conversations (SampleConversations.StorePeople).
#
#   powershell -NoProfile -File tools\StorePackage\Get-StorePictures.ps1 -Out <folder>
#
# The faces are the sample's own (android\app\src\main\resources\sample-faces, where both samples read them); the photos are downloaded.
# All are from Unsplash under the Unsplash License (https://unsplash.com/license): free for commercial use, no permission or credit
# needed, and not to be sold as they are. Only images.unsplash.com photos are used; plus.unsplash.com ones are paid and excluded. The
# people pictured are real, so they carry invented names and nothing in the screenshots suggests they use or endorse the app.
# Businesses keep the app's own initials. Writes <folder>\<name>.jpg and <folder>\member-<name>.jpg (256 px) for the groups'
# members, and <folder>\photo-<photo>.jpg (1200 x 900).
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
# Each one-to-one person with a face, by the name the screenshots give them, and their face's file. Greg Ostrowski, Mike Dunbar and
# Amanda Pickett have none and show initials, as many contacts do.
$faces = [ordered]@{
    'Becca' = 'becca'; 'Kyle Brennan' = 'kyle'; 'Danielle' = 'danielle'; 'Grandma' = 'grandma'; 'Dad' = 'dad'; 'Tommy' = 'tommy'
    'Courtney McBride' = 'courtney'; 'Jess' = 'jess'
}
# The groups' members, whose faces make up the groups' pictures (named apart from the one-to-one people's).
$members = [ordered]@{
    'Deb' = 'deb'; 'Marisol' = 'marisol'; 'Joanne' = 'joanne'; 'Rob' = 'rob'; 'Heather' = 'heather'; 'Wendy' = 'wendy'
    'Shauna' = 'shauna'; 'Pete' = 'pete'; 'Marco' = 'marco'
}
$faceFolder = Join-Path $PSScriptRoot '..\..\android\app\src\main\resources\sample-faces'
# The photos sent in the conversations, by the name a line's Photo gives (all landscape, cropped to the same 4:3).
$photos = [ordered]@{
    'thai' = '1675150277436-9c7348972c11'; 'hike' = '1464822759023-fed622ff2c3b'; 'lake' = '1501785888041-af3ef285b470'
    'biscuit' = '1543466835-00a7907e9de1'; 'wedding' = '1511285560929-80b456fea0bc'; 'flowers' = '1490750967868-88aa4486c946'
}
function Get-Picture([string]$id, [string]$query, [string]$path) {
    Invoke-WebRequest -UseBasicParsing -Uri "https://images.unsplash.com/photo-$id`?$query&fm=jpg&q=85" -OutFile $path
}
foreach ($name in $faces.Keys) { Copy-Item -LiteralPath (Join-Path $faceFolder "$($faces[$name]).jpg") (Join-Path $Out "$name.jpg") }
foreach ($name in $members.Keys) { Copy-Item -LiteralPath (Join-Path $faceFolder "$($members[$name]).jpg") (Join-Path $Out "member-$name.jpg") }
foreach ($name in $photos.Keys) { Get-Picture $photos[$name] 'w=1200&h=900&fit=crop' (Join-Path $Out "photo-$name.jpg") }
# The recordings: Dad's voicemail and Courtney's voice message, spoken by Windows' own voices from their words, so they play and
# draw a waveform. System.Speech is Windows PowerShell's, hence the second shell.
$clips = @(
    @('dad-voicemail', 'Male', "Hey, it's Dad. Your mother and I are doing Sunday dinner around five. Bring Biscuit's tennis ball. Call me back."),
    @('courtney', 'Female', "Hey! Thank you so much. We're back from the honeymoon on Sunday. Let's get dinner soon!")
)
foreach ($clip in $clips) {
    $path = Join-Path ([IO.Path]::GetFullPath($Out)) "audio-$($clip[0]).wav"
    # The words go by the environment: quotes in them would not survive the command line.
    $env:STORE_CLIP_WORDS = $clip[2]; $env:STORE_CLIP_VOICE = $clip[1]; $env:STORE_CLIP_PATH = $path
    & powershell.exe -NoProfile -Command 'Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; $s.SelectVoiceByHints($env:STORE_CLIP_VOICE); $s.Rate = -1; $s.SetOutputToWaveFile($env:STORE_CLIP_PATH); $s.Speak($env:STORE_CLIP_WORDS); $s.Dispose()'
    if (-not (Test-Path -LiteralPath $path)) { throw "No recording was made for $($clip[0])." }
}
"Wrote $($faces.Count + $members.Count) faces, $($photos.Count) photos and $($clips.Count) recordings to $Out"
