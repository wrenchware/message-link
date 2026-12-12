package com.natvlabs.messagelink.push

import android.content.Context
import android.content.pm.ApplicationInfo
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.google.firebase.FirebaseApp
import com.google.firebase.FirebaseOptions
import com.google.firebase.messaging.FirebaseMessaging
import com.natvlabs.messagelink.protocol.PushOffer
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.suspendCancellableCoroutine
import java.io.File
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.util.Base64
import kotlin.coroutines.resume

/**
 * The phone's push address: a P-256 key made in Android's keystore that never leaves it, a 16-byte secret, and Firebase's
 * token for this app, set up from the server's offer at run time (the server's owner's own Firebase project; no
 * google-services file in the build). The secret is kept in the app's no-backup folder: on its own it opens nothing, the
 * key being the keystore's.
 */
object PhonePushes {
    private val firebaseGate = Any()
    private const val ALIAS = "messages-push"
    private const val AUTH_FILE = "push-auth"
    private const val OFFER_FILE = "push-offer.json"
    /** The sample server's made-up project (SamplePushes.Project): a debug build registers for it without Firebase, to try pushes in the emulator. */
    const val SAMPLE_PROJECT = "sample-project"

    /** Firebase handed this app a new token (MessagingService.onNewToken); a live connection registers it at once. */
    val tokenChanges = kotlinx.coroutines.flow.MutableSharedFlow<Unit>(extraBufferCapacity = 1)

    private val keystore get() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    /** This phone's public key, as the 65-byte point a push is sealed to; made the first time it is asked for. */
    fun publicKey(): ByteArray {
        val store = keystore
        if (!store.containsAlias(ALIAS)) {
            KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                initialize(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_AGREE_KEY).setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1")).build())
            }.generateKeyPair()
        }
        return PushCrypto.encode(store.getCertificate(ALIAS).publicKey as ECPublicKey)
    }

    fun privateKey(): PrivateKey = keystore.getKey(ALIAS, null) as PrivateKey

    /** The secret pushes are sealed with, made once. */
    fun auth(context: Context): ByteArray {
        val file = File(context.noBackupFilesDir, AUTH_FILE)
        runCatching { file.readBytes() }.getOrNull()?.takeIf { it.size == 16 }?.let { return it }
        return ByteArray(16).also { SecureRandom().nextBytes(it); file.writeBytes(it) }
    }

    /** Opens a push: its base64 from Firebase's data, sealed to this phone. Null for one that does not open (another key, or not a push of this server's). */
    fun open(context: Context, sealedPush: String): com.natvlabs.messagelink.protocol.PushMessage? = runCatching {
        val bytes = PushCrypto.decrypt(Base64.getDecoder().decode(sealedPush), privateKey(), publicKey(), auth(context))
        WireJson.decodeFromString(com.natvlabs.messagelink.protocol.PushMessage.serializer(), String(bytes, Charsets.UTF_8))
    }.getOrNull()

    /**
     * Firebase's token for this app under [offer]: Firebase is set up with the offer's settings (and they are kept, so a push that wakes the app finds it set up),
     * then asked. Null when the offer names no app of this package, or Firebase gives none. A debug build answers the sample server's made-up project with a
     * stand-in, since no Firebase stands behind it.
     */
    suspend fun tokenFor(context: Context, offer: PushOffer): String? {
        val app = offer.apps.firstOrNull { it.`package` == context.packageName } ?: return null
        if (offer.projectId == SAMPLE_PROJECT) {
            val debuggable = (context.applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE) != 0
            return if (debuggable) "sample:" + Base64.getUrlEncoder().withoutPadding().encodeToString(publicKey().copyOf(9)) else null
        }
        if (offer.projectId.isNullOrBlank() || offer.senderId.isNullOrBlank() || offer.apiKey.isNullOrBlank()) return null
        val ready = synchronized(firebaseGate) {
            File(context.noBackupFilesDir, OFFER_FILE).writeText(WireJson.encodeToString(PushOffer.serializer(), offer))
            setUp(context, offer, app.appId)
        }
        if (ready == null) return null
        // getToken and deleteToken are deprecated since Firebase Messaging 25.1 (registration by installation id), with no removal date: kept until the
        // new registration is tried on the phone (MessagingService.onNewToken).
        @Suppress("DEPRECATION")
        return suspendCancellableCoroutine { waiting ->
            FirebaseMessaging.getInstance().token.addOnCompleteListener { task -> waiting.resume(if (task.isSuccessful) task.result else null) }
        }
    }

    /** Firebase set up again from the kept offer, as the app starts (a push may be what started it). */
    fun restore(context: Context) {
        synchronized(firebaseGate) {
            // Read under the same lock as replacing or forgetting the offer: a delayed startup worker must not restore an old server's project.
            val offer = runCatching { WireJson.decodeFromString(PushOffer.serializer(), File(context.noBackupFilesDir, OFFER_FILE).readText()) }.getOrNull() ?: return
            val app = offer.apps.firstOrNull { it.`package` == context.packageName } ?: return
            setUp(context, offer, app.appId)
        }
    }

    private fun setUp(context: Context, offer: PushOffer, appId: String): FirebaseApp? = runCatching {
        val wanted = FirebaseOptions.Builder().setProjectId(offer.projectId).setApplicationId(appId).setApiKey(offer.apiKey!!).setGcmSenderId(offer.senderId).build()
        val existing = FirebaseApp.getApps(context).firstOrNull { it.name == FirebaseApp.DEFAULT_APP_NAME }
        // Set up for another server's project (the phone forgot one and joined another in the same run): set up afresh, or Firebase would hand back a
        // token of the old project, which the new server cannot send to.
        if (existing != null && existing.options == wanted) existing
        else { existing?.delete(); FirebaseApp.initializeApp(context, wanted) }
    }.getOrNull()

    /** Forgets the offer and the secret with the server (the key stays: it is nothing without a server that knows it). */
    fun forget(context: Context) {
        synchronized(firebaseGate) {
            File(context.noBackupFilesDir, OFFER_FILE).delete()
            File(context.noBackupFilesDir, AUTH_FILE).delete()
            @Suppress("DEPRECATION")
            runCatching { FirebaseMessaging.getInstance().deleteToken() }
        }
    }

    fun encode(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)
}
