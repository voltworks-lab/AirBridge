package com.airbridge.android.network

import android.content.Context
import android.net.wifi.WifiManager

data class WifiSignalSnapshot(
    val band: String,
    val frequencyMhz: Int,
    val rssiDbm: Int,
    val linkSpeedMbps: Int,
    val isWeakFiveGhz: Boolean,
    val isHotspotApMode: Boolean = false
)

class SignalMonitor(context: Context) {
    private val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager

    @Suppress("DEPRECATION")
    fun readCurrentSignal(): WifiSignalSnapshot {
        val info = wifiManager.connectionInfo
        val freq = info?.frequency ?: 0
        val rssi = info?.rssi ?: -127
        val speed = info?.linkSpeed ?: 0

        if (rssi <= -120 || freq <= 0) {
            return WifiSignalSnapshot(
                band = "Hotspot / Direct",
                frequencyMhz = 0,
                rssiDbm = 0,
                linkSpeedMbps = 0,
                isWeakFiveGhz = false,
                isHotspotApMode = true
            )
        }

        val band = when {
            freq >= 4900 -> "5 GHz"
            freq in 2400..2500 -> "2.4 GHz"
            else -> "Wi-Fi"
        }

        val weak5g = band == "5 GHz" && rssi < -72
        return WifiSignalSnapshot(
            band = band,
            frequencyMhz = freq,
            rssiDbm = rssi,
            linkSpeedMbps = speed,
            isWeakFiveGhz = weak5g,
            isHotspotApMode = false
        )
    }

    fun shouldSuggestFallbackTo24Ghz(snapshot: WifiSignalSnapshot, currentThroughputMBps: Double): Boolean {
        if (snapshot.isWeakFiveGhz) return true
        return snapshot.band == "5 GHz" && currentThroughputMBps in 0.01..2.0
    }
}
