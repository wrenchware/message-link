// Message Link for Android. Build with .\Build.ps1, which takes the JDK, the Android SDK and
// Gradle from the main checkout's .local.
pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
    }
}

rootProject.name = "messages-android"
include(":app")
// The app journeys that make its Baseline and Startup Profiles, and the Macrobenchmarks that time them.
include(":baselineprofile")
