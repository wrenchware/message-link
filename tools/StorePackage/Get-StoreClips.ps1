# Records the Store screenshots' voice clips (tools\Run-DevBuild.ps1 -Preview -StoreShots, which runs this when they are missing):
# Dad's voicemail and Courtney's voice message (SampleConversations.StorePeople). The faces and photos are the app's own
# (MessageLink.App.csproj); a recording would add about 860 KB, so the app leaves them out: its sample shows the voicemail's words and no voice message.
#
#   powershell -NoProfile -File tools\StorePackage\Get-StoreClips.ps1 -Out <folder>
#
# Writes <folder>\audio-<name>.wav.
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
# Each is spoken by one of Windows' own voices from its words, so it plays and draws a waveform. System.Speech is Windows
# PowerShell's, hence the second shell.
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
"Wrote $($clips.Count) recordings to $Out"
