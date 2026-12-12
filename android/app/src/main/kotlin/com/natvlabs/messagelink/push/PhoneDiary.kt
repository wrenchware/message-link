package com.natvlabs.messagelink.push

import android.content.Context
import java.io.File
import java.time.LocalDateTime
import java.time.format.DateTimeFormatter

/**
 * The phone's own record of pushes, background catch-ups and openings, for the times between them that logcat (minutes deep on a Galaxy) never holds.
 * Fixed-format lines only, as the live inbox logs them: kinds, counts and times, never names, words or conversation ids. In the app's external files
 * folder, so `adb pull /sdcard/Android/data/<package>/files/diary.log` reads it off a non-debuggable build; two files of at most [LIMIT] bytes each, so a
 * day of use still fits. Settings shares it too ([export]), through [DiaryExport]'s filter.
 */
object PhoneDiary {
    private const val LIMIT = 1024 * 1024
    private val time = DateTimeFormatter.ofPattern("MM-dd HH:mm:ss.SSS")
    @Volatile private var folder: File? = null

    fun start(context: Context) {
        folder = context.applicationContext.getExternalFilesDir(null)
    }

    fun write(line: String) {
        val dir = folder ?: return
        runCatching {
            synchronized(this) {
                val file = File(dir, "diary.log")
                if (file.length() > LIMIT) file.renameTo(File(dir, "diary.previous.log"))
                file.appendText(LocalDateTime.now().format(time) + " " + line + "\n")
            }
        }
    }

    /**
     * Both files as they are now, oldest first, through [DiaryExport.filter], written to the cache's diagnostics folder (the only one of it the file provider
     * offers for this) for Settings' Share diagnostic log. Off the main thread; null when there is no diary.
     */
    fun export(context: Context): File? {
        val dir = folder ?: context.applicationContext.getExternalFilesDir(null) ?: return null
        val lines = synchronized(this) {
            listOf("diary.previous.log", "diary.log").flatMap { name -> File(dir, name).takeIf { it.isFile }?.readLines().orEmpty() }
        }
        val out = File(context.cacheDir, "diagnostics").apply { mkdirs() }
        // Only the newest export is kept there.
        out.listFiles()?.forEach { it.delete() }
        return File(out, "message-link-diary.txt").apply { writeText(DiaryExport.filter(lines).joinToString("\n", postfix = "\n")) }
    }
}

/**
 * The diary as it leaves the phone: every line is checked again here, so nothing but the fixed-format lines goes, whatever a caller wrote. A line is kept only
 * when it is the time, then one to [MAX_KINDS] lowercase kind words, then only `key=value` tokens whose values are letters, digits and `_ . : + - /`, at most
 * [MAX_VALUE] long. A value shaped like a phone number is blanked to `-` and its line kept, as an epoch time or a long sequence number has the same shape.
 * The rest is dropped and counted in the last line.
 */
internal object DiaryExport {
    /** The longest run of kind words a real line has ("live push missing app reported outcome=taken"). */
    const val MAX_KINDS = 6
    const val MAX_VALUE = 64
    private val stamp = Regex("""\d{2}-\d{2}""")
    private val clock = Regex("""\d{2}:\d{2}:\d{2}\.\d{3}""")
    private val kind = Regex("[a-z][a-z0-9_.-]*")
    private val key = Regex("[a-z][a-z0-9_]*")
    private val value = Regex("[A-Za-z0-9_.:+/-]{0,$MAX_VALUE}")
    // A phone number fits the characters: a value with a plus, or with ten digits or more in a row, is blanked. Epoch times and long sequence numbers look
    // the same, so the line stays with that value blanked rather than going.
    private val phoneLike = Regex("""\+\d.*|.*\d{10,}.*""")

    fun filter(lines: List<String>): List<String> {
        val kept = lines.mapNotNull(::clean)
        return kept + "diary export kept=${kept.size} dropped=${lines.size - kept.size}"
    }

    fun keeps(line: String): Boolean = clean(line) != null

    /** The line as it may leave the phone (phone-shaped values blanked to `-`), or null when it is not one of the app's fixed-format lines. */
    fun clean(line: String): String? {
        val tokens = line.trimEnd().split(' ')
        if (tokens.size < 3 || !stamp.matches(tokens[0]) || !clock.matches(tokens[1])) return null
        var at = 2
        while (at < tokens.size && '=' !in tokens[at]) {
            if (!kind.matches(tokens[at])) return null
            at++
        }
        if (at - 2 !in 1..MAX_KINDS) return null
        val out = ArrayList<String>(tokens.subList(0, at))
        for (token in tokens.drop(at)) {
            val split = token.indexOf('=')
            if (split <= 0) return null
            val name = token.substring(0, split)
            val text = token.substring(split + 1)
            if (!key.matches(name) || !value.matches(text)) return null
            out += if (phoneLike.matches(text)) "$name=-" else token
        }
        return out.joinToString(" ")
    }
}
