package com.wrenchware.messages.protocol

/**
 * What a server's "Add a phone" code holds: the server's machine name on its Tailscale network ([tailnetName]), its address on
 * the home network ([address]), the SHA-256 of its certificate, which the phone pins before it sends anything ([pin]), a one-time pairing code ([code]), and,
 * when the server knows it, the Tailscale account its door signed in with ([tailscaleUser]). At least one of [tailnetName] and [address] is there.
 */
class JoinLink(val tailnetName: String?, val address: ServerAddress?, val pin: ByteArray, val code: String, val tailscaleUser: String?, val tailnetPort: Int = ServerAddress.DEFAULT_PORT) {
    val tailnetAddress: ServerAddress? get() = tailnetName?.let { ServerAddress(it, tailnetPort, tailnet = true) }
    companion object {
        /** Version 1 uses the default port; version 2 carries a required Tailscale port. */
        const val VERSION = "1"
        private val join = java.net.URI(com.wrenchware.messages.Website.JOIN)
        val HOST: String = join.host
        val PATH: String = join.path

        /**
         * Reads a scanned code or an opened link: `https://wrenchware.github.io/message-link/join#v=1&n=…&a=…&f=…&c=…&u=…`. The values are in the fragment, so
         * the pairing code never reaches a web server; each is percent-encoded, and keys this version does not know are left alone.
         */
        fun parse(text: String?): Parsed {
            val link = text?.trim().orEmpty()
            val schemeEnd = link.indexOf("://")
            if (schemeEnd < 0 || !link.substring(0, schemeEnd).equals("https", ignoreCase = true)) return Parsed.NotOurs
            val hash = link.indexOf('#')
            val beforeFragment = if (hash < 0) link else link.substring(0, hash)
            val rest = beforeFragment.substring(schemeEnd + 3).substringBefore('?')
            val host = rest.substringBefore('/')
            val path = "/" + rest.substringAfter('/', "")
            if (!host.equals(HOST, ignoreCase = true) || path.trimEnd('/') != PATH) return Parsed.NotOurs
            if (hash < 0) return Parsed.Damaged
            val values = HashMap<String, String>()
            for (pair in link.substring(hash + 1).split('&')) {
                if (pair.isEmpty()) continue
                val key = pair.substringBefore('=')
                val value = decode(pair.substringAfter('=', "")) ?: return Parsed.Damaged
                // The first of a key stands; a second is not this app's to choose between.
                values.putIfAbsent(key, value)
            }
            val version = values["v"] ?: return Parsed.Damaged
            if (version != VERSION && version != "2") return Parsed.TooNew
            val port = if (version == "2") {
                val digits = values["p"] ?: return Parsed.Damaged
                if (digits.isEmpty() || !digits.all { it in '0'..'9' }) return Parsed.Damaged
                digits.toIntOrNull()?.takeIf { it in 1..65535 } ?: return Parsed.Damaged
            } else ServerAddress.DEFAULT_PORT
            val name = values["n"]?.trim()?.takeIf { it.isNotEmpty() }
            if (name != null && !isMachineName(name)) return Parsed.Damaged
            val address = values["a"]?.trim()?.takeIf { it.isNotEmpty() }?.let { ServerAddress.parse(it) ?: return Parsed.Damaged }
            if (name == null && address == null) return Parsed.Damaged
            val fingerprint = values["f"]?.trim().orEmpty()
            if (fingerprint.length != 64 || !fingerprint.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }) return Parsed.Damaged
            val pin = unhex(fingerprint) ?: return Parsed.Damaged
            val code = pairingCode(values["c"]) ?: return Parsed.Damaged
            val user = values["u"]?.trim()?.takeIf { it.isNotEmpty() }
            return Parsed.Link(JoinLink(name, address, pin, code, user, port))
        }

        // A machine name as Tailscale gives one: letters, digits and dashes, in dot-separated labels.
        private fun isMachineName(name: String) = name.length <= 253 && name.split('.').all { label ->
            label.length in 1..63 && label.all { it.isLetterOrDigit() && it.code < 128 || it == '-' }
        }

        /** The server's pairing code (PairingCodes.cs): ten characters of its alphabet, written XXXXX-XXXXX. Case and dashes as typed do not matter. */
        fun pairingCode(text: String?): String? {
            val plain = text.orEmpty().filter { it != '-' && it != ' ' }.uppercase()
            if (plain.length != 10 || !plain.all { it in JoinMatch.ALPHABET }) return null
            return plain.substring(0, 5) + "-" + plain.substring(5)
        }

        // Percent-decoding as UTF-8 and nothing else: a '+' stays a '+', which a Tailscale login may hold.
        private fun decode(text: String): String? {
            if ('%' !in text) return text
            val out = java.io.ByteArrayOutputStream()
            var i = 0
            while (i < text.length) {
                val c = text[i]
                if (c == '%') {
                    if (i + 2 >= text.length) return null
                    val byte = text.substring(i + 1, i + 3).toIntOrNull(16) ?: return null
                    out.write(byte)
                    i += 3
                } else {
                    out.write(c.toString().toByteArray(Charsets.UTF_8))
                    i++
                }
            }
            val bytes = out.toByteArray()
            val decoder = Charsets.UTF_8.newDecoder()
            return runCatching { decoder.decode(java.nio.ByteBuffer.wrap(bytes)).toString() }.getOrNull()
        }
    }

    /** What a scanned or opened code turned out to be. */
    sealed interface Parsed {
        data class Link(val link: JoinLink) : Parsed
        /** A code of a later version: this app is older than the server that made it. */
        data object TooNew : Parsed
        /** Ours by its address, but missing a part or holding one that cannot be read. */
        data object Damaged : Parsed
        /** Not a Message Link Server's code at all. */
        data object NotOurs : Parsed
    }
}
