package com.natvlabs.messagelink.baselineprofile

import androidx.benchmark.macro.junit4.BaselineProfileRule
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * The journeys whose code the phone build compiles ahead of time: the merged rules become app/src/main/generated/baselineProfiles/baseline-prof.txt, and
 * the cold start alone also startup-prof.txt (R8's dex layout). Run by Profiles.ps1 (:app:generateBaselineProfile), never by hand on a phone.
 */
@RunWith(AndroidJUnit4::class)
class BaselineProfileGenerator {
    @get:Rule
    val rule = BaselineProfileRule()

    // Up to 6 runs of each, stopping sooner once three in a row add no rules: the 15 by default took seven minutes for the inbox's scroll alone, as
    // each scroll pages in a different part of the 2,000 conversations.
    private companion object { const val ITERATIONS = 6 }

    @Test
    fun coldStart() = rule.collect(PACKAGE, maxIterations = ITERATIONS, includeInStartupProfile = true) { startToInbox() }

    @Test
    fun inboxScroll() = rule.collect(PACKAGE, maxIterations = ITERATIONS) {
        startToInbox()
        scrollInbox()
    }

    @Test
    fun conversation() = rule.collect(PACKAGE, maxIterations = ITERATIONS) {
        startToInbox()
        openConversation(LONG_THREAD)
        scrollConversation()
        openMessageMenu()
        openGallery()
        typeInComposer()
        backToInbox()
    }

    @Test
    fun photoViewer() = rule.collect(PACKAGE, maxIterations = ITERATIONS) {
        startToInbox()
        openConversation(PHOTO_THREAD)
        openPhotoViewer()
        backToInbox()
    }
}
