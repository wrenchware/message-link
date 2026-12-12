# R8 rules for the phone build (build.gradle.kts). Most libraries bring their own: OkHttp, kotlinx.serialization, Compose.

# The bound Tailscale node (android/tailnet, gomobile): Go calls back into these classes by name through JNI.
-keep class go.** { *; }
-keep class com.natvlabs.messagelink.gobind.** { *; }
