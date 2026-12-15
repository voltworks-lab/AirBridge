package com.airbridge.android.network

import android.content.Context
import android.os.Build
import com.airbridge.android.model.AppSettings

class SettingsRepository(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("airbridge_settings", Context.MODE_PRIVATE)

    fun load(): AppSettings {
        val defaultName = Build.MODEL ?: "Android"
        val version = prefs.getInt("settings_version", 1)
        val rawThreshold = prefs.getInt("parallel_threshold_mb", 4).coerceIn(1, 128)
        val rawRequirePin = prefs.getBoolean("require_pin", true)
        val autoTune = prefs.getBoolean("auto_tune", true)

        val settings = AppSettings(
            deviceName = prefs.getString("device_name", defaultName).orEmpty().ifBlank { defaultName },
            serverPort = prefs.getInt("server_port", 57890).coerceIn(1024, 65535),
            parallelStreams = if (autoTune) 4 else prefs.getInt("parallel_streams", 4).coerceIn(1, 8),
            parallelThresholdMb = if (autoTune) 4 else if (version < 2 && rawThreshold == 8) 4 else rawThreshold,
            weakSignalAlert = prefs.getBoolean("weak_signal_alert", true),
            enableDiscovery = prefs.getBoolean("enable_discovery", true),
            requirePin = rawRequirePin,
            keepScreenOn = prefs.getBoolean("keep_screen_on", false),
            receiveTreeUri = prefs.getString("receive_tree_uri", "").orEmpty(),
            autoTune = autoTune
        )
        if (version < 2) {
            save(settings)
        }
        return settings
    }

    fun save(settings: AppSettings) {
        prefs.edit()
            .putInt("settings_version", 2)
            .putString("device_name", settings.deviceName)
            .putInt("server_port", settings.serverPort.coerceIn(1024, 65535))
            .putInt("parallel_streams", settings.parallelStreams.coerceIn(1, 8))
            .putInt("parallel_threshold_mb", settings.parallelThresholdMb.coerceIn(1, 128))
            .putBoolean("weak_signal_alert", settings.weakSignalAlert)
            .putBoolean("enable_discovery", settings.enableDiscovery)
            .putBoolean("require_pin", settings.requirePin)
            .putBoolean("keep_screen_on", settings.keepScreenOn)
            .putString("receive_tree_uri", settings.receiveTreeUri)
            .putBoolean("auto_tune", settings.autoTune)
            .apply()
    }
}
