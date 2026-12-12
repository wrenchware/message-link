import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
    // The app journeys' Baseline and Startup Profiles (baselineprofile/), compiled into the phone build.
    alias(libs.plugins.baselineprofile)
}

android {
    namespace = "com.natvlabs.messagelink"
    // 37.2: Compose 1.13 (BOM 2026.11.01) asks for at least 37.1. targetSdk stays 37.
    compileSdk {
        version = release(37) { minorApiLevel = 2 }
    }

    defaultConfig {
        applicationId = "com.natvlabs.messagelink"
        // Android 12: wallpaper colours, the system splash screen and conversation notifications are all there.
        minSdk = 31
        targetSdk = 37
        // Google Play takes each upload only with a higher number than the last (Build.ps1 -Play passes the commit count); 1 everywhere else.
        versionCode = (project.findProperty("versionCode") as String?)?.toInt() ?: 1
        versionName = "0.1.$versionCode"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    // Google Play's upload key (Build.ps1 -Play): a properties file in the main checkout's .local naming the keystore beside it, never in the
    // repository. Play signs what it hands out with its own key, so this one only proves who made an upload.
    val playKey = (project.findProperty("playKey") as String?)?.let(::file)?.takeIf { it.isFile }
    signingConfigs {
        if (playKey != null) create("play") {
            val key = Properties().apply { playKey.inputStream().use { load(it) } }
            storeFile = playKey.resolveSibling(key.getProperty("storeFile"))
            storePassword = key.getProperty("password")
            keyAlias = key.getProperty("alias")
            keyPassword = key.getProperty("password")
        }
    }

    buildTypes {
        // What goes to Google Play's internal testing track (Build.ps1 -Play), the one way Android Auto shows a templated messaging app in a car: a
        // sideloaded one shows only in the desktop head unit. Shrunk as the phone build is; com.natvlabs.messagelink, beside .dev.
        getByName("release") {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.findByName("play")
            // The processors the app's Tailscale node is built for (Build-Tailnet.ps1): Play then offers it to no phone it cannot run on.
            ndk { abiFilters += listOf("arm64-v8a", "x86_64") }
        }
        // A development copy installs beside a release one, as the PC's development copy runs beside the installed app.
        debug { applicationIdSuffix = ".dev" }
        // The development copy for daily use on a phone: the same package and key, so it replaces a debug build in place and keeps its join and
        // kept list, but built as a release is: not debuggable and shrunk by R8, for the phone only. A debuggable build interprets its code, and
        // most of its cold start's wait goes to turning the kept list back into objects.
        create("phone") {
            initWith(getByName("debug"))
            isDebuggable = false
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.getByName("debug")
            // The phone's processor; -PphoneAbi=x86_64 makes one for the emulator, to try the shrunk build there first.
            ndk { abiFilters += (project.findProperty("phoneAbi") as String?) ?: "arm64-v8a" }
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures { compose = true }

    // The protocol checks run on the JVM, where OkHttp asks android.util.Log whether to log: answered with defaults rather than thrown.
    testOptions { unitTests.isReturnDefaultValues = true }
}

// The plugin adds nonMinifiedPhone (the journeys run on it to make the profiles) and benchmarkPhone (shrunk as phone is, but profileable, for the
// Macrobenchmarks) beside phone. Both take phone's processor, so -PphoneAbi=x86_64 makes them for the emulator (baselineprofile/Profiles.ps1).
baselineProfile {
    // Checked in under src/main/generated/baselineProfiles and made only when asked: a build never needs a device.
    saveInSrc = true
    mergeIntoMain = true
    automaticGenerationDuringBuild = false
    // R8 puts the classes the startup profile names first in the primary dex, so a cold start reads fewer pages.
    dexLayoutOptimization = true
    // The journeys run on the phone build alone: the release build type is never installed, and gets the same merged profile.
    variants { create("phone") }
}

// The phone variant's journeys, named as a dependency rather than through the variant's from(project(...)): Gradle 10 refuses a Project object as a
// dependency, which from() hands on. The plugin makes the configuration once the variants are known.
configurations.matching { it.name == "phoneBaselineProfile" }.configureEach { dependencies.add(project.dependencies.project(":baselineprofile")) }

kotlin {
    compilerOptions {
        // Material 3 Expressive and the adaptive panes are still marked experimental in places.
        optIn.addAll(
            "androidx.compose.material3.ExperimentalMaterial3Api",
            "androidx.compose.material3.ExperimentalMaterial3ExpressiveApi",
            "androidx.compose.material3.adaptive.ExperimentalMaterial3AdaptiveApi",
            "androidx.compose.foundation.ExperimentalFoundationApi",
            // The embedded photo picker of the composer's gallery panel (MediaPanel.kt), still alpha.
            "androidx.photopicker.compose.ExperimentalPhotoPickerComposeApi",
        )
    }
}

dependencies {
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.lifecycle.viewmodel.compose)
    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.ui.tooling.preview)
    implementation(libs.compose.ui.text.google.fonts)
    implementation(libs.compose.material3)
    implementation(libs.adaptive)
    implementation(libs.adaptive.layout)
    implementation(libs.adaptive.navigation3)
    implementation(libs.navigation3.runtime)
    implementation(libs.navigation3.ui)
    implementation(libs.kotlinx.serialization.core)
    implementation(libs.kotlinx.serialization.json)
    implementation(libs.kotlinx.coroutines.android)
    implementation(libs.firebase.messaging)
    implementation(libs.androidx.work)
    implementation(libs.okhttp)
    implementation(libs.photopicker.compose)
    // The gallery panel's viewfinder and the full-screen camera (InAppCamera.kt).
    implementation(libs.camera.core)
    implementation(libs.camera.camera2)
    implementation(libs.camera.lifecycle)
    implementation(libs.camera.video)
    implementation(libs.camera.view)
    // Puts the Baseline Profile in place on a sideloaded install (no store hands one over), and lets Macrobenchmark install it.
    implementation(libs.androidx.profileinstaller)
    // Message Link in Android Auto's launcher: its conversations with Reply (car/CarMessaging.kt).
    implementation(libs.car.app)
    // The server's join code read off the camera (ui/join/ScanScreen.kt), and Tailscale's sign-in and the setup guides in a Custom Tab.
    implementation(libs.zxing.core)
    implementation(libs.androidx.browser)
    // Hermes's Markdown in its bubbles (ui/conversation/HermesMarkdown.kt).
    implementation(libs.commonmark)
    implementation(libs.commonmark.tables)
    implementation(libs.commonmark.strikethrough)
    implementation(libs.commonmark.tasklist)
    // Reacting with any emoji (ui/conversation/EveryReaction.kt).
    implementation(libs.emoji.picker)
    // The app's own Tailscale node (tailnet/), built by Build-Tailnet.ps1 with gomobile.
    implementation(files("libs/tailnet.aar"))
    debugImplementation(libs.compose.ui.tooling)
    // The protocol client's checks run on the PC's JVM against the sample-data server (android/Test-Protocol.ps1).
    testImplementation(libs.junit)
    testImplementation(libs.kotlinx.coroutines.test)
    androidTestImplementation(libs.androidx.test.ext.junit)
    androidTestImplementation(libs.androidx.test.runner)
    androidTestImplementation(libs.androidx.test.uiautomator)
}

tasks.withType<Test>().configureEach {
    // Where the sample server is, when Test-Protocol.ps1 gives it; without it the protocol checks are skipped.
    System.getenv("MESSAGES_SAMPLE_SERVER")?.let { environment("MESSAGES_SAMPLE_SERVER", it) }
    // The shared rows the phone writes, held against the fixture the PC's harness reads (SharedRowsFixtureTest).
    listOf("MESSAGES_ROW_FIXTURE", "MESSAGES_ROW_FIXTURE_WRITE").forEach { name -> System.getenv(name)?.let { environment(name, it) } }
    testLogging { events("passed", "skipped", "failed"); showStandardStreams = true }
}
