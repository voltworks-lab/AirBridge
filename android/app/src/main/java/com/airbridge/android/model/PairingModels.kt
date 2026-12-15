package com.airbridge.android.model

import android.net.Uri
import android.os.Build
import org.json.JSONObject

data class PairingPayload(
    val version: Int = 1,
    val ssid: String? = null,
    val password: String? = null,
    val host: String,
    val port: Int = 57890,
    val pin: String,
    val band: String = "Auto",
    val device: String = Build.MODEL ?: "Android",
    val platform: String = "Android"
) {
    fun toJson(): String {
        return JSONObject().apply {
            put("v", version)
            if (!ssid.isNullOrBlank()) put("ssid", ssid)
            if (!password.isNullOrBlank()) put("pass", password)
            put("host", host)
            put("port", port)
            put("pin", pin)
            put("band", band)
            put("device", device)
            put("platform", platform)
        }.toString()
    }

    companion object {
        fun parse(raw: String): PairingPayload {
            val trimmed = raw.trim()
            if (trimmed.startsWith("{")) {
                val obj = JSONObject(trimmed)
                return PairingPayload(
                    version = obj.optInt("v", 1),
                    ssid = obj.optString("ssid").takeIf { it.isNotBlank() },
                    password = obj.optString("pass").takeIf { it.isNotBlank() },
                    host = obj.getString("host"),
                    port = obj.optInt("port", 57890),
                    pin = obj.getString("pin"),
                    band = obj.optString("band", "Auto"),
                    device = obj.optString("device", "Windows PC"),
                    platform = obj.optString("platform", "Windows")
                )
            }
            if (trimmed.startsWith("airbridge://", ignoreCase = true)) {
                val uri = Uri.parse(trimmed)
                return PairingPayload(
                    ssid = uri.getQueryParameter("ssid"),
                    password = uri.getQueryParameter("pass"),
                    host = uri.getQueryParameter("host") ?: error("Missing host"),
                    port = uri.getQueryParameter("port")?.toIntOrNull() ?: 57890,
                    pin = uri.getQueryParameter("pin") ?: error("Missing PIN"),
                    band = uri.getQueryParameter("band") ?: "Auto",
                    device = uri.getQueryParameter("device") ?: "Windows PC",
                    platform = "Windows"
                )
            }
            error("Unsupported pairing format")
        }
    }
}

data class SharedFileEntry(
    val id: String,
    val name: String,
    val size: Long,
    val sha256: String,
    val uri: Uri? = null
)

data class TransferProgress(
    val fileName: String,
    val direction: String,
    val bytesTransferred: Long,
    val totalBytes: Long,
    val speedMBps: Double,
    val completed: Boolean = false,
    val error: String? = null
) {
    val percent: Int
        get() = if (totalBytes > 0) ((bytesTransferred * 100) / totalBytes).toInt().coerceIn(0, 100) else 0
}

data class AppSettings(
    val deviceName: String = Build.MODEL ?: "Android",
    val serverPort: Int = 57890,
    val parallelStreams: Int = 4,
    val parallelThresholdMb: Int = 4,
    val weakSignalAlert: Boolean = true,
    val enableDiscovery: Boolean = true,
    val requirePin: Boolean = true,
    val keepScreenOn: Boolean = false,
    /** SAF tree the user picked for saved files; blank means Downloads/AirBridge. */
    val receiveTreeUri: String = "",
    /** When true the measured-best turbo values are applied and the fields are locked. */
    val autoTune: Boolean = true
)

data class ActiveDevice(
    val id: String,
    val name: String,
    val platform: String,
    val ip: String,
    val port: Int,
    val band: String,
    val status: String,
    val lastSeenMs: Long,
    val requirePin: Boolean = false
)
