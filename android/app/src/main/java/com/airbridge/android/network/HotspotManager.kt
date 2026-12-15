package com.airbridge.android.network

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.location.LocationManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import androidx.core.content.ContextCompat
import androidx.core.location.LocationManagerCompat
import java.net.Inet4Address
import java.net.NetworkInterface

sealed class HotspotStartResult {
    data class Started(val ssid: String, val password: String, val hostIp: String) : HotspotStartResult()
    data class PermissionMissing(val permissions: List<String>) : HotspotStartResult()
    data object LocationDisabled : HotspotStartResult()
    data class Failed(val reason: String) : HotspotStartResult()
}

class HotspotManager(private val context: Context) {
    private val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private var reservation: WifiManager.LocalOnlyHotspotReservation? = null

    fun getRequiredHotspotPermissions(): List<String> {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            listOf(Manifest.permission.NEARBY_WIFI_DEVICES, Manifest.permission.ACCESS_FINE_LOCATION)
        } else {
            listOf(Manifest.permission.ACCESS_FINE_LOCATION)
        }
    }

    fun getMissingPermissions(): List<String> {
        val needed = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            listOf(Manifest.permission.NEARBY_WIFI_DEVICES)
        } else {
            listOf(Manifest.permission.ACCESS_FINE_LOCATION)
        }
        return needed.filter {
            ContextCompat.checkSelfPermission(context, it) != PackageManager.PERMISSION_GRANTED
        }
    }

    fun isLocationEnabled(): Boolean {
        val lm = context.getSystemService(Context.LOCATION_SERVICE) as LocationManager
        return LocationManagerCompat.isLocationEnabled(lm)
    }

    fun createLocationSettingsIntent(): Intent = Intent(Settings.ACTION_LOCATION_SOURCE_SETTINGS)

    fun createManualHotspotSettingsIntent(): Intent {
        return Intent(Settings.ACTION_WIRELESS_SETTINGS)
    }

    @SuppressLint("MissingPermission")
    fun startLocalHotspot(onResult: (HotspotStartResult) -> Unit) {
        val missing = getMissingPermissions()
        if (missing.isNotEmpty()) {
            onResult(HotspotStartResult.PermissionMissing(missing))
            return
        }

        // Android 12 and below strictly require Location ON; some OEM Android 13+ ROMs also enforce it
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU && !isLocationEnabled()) {
            onResult(HotspotStartResult.LocationDisabled)
            return
        }

        stopLocalHotspot()

        try {
            wifiManager.startLocalOnlyHotspot(object : WifiManager.LocalOnlyHotspotCallback() {
                override fun onStarted(res: WifiManager.LocalOnlyHotspotReservation) {
                    reservation = res
                    val (ssid, pass) = extractCredentials(res)
                    // Give interface a short moment to acquire 192.168.x.1
                    Handler(Looper.getMainLooper()).postDelayed({
                        val ip = findLocalHotspotOrLanIp() ?: "192.168.49.1"
                        onResult(HotspotStartResult.Started(ssid, pass, ip))
                    }, 500)
                }

                override fun onStopped() {
                    reservation = null
                }

                override fun onFailed(reason: Int) {
                    if (reason == ERROR_INCOMPATIBLE_MODE) {
                        onResult(HotspotStartResult.Failed("Disable your regular Wi-Fi/Hotspot first, or use Manual Hotspot mode."))
                    } else if (!isLocationEnabled()) {
                        onResult(HotspotStartResult.LocationDisabled)
                    } else {
                        onResult(HotspotStartResult.Failed("LocalOnlyHotspot failed (code $reason). Use Manual Hotspot fallback."))
                    }
                }
            }, Handler(Looper.getMainLooper()))
        } catch (se: SecurityException) {
            if (!isLocationEnabled()) {
                onResult(HotspotStartResult.LocationDisabled)
            } else {
                onResult(HotspotStartResult.Failed("Permission denied by OS/OEM (${se.message}). Try Manual Hotspot fallback."))
            }
        }
    }

    fun stopLocalHotspot() {
        try {
            reservation?.close()
        } catch (_: Exception) {
        } finally {
            reservation = null
        }
    }

    @Suppress("DEPRECATION")
    private fun extractCredentials(res: WifiManager.LocalOnlyHotspotReservation): Pair<String, String> {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val softAp = res.softApConfiguration
            val ssid = softAp?.ssid ?: "AirBridge_AP"
            val pass = softAp?.passphrase ?: ""
            return ssid to pass
        }
        val cfg = res.wifiConfiguration
        return (cfg?.SSID ?: "AirBridge_AP") to (cfg?.preSharedKey ?: "")
    }

    fun findLocalHotspotOrLanIp(): String? {
        val candidates = mutableListOf<Pair<String, String>>()
        val interfaces = NetworkInterface.getNetworkInterfaces() ?: return null
        for (ni in interfaces) {
            if (!ni.isUp || ni.isLoopback) continue
            for (addr in ni.inetAddresses) {
                if (addr is Inet4Address && !addr.isLoopbackAddress) {
                    candidates += ni.name.lowercase() to addr.hostAddress.orEmpty()
                }
            }
        }
        // Prefer hotspot / AP interfaces (ap0, swlan0, wlan1, wlan0)
        return candidates.firstOrNull { (name, _) ->
            name.contains("ap") || name.contains("swlan") || name.contains("wlan")
        }?.second ?: candidates.firstOrNull()?.second
    }
}
