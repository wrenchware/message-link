package com.natvlabs.messagelink.baselineprofile

import androidx.benchmark.macro.BaselineProfileMode
import androidx.benchmark.macro.CompilationMode
import androidx.benchmark.macro.FrameTimingMetric
import androidx.benchmark.macro.StartupMode
import androidx.benchmark.macro.StartupTimingMetric
import androidx.benchmark.macro.junit4.MacrobenchmarkRule
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.junit.runners.Parameterized

/**
 * Cold start, the inbox scroll and the conversation scroll on benchmarkPhone (phone shrunk as it ships, but profileable), each with nothing compiled, with
 * only what the Baseline Profile names compiled (what a sideloaded or store install gets before Android compiles more), and with everything compiled
 * (what Build.ps1 -Phone -Install forces). Run by Profiles.ps1 -Measure on the emulator: the numbers are the emulator's, not a phone's.
 */
@RunWith(Parameterized::class)
class Benchmarks(private val mode: CompilationMode) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun modes(): List<CompilationMode> = listOf(
            CompilationMode.None(),
            // Require: a build without the profile fails rather than quietly timing nothing compiled.
            CompilationMode.Partial(BaselineProfileMode.Require),
            CompilationMode.Full(),
        )
    }

    @get:Rule
    val rule = MacrobenchmarkRule()

    @Test
    fun coldStart() = rule.measureRepeated(
        packageName = PACKAGE, metrics = listOf(StartupTimingMetric()), compilationMode = mode, startupMode = StartupMode.COLD, iterations = 10,
        setupBlock = { pressHome() },
    ) {
        startActivityAndWait()
        awaitInbox()
    }

    @Test
    fun inboxScroll() = rule.measureRepeated(
        packageName = PACKAGE, metrics = listOf(FrameTimingMetric()), compilationMode = mode, iterations = 5,
        // Opened fresh each time, so the scroll meets the list's code as a person's first scroll after opening the app does.
        setupBlock = { startToInbox() },
    ) {
        scrollInbox()
    }

    @Test
    fun conversationScroll() = rule.measureRepeated(
        packageName = PACKAGE, metrics = listOf(FrameTimingMetric()), compilationMode = mode, iterations = 5,
        setupBlock = {
            startToInbox()
            openConversation(LONG_THREAD)
        },
    ) {
        scrollConversation()
    }
}
