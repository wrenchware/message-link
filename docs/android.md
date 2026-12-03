# Android

Message Link for Android (`android/`, Kotlin, Compose, Material 3) asks a server to join and
works against it, through its own Tailscale node (`android/tailnet`), or runs a demo: the same inbox code over a made-up
server inside the app (`sample/SampleServer.kt`, a Kotlin counterpart of `tools/MessageLink.SampleServer`), which sends
nothing off the device.

## Building

- `android\Build.ps1` builds with the main checkout's `.local` tools; `-Install` installs the debug build.
- `-Phone` is the shrunk, non-debuggable build for a phone. It has the same package as the debug build and upgrades it
  in place. The debuggable build cold-starts about six times slower, so a phone gets the `-Phone` build. Try a shrunk
  build on the emulator first with `-PphoneAbi=x86_64` (R8 can break JNI or serialization).
- `-Play` is the app bundle for Google Play's internal testing track (`com.wrenchware.messages`). It is signed with the
  maintainer's upload key, which `Build.ps1` reads from `.local\play` and which is never committed.
- `-Release` is the regular package, used to test onboarding as a new user would.
- `Build.ps1` runs `Build-Tailnet.ps1`. After a change in `android/tailnet`, also run `helpers\Tailnet\Build.ps1`
  for the PC's copy.
- The tools, each checked against its published checksum, with only `android-sdk-license` accepted: Temurin JDK 21, the
  Android SDK in `.local\toolchains\android-sdk` (command-line tools, platform 36, build tools 36.0.0, platform-tools,
  the emulator and its Android 17 image), Gradle, gomobile and gobind. The NDK (r28c) is in
  `%LOCALAPPDATA%\MessagesBuild`, outside the repository: gomobile hands cgo the NDK's clang path unquoted, so a path
  with a space fails. From PowerShell, `sdkmanager`'s `;` in a package name splits the argument; `--package_file`
  avoids it.

## Checking

- `Test-Protocol.ps1` runs the protocol checks on this PC's JVM against the sample server. It also holds the shared rows
  the phone writes against the fixture the harness reads with the PC's types (`-WriteFixture` after a deliberate
  change). With `Build.ps1`, this is the gate for a change inside `android/` alone.
- `Emulator.ps1 [-Headless]` starts the Android 17 virtual phone the app is reviewed on. Point it at the sample server
  (`docs/development.md`) at 10.0.2.2:8790.
- `baselineprofile\Profiles.ps1 -Device emulator-NNNN [-Measure]` regenerates the Baseline and Startup Profiles against
  the sample server (about 11 minutes, emulator only), and measures them.
- When a phone is also connected, name the emulator in every adb command (`adb -s emulator-5554`, or `-e`).
- The phone's diary (`push/PhoneDiary.kt`) can be shared from Settings, About, Share diagnostic log, filtered to its
  fixed-format lines, so a user can send it without USB debugging.
- `InetAddress.getLoopbackAddress()` is `::1` on Android but 127.0.0.1 on the PC's JVM, so a JVM check passing proves
  nothing about loopback. Use 127.0.0.1 by number.
