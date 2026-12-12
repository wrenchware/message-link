package com.natvlabs.messagelink.ui.theme

import android.app.Activity
import android.content.Context
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.MaterialExpressiveTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.material3.Typography
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.colorspace.ColorSpaces
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalFontFamilyResolver
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.font.DeviceFontFamilyName
import androidx.compose.ui.text.font.Font as DeviceFont
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.googlefonts.Font
import androidx.compose.ui.text.googlefonts.GoogleFont
import androidx.core.view.WindowCompat
import com.natvlabs.messagelink.R
import com.natvlabs.messagelink.protocol.Opening
import com.natvlabs.messagelink.push.PhoneDiary
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

val LocalDark = staticCompositionLocalOf { false }

// Google Sans, Google's own apps' typeface, comes through the phone's font provider like any Google Font; until it
// arrives (or on a phone without the provider) the system font stands in. Google Sans Flex comes from the provider
// in one weight only (every weight draws as 400), so the static family is used.
private val provider = GoogleFont.Provider(
    providerAuthority = "com.google.android.gms.fonts",
    providerPackage = "com.google.android.gms",
    certificates = R.array.com_google_android_gms_fonts_certs,
)
private val googleSans = GoogleFont("Google Sans")
private val sans = FontFamily(
    Font(googleSans, provider, FontWeight.Normal),
    Font(googleSans, provider, FontWeight.Medium),
    Font(googleSans, provider, FontWeight.SemiBold),
    Font(googleSans, provider, FontWeight.Bold),
)

// Code, tables and codes to type in a monospace face of the app's own: the phone's "monospace" draws proportionally on a Galaxy,
// so a Hermes table's columns would not line up. Roboto Mono comes through the font provider as Google Sans does; until it comes (or on a phone
// without the provider) the phone's own monospace stands in.
private val robotoMono = GoogleFont("Roboto Mono")
val Mono = FontFamily(
    Font(robotoMono, provider, FontWeight.Normal),
    Font(robotoMono, provider, FontWeight.Bold),
    DeviceFont(DeviceFontFamilyName("monospace"), FontWeight.Normal),
    DeviceFont(DeviceFontFamilyName("monospace"), FontWeight.Bold),
)

// Every style in Google Sans, the 15 emphasized ones (the expressive components' heavier titles and labels) included.
private val typography = Typography(fontFamily = sans)

/**
 * Asks for every weight of Google Sans as the app's first composition runs, while Android's splash is still up (MainActivity waits on [FontReady.ready],
 * within its bound): otherwise the system font stands in until it comes, and the first screen's words all move as it arrives. The
 * resolver keeps what it loaded, so the screens' text finds it there. Says to the diary, once a process, when it came, against the opening's clock.
 */
@Composable
fun PreloadFonts() {
    if (FontReady.ready) return
    val resolver = LocalFontFamilyResolver.current
    // Roboto Mono too, so a code block's words don't change face as it arrives; the splash does not wait for it.
    LaunchedEffect(resolver) { runCatching { resolver.preload(Mono) } }
    LaunchedEffect(resolver) {
        // A phone without the font provider has none to load: the splash goes on as before, and nothing is said.
        val loaded = runCatching { resolver.preload(sans) }.isSuccess
        FontReady.ready = true
        if (!loaded || FontReady.said) return@LaunchedEffect
        FontReady.said = true
        val line = FontReady.line(Opening.ms(), Opening.from)
        android.util.Log.i("MessageLink", line)
        withContext(Dispatchers.IO) { PhoneDiary.write(line) }
    }
}

/** Whether Google Sans has been asked for and come (or could not), and the diary's `font ready ms=<since the opening> from=<start|front>`: times only. */
internal object FontReady {
    /** Asked for and done with, loaded or not: what the splash waits on. Set on the main thread, read by the splash's pre-draw. */
    @Volatile var ready = false
    /** Said already in this process; read and set on the main thread. */
    var said = false

    fun line(ms: Long, from: String) = "font ready ms=$ms from=$from"
}

/**
 * Material 3 as Google's own apps use it: the wallpaper's colours (as the PC follows the Windows accent), Google Sans,
 * and expressive motion. The PC's identity stays where Material leaves room: the label colours and the service badges.
 * Sent bubbles take the PC's service colours (BubbleColours).
 */
@Composable
fun MessagesTheme(choice: Boolean? = null, content: @Composable () -> Unit) {
    // [choice]: the person's light or dark (Settings); null follows the phone.
    val dark = choice ?: isSystemInDarkTheme()
    val context = LocalContext.current
    val scheme = remember(context, dark) { (if (dark) dynamicDarkColorScheme(context) else dynamicLightColorScheme(context)).atMaterialTones(context, dark) }
    val view = LocalView.current
    if (!view.isInEditMode) SideEffect {
        val window = (view.context as Activity).window
        WindowCompat.getInsetsController(window, view).apply {
            isAppearanceLightStatusBars = !dark
            isAppearanceLightNavigationBars = !dark
        }
    }
    CompositionLocalProvider(LocalDark provides dark) {
        MaterialExpressiveTheme(colorScheme = scheme, motionScheme = MotionScheme.expressive(), typography = typography, content = content)
    }
}

/**
 * The app's dark colours whatever the person chose, for a screen that is always dark, as a camera is. The window's bars are left to the screen itself:
 * a screen inside the app's own window must not change them.
 */
@Composable
fun AlwaysDark(content: @Composable () -> Unit) {
    val context = LocalContext.current
    val scheme = remember(context) { dynamicDarkColorScheme(context).atMaterialTones(context, true) }
    CompositionLocalProvider(LocalDark provides true) {
        MaterialExpressiveTheme(colorScheme = scheme, motionScheme = MotionScheme.expressive(), typography = typography, content = content)
    }
}

/**
 * The surfaces and the primary container at Material's own tones of the phone's wallpaper palette, as Google Messages draws them. From Android 14 the
 * dynamic scheme is the phone maker's own role colours, and a Galaxy's sit a step lighter than Material's: a thread at #1D1D1F and
 * bar at #2A2A2C beside Google Messages' #131217 and #1F1E23, which are Material's tone 6 and tone 12. The palette's named tones are the
 * same on every phone, so the roles are taken from them; on a Pixel this changes next to nothing.
 */
private fun ColorScheme.atMaterialTones(context: Context, dark: Boolean): ColorScheme {
    fun palette(id: Int) = Color(context.getColor(id))
    // The neutral palette's tone 10 and 20 (dark) or 99, 95 and 90 (light), each moved to the tone a role asks for in CIE Lab, which keeps its tint.
    fun neutral(id: Int, tone: Float): Color {
        val lab = palette(id).convert(ColorSpaces.CieLab)
        return Color(tone, lab.green, lab.blue, 1f, ColorSpaces.CieLab).convert(ColorSpaces.Srgb)
    }
    return if (dark) {
        val surface = neutral(android.R.color.system_neutral1_900, 6f)
        copy(
            background = surface, surface = surface, surfaceDim = surface,
            surfaceBright = neutral(android.R.color.system_neutral1_800, 24f),
            surfaceContainerLowest = neutral(android.R.color.system_neutral1_900, 4f),
            surfaceContainerLow = palette(android.R.color.system_neutral1_900),
            surfaceContainer = neutral(android.R.color.system_neutral1_900, 12f),
            surfaceContainerHigh = neutral(android.R.color.system_neutral1_800, 17f),
            surfaceContainerHighest = neutral(android.R.color.system_neutral1_800, 22f),
            // Tone 30 of the accent: Google's sent bubble in dark, a muted blue-grey on a blue wallpaper (#394668 on a Galaxy).
            primaryContainer = palette(android.R.color.system_accent1_700),
            onPrimaryContainer = palette(android.R.color.system_accent1_100),
        )
    } else {
        val surface = neutral(android.R.color.system_neutral1_10, 98f)
        copy(
            background = surface, surface = surface, surfaceBright = surface,
            surfaceDim = neutral(android.R.color.system_neutral1_100, 87f),
            surfaceContainerLowest = Color.White,
            surfaceContainerLow = neutral(android.R.color.system_neutral1_10, 96f),
            surfaceContainer = neutral(android.R.color.system_neutral1_50, 94f),
            surfaceContainerHigh = neutral(android.R.color.system_neutral1_100, 92f),
            surfaceContainerHighest = palette(android.R.color.system_neutral1_100),
            primaryContainer = palette(android.R.color.system_accent1_100),
            onPrimaryContainer = palette(android.R.color.system_accent1_900),
        )
    }
}
