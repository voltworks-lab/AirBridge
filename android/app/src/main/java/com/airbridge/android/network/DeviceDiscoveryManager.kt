package com.airbridge.android.network

import android.content.Context
import android.net.wifi.WifiManager
import com.airbridge.android.model.ActiveDevice
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

class DeviceDiscoveryManager(
    context: Context,
    private val scope: CoroutineScope,
    private val beaconProvider: () -> JSONObject,
    private val onDevicesChanged: (List<ActiveDevice>) -> Unit
) {
    companion object {
        const val DISCOVERY_PORT = 57891
        private const val STALE_MS = 10_000L
        private const val MAX_TRACKED_DEVICES = 128
        private const val MIN_BEACON_INTERVAL_MS = 500L
    }

    private val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val selfId = UUID.randomUUID().toString().replace("-", "").take(12)
    private val devices = ConcurrentHashMap<String, ActiveDevice>()
    private val lastBeaconMs = ConcurrentHashMap<String, Long>()

    private var socket: DatagramSocket? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var job: Job? = null

    @Volatile
    var isEnabled: Boolean = true

    fun start() {
        stop()
        try {
            multicastLock = wifiManager.createMulticastLock("AirBridge::DiscoveryLock").apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {
        }

        job = scope.launch(Dispatchers.IO) {
            try {
                socket = DatagramSocket(null).apply {
                    reuseAddress = true
                    broadcast = true
                    bind(InetSocketAddress(DISCOVERY_PORT))
                    soTimeout = 2000
                }
            } catch (_: Exception) {
                return@launch
            }

            // Receiver loop
            launch(Dispatchers.IO) {
                val buf = ByteArray(4096)
                while (isActive && socket?.isClosed == false) {
                    try {
                        val packet = DatagramPacket(buf, buf.size)
                        socket?.receive(packet)
                        if (!isEnabled) continue
                        val json = String(packet.data, 0, packet.length, Charsets.UTF_8)
                        val senderIp = packet.address?.hostAddress ?: continue
                        processBeacon(json, senderIp)
                    } catch (_: Exception) {
                    }
                }
            }

            // Broadcast + prune loop
            while (isActive && socket?.isClosed == false) {
                if (isEnabled) {
                    try {
                        val obj = beaconProvider().apply {
                            put("app", "AirBridge")
                            put("id", selfId)
                        }
                        val bytes = obj.toString().toByteArray(Charsets.UTF_8)
                        for (addr in getBroadcastAddresses()) {
                            try {
                                socket?.send(DatagramPacket(bytes, bytes.size, addr, DISCOVERY_PORT))
                            } catch (_: Exception) {
                            }
                        }
                    } catch (_: Exception) {
                    }
                }
                if (pruneStale()) {
                    emitDevices()
                }
                delay(2000)
            }
        }
    }

    fun stop() {
        job?.cancel()
        job = null
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        try {
            if (multicastLock?.isHeld == true) multicastLock?.release()
        } catch (_: Exception) {
        } finally {
            multicastLock = null
        }
    }

    private fun normalizeIp(ip: String): String {
        val trimmed = ip.trim()
        return if (trimmed.startsWith("::ffff:", ignoreCase = true)) trimmed.substring(7) else trimmed
    }

    fun registerPeerActivity(ip: String, name: String, platform: String, port: Int, band: String, status: String) {
        val key = normalizeIp(ip)
        if (key.isBlank() || key == "127.0.0.1" || key == "::1") return
        if (!isAllowedSender(key)) return
        if (port !in 1..65535) return
        if (!devices.containsKey(key) && devices.size >= MAX_TRACKED_DEVICES) return
        val now = System.currentTimeMillis()
        val prev = devices[key]
        devices[key] = ActiveDevice(
            id = prev?.id ?: key,
            name = sanitizeLabel(name, 80).ifBlank { prev?.name ?: key },
            platform = sanitizeLabel(platform, 32).ifBlank { prev?.platform ?: "PC" },
            ip = key,
            port = if (port > 0) port else (prev?.port ?: 57890),
            band = sanitizeLabel(band, 24).ifBlank { prev?.band ?: "Wi-Fi" },
            status = status,
            lastSeenMs = now,
            requirePin = prev?.requirePin ?: false
        )
        emitDevices()
    }

    private fun processBeacon(raw: String, senderIp: String) {
        try {
            val obj = JSONObject(raw)
            if (!obj.optString("app").equals("AirBridge", ignoreCase = true)) return
            val id = obj.optString("id")
            if (id == selfId) return

            val key = normalizeIp(senderIp)
            if (key.isBlank() || key == "127.0.0.1" || key == "::1") return
            // Discovery is LAN-only; ignore beacons relayed from outside the local network.
            if (!isAllowedSender(key)) return

            val port = obj.optInt("port", 0)
            if (port !in 1..65535) return

            val now = System.currentTimeMillis()
            val last = lastBeaconMs[key]
            if (last != null && now - last < MIN_BEACON_INTERVAL_MS) return
            lastBeaconMs[key] = now

            if (!devices.containsKey(key) && devices.size >= MAX_TRACKED_DEVICES) return

            val busy = obj.optBoolean("busy", false)
            val prev = devices[key]
            val reqPin = obj.optBoolean("requirePin", false)
            devices[key] = ActiveDevice(
                id = sanitizeLabel(id, 64).ifBlank { prev?.id ?: key },
                name = sanitizeLabel(obj.optString("device"), 80).ifBlank { prev?.name ?: key },
                platform = sanitizeLabel(obj.optString("platform"), 32).ifBlank { prev?.platform ?: "Windows" },
                ip = key,
                port = port,
                band = sanitizeLabel(obj.optString("band"), 24).ifBlank { "Wi-Fi" },
                status = if (busy) "Transferring" else if (prev?.status == "Paired") "Paired" else "Online",
                lastSeenMs = now,
                requirePin = reqPin
            )
            emitDevices()
        } catch (_: Exception) {
        }
    }

    private fun sanitizeLabel(value: String?, maxLength: Int): String {
        if (value.isNullOrBlank()) return ""
        return value.filter { !it.isISOControl() }.take(maxLength).trim()
    }

    /** Loopback, RFC1918, link-local, shared address space and IPv6 ULA/link-local only. */
    private fun isAllowedSender(ip: String): Boolean {
        val addr = try { InetAddress.getByName(ip) } catch (_: Exception) { return false }
        if (addr.isLoopbackAddress || addr.isSiteLocalAddress || addr.isLinkLocalAddress) return true
        val bytes = addr.address
        if (bytes.size == 4) {
            val b0 = bytes[0].toInt() and 0xff
            val b1 = bytes[1].toInt() and 0xff
            return b0 == 100 && b1 in 64..127
        }
        if (bytes.size == 16) {
            return (bytes[0].toInt() and 0xfe) == 0xfc
        }
        return false
    }

    private fun pruneStale(): Boolean {
        val cutoff = System.currentTimeMillis() - STALE_MS
        var removed = false
        val iter = devices.entries.iterator()
        while (iter.hasNext()) {
            if (iter.next().value.lastSeenMs < cutoff) {
                iter.remove()
                removed = true
            }
        }
        return removed
    }

    private fun emitDevices() {
        val sorted = devices.values.sortedByDescending { it.lastSeenMs }
        onDevicesChanged(sorted)
    }

    private fun getBroadcastAddresses(): List<InetAddress> {
        val list = mutableListOf<InetAddress>()
        try {
            list += InetAddress.getByName("255.255.255.255")
            val ifs = NetworkInterface.getNetworkInterfaces() ?: return list
            for (ni in ifs) {
                if (!ni.isUp || ni.isLoopback) continue
                for (ia in ni.interfaceAddresses) {
                    if (ia.address is Inet4Address && ia.broadcast != null) {
                        list += ia.broadcast
                    }
                }
            }
            devices.values.forEach { dev ->
                try {
                    list += InetAddress.getByName(dev.ip)
                } catch (_: Exception) {
                }
            }
        } catch (_: Exception) {
        }
        return list.distinct()
    }
}
