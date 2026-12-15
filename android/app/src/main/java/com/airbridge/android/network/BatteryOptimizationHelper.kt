package com.airbridge.android.network

import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.provider.Settings

object BatteryOptimizationHelper {

    fun isIgnoringBatteryOptimizations(context: Context): Boolean {
        val pm = context.getSystemService(Context.POWER_SERVICE) as PowerManager
        return pm.isIgnoringBatteryOptimizations(context.packageName)
    }

    @SuppressLint("BatteryLife")
    fun createExemptionIntent(context: Context): Intent {
        return Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
            data = Uri.parse("package:${context.packageName}")
        }
    }

    /** Short brand name shown on the battery settings button. */
    fun getOemShortName(): String {
        val brand = Build.MANUFACTURER.lowercase()
        return when {
            brand.contains("xiaomi") || brand.contains("redmi") || brand.contains("poco") -> "HyperOS / MIUI"
            brand.contains("realme") || brand.contains("oppo") || brand.contains("oneplus") -> "ColorOS / OxygenOS"
            brand.contains("samsung") -> "One UI"
            brand.contains("vivo") || brand.contains("iqoo") -> "Funtouch / OriginOS"
            brand.contains("huawei") || brand.contains("honor") -> "HarmonyOS / MagicOS"
            brand.contains("motorola") -> "My UX"
            else -> "OEM"
        }
    }

    fun getOemBatteryGuidance(): String {
        val brand = Build.MANUFACTURER.lowercase()
        return when {
            brand.contains("xiaomi") || brand.contains("redmi") || brand.contains("poco") ->
                "MIUI/HyperOS detected: Enable 'No restrictions' in App Battery Saver and lock AirBridge in Recents."
            brand.contains("realme") || brand.contains("oppo") || brand.contains("oneplus") ->
                "ColorOS/OxygenOS detected: Enable 'Allow background activity' under App Battery Usage."
            brand.contains("samsung") ->
                "One UI detected: Set Battery to 'Unrestricted' so background sockets stay alive with screen off."
            else ->
                "Allow unrestricted background battery usage for large screen-off transfers."
        }
    }
}
