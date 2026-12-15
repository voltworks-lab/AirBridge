package com.airbridge.android.network

import android.content.Context
import java.security.SecureRandom

/**
 * Remembers the most recently verified Windows PC so that share-sheet uploads and the
 * connection-status card work without re-entering the IP/PIN every time.
 *
 * [Peer.token] is a long-lived trust token exchanged on the first successful PIN
 * pairing; it lets both sides reconnect after restarts without a new PIN.
 */
class LastPeerStore(context: Context) {

    data class Peer(
        val host: String,
        val port: Int,
        val pin: String,
        val name: String,
        val token: String = ""
    )

    private val prefs = context.applicationContext
        .getSharedPreferences("airbridge_settings", Context.MODE_PRIVATE)

    fun load(): Peer? {
        val host = prefs.getString(KEY_HOST, null)?.trim().orEmpty()
        if (host.isEmpty()) return null
        return Peer(
            host = host,
            port = prefs.getInt(KEY_PORT, 57890).coerceIn(1, 65535),
            pin = prefs.getString(KEY_PIN, "").orEmpty(),
            name = prefs.getString(KEY_NAME, "").orEmpty(),
            token = prefs.getString(KEY_TOKEN, "").orEmpty()
        )
    }

    fun save(host: String, port: Int, pin: String, name: String, token: String? = null) {
        val cleanHost = host.trim()
        if (cleanHost.isEmpty()) return
        val editor = prefs.edit()
            .putString(KEY_HOST, cleanHost)
            .putInt(KEY_PORT, port.coerceIn(1, 65535))
            .putString(KEY_PIN, pin.trim())
            .putString(KEY_NAME, name.trim())
        if (token != null) editor.putString(KEY_TOKEN, token.trim())
        editor.apply()
    }

    fun clear() {
        prefs.edit()
            .remove(KEY_HOST)
            .remove(KEY_PORT)
            .remove(KEY_PIN)
            .remove(KEY_NAME)
            .remove(KEY_TOKEN)
            .apply()
    }

    companion object {
        private const val KEY_HOST = "last_peer_host"
        private const val KEY_PORT = "last_peer_port"
        private const val KEY_PIN = "last_peer_pin"
        private const val KEY_NAME = "last_peer_name"
        private const val KEY_TOKEN = "last_peer_token"

        /** 192 bits of randomness, hex encoded. */
        fun newTrustToken(): String {
            val bytes = ByteArray(24)
            SecureRandom().nextBytes(bytes)
            return bytes.joinToString("") { "%02x".format(it) }
        }
    }
}
