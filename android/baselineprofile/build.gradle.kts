// The app journeys that make Message Link for Android's Baseline and Startup Profiles, and the Macrobenchmarks that time them.
// They run on an emulator joined to the sample server, never on a phone: Profiles.ps1 starts the server, joins and names the one device.
plugins {
    alias(libs.plugins.android.test)
    alias(libs.plugins.baselineprofile)
}

android {
    namespace = "com.natvlabs.messagelink.baselineprofile"
    compileSdk = 37

    defaultConfig {
        // Profiles are collected without root from Android 13; the emulator Profiles.ps1 uses runs 17.
        minSdk = 33
        targetSdk = 37
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        // The numbers are the emulator's, said so wherever they are written down; Macrobenchmark otherwise refuses to time one.
        testInstrumentationRunnerArguments["androidx.benchmark.suppressErrors"] = "EMULATOR"
    }

    targetProjectPath = ":app"
    // The app's phone build, from which the plugin makes nonMinifiedPhone and benchmarkPhone here and in the app.
    buildTypes { create("phone") }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

// Profiles.ps1 moves this module's output to a short folder: adb pulls each journey's profile and trace into it under the device's name, and cannot
// write a path longer than Windows' 260 characters, which a worktree's path can pass.
providers.gradleProperty("profilesBuildDir").orNull?.let { layout.buildDirectory.set(file(it)) }

// Only the phone build is profiled: the app's release build type is never installed, and profiling it as well would run every journey twice.
androidComponents {
    beforeVariants { variant -> if (variant.buildType !in setOf("phone", "nonMinifiedPhone", "benchmarkPhone")) variant.enable = false }
}

baselineProfile {
    // The device Profiles.ps1 names in ANDROID_SERIAL, and no other: Gradle would otherwise test on every device adb sees, a plugged-in phone too.
    useConnectedDevices = true
}

dependencies {
    implementation(libs.androidx.test.ext.junit)
    implementation(libs.androidx.test.uiautomator)
    implementation(libs.androidx.benchmark.macro.junit4)
}
