package com.wrenchware.messages

/**
 * The Message Link website: what Message Link is, a guide for each place a Message Link Server runs, and the page a server's join code
 * links to. Every address the app opens or reads is made from [BASE], here alone.
 */
object Website {
    const val BASE = "https://wrenchware.github.io/message-link"

    /** The page that helps choose where to run a server, which "Send this to my computer" hands over. */
    const val SETUP = "$BASE/setup"

    /** The privacy policy, which Google Play wants linked from inside the app as well as from the listing (Settings, About). */
    const val PRIVACY = "$BASE/privacy/"

    /** Where a server's "Add a phone" code points; its values follow in the fragment (protocol/JoinLink.kt). */
    const val JOIN = "$BASE/join"

    /** The places a Message Link Server runs, in order of ease, each with its guide at [BASE]/[path]. */
    enum class Host(val path: String) { WindowsPc("windows"), Unraid("unraid"), Proxmox("proxmox"), Docker("docker"), Linux("linux") }

    fun guide(host: Host) = "$BASE/${host.path}"
}
