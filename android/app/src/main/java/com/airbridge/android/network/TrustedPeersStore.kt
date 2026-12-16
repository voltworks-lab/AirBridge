package com.airbridge.android.network

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject

/**
 * Persistent trust tokens for peers that already proved the pairing PIN once.
 *
 * A peer presenting a stored token is accepted without re-entering the PIN, even
 * after the server (and its PIN) restarts. Tokens are only ever accepted over the
 * local network, and a peer can be forgotten from the connection card.
 */
class TrustedPeersStore(context: Context) {

    private val prefs = context.applicationContext
        .getSharedPreferences("airbridge_trust", Context.MODE_PRIVATE)
    private val lock = Any()

    fun isTrusted(token: String): Boolean {
        if (token.isBlank()) return false
        synchronized(lock) {
            return read().any { it.first == token }
        }
    }

    fun trust(token: String, name: String) {
        if (token.length < MIN_TOKEN_LENGTH) return
        synchronized(lock) {
            val entries = read().filterNot { it.first == token } + (token to name.trim())
            write(entries.takeLast(MAX_PEERS))
        }
    }

    fun revoke(token: String) {
        if (token.isBlank()) return
        synchronized(lock) {
            write(read().filterNot { it.first == token })
        }
    }

    /** Removes every remembered token for a peer with this name (Forget on the phone). */
    fun revokeByName(name: String) {
        if (name.isBlank()) return
        synchronized(lock) {
            write(read().filterNot { it.second.equals(name, ignoreCase = true) })
        }
    }

    fun count(): Int = synchronized(lock) { read().size }

    private fun read(): List<Pair<String, String>> = try {
        val arr = JSONArray(prefs.getString(KEY, "[]"))
        (0 until arr.length()).mapNotNull { i ->
            val obj = arr.optJSONObject(i) ?: return@mapNotNull null
            val token = obj.optString("token")
            if (token.isBlank()) null else token to obj.optString("name")
        }
    } catch (_: Exception) {
        emptyList()
    }

    private fun write(entries: List<Pair<String, String>>) {
        val arr = JSONArray()
        entries.forEach { (token, name) ->
            arr.put(JSONObject().put("token", token).put("name", name))
        }
        prefs.edit().putString(KEY, arr.toString()).apply()
    }

    companion object {
        const val MIN_TOKEN_LENGTH = 16
        private const val KEY = "trusted_peers"
        private const val MAX_PEERS = 16
    }
}
