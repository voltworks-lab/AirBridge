package com.airbridge.android.network

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.os.PowerManager
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.provider.DocumentsContract
import android.system.Os
import com.airbridge.android.model.SharedFileEntry
import com.airbridge.android.model.TransferProgress
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.URLDecoder
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

class HttpTransferServer(
    private val context: Context,
    private val scope: CoroutineScope,
    private val onProgress: (TransferProgress) -> Unit,
    private val onLog: (String) -> Unit
) {
    companion object {
        private const val IO_BUFFER_SIZE = 1024 * 1024 // 1 MB I/O buffer
        private const val SOCKET_BUFFER_SIZE = 4 * 1024 * 1024 // 4 MB TCP window
        private const val MAX_PIN_FAILURES = 5
        private const val CHUNK_SESSION_IDLE_TIMEOUT_MS = 30 * 60 * 1000L
        private const val MAX_CONCURRENT_CHUNK_SESSIONS = 8
        private const val MAX_CHUNKED_UPLOAD_BYTES = 32L * 1024 * 1024 * 1024 // 32 GB per file
        private const val MAX_SINGLE_TRANSFER_BYTES = 64L * 1024 * 1024 * 1024 // 64 GB per single request
        private const val MAX_IN_FLIGHT_CHUNKED_BYTES = 64L * 1024 * 1024 * 1024 // 64 GB across sessions
        private const val MAX_CONCURRENT_CLIENTS = 32
        private const val SOCKET_READ_TIMEOUT_MS = 60_000
        fun generatePin(): String = (100000 + SecureRandom().nextInt(900000)).toString()
    }

    private class ChunkedSession(
        val id: String,
        val fileName: String,
        val totalSize: Long,
        val pfd: ParcelFileDescriptor?,
        val fileChannel: FileChannel,
        val mediaUri: Uri?,
        val legacyFile: File?,
        val treeDocUri: Uri? = null,
        val receivedBytes: AtomicLong = AtomicLong(0),
        val startNs: Long = System.nanoTime(),
        @Volatile var lastReportNs: Long = 0L,
        val speedMeter: SpeedMeter = SpeedMeter()
    ) {
        @Volatile
        var lastActivityMs: Long = System.currentTimeMillis()

        private val rangeLock = Any()
        // Sorted, merged [start, end) intervals that have actually been written.
        private val completedRanges = ArrayList<LongArray>()

        // Incremental SHA-256 over contiguous, already-written bytes. This removes the
        // full read-back pass that used to run at finish time.
        private val digest = MessageDigest.getInstance("SHA-256")
        private val hashBuf = ByteArray(1024 * 1024)
        private var hashedUpTo = 0L
        private var hashValid = true
        private val hashPump = java.util.concurrent.atomic.AtomicBoolean(false)

        @Volatile
        private var hashFinal = false

        fun touch() {
            lastActivityMs = System.currentTimeMillis()
        }

        /** Reads assembled bytes at [pos]; works for write-only MediaStore channels too. */
        private fun readAt(buf: ByteArray, len: Int, pos: Long): Int =
            if (pfd != null) Os.pread(pfd.fileDescriptor, buf, 0, len, pos)
            else fileChannel.read(ByteBuffer.wrap(buf, 0, len), pos)

        fun markRange(start: Long, length: Long) {
            if (length <= 0) return
            val end = start + length
            synchronized(rangeLock) {
                var i = 0
                while (i < completedRanges.size && completedRanges[i][0] < start) i++
                completedRanges.add(i, longArrayOf(start, end))

                var j = maxOf(0, i - 1)
                while (j + 1 < completedRanges.size) {
                    if (completedRanges[j][1] >= completedRanges[j + 1][0]) {
                        completedRanges[j][1] = maxOf(completedRanges[j][1], completedRanges[j + 1][1])
                        completedRanges.removeAt(j + 1)
                    } else {
                        j++
                    }
                }
            }
            // Hash outside the lock so writers never wait on a disk read.
            pumpHash()
        }

        /** Single hasher: walks contiguous ranges in order, off the lock. */
        private fun pumpHash() {
            if (hashFinal) return
            if (!hashPump.compareAndSet(false, true)) return
            try {
                while (true) {
                    val from: Long
                    val to: Long
                    synchronized(rangeLock) {
                        if (!hashValid) return
                        from = hashedUpTo
                        val range = completedRanges.firstOrNull { it[0] <= from && it[1] > from }
                            ?: return
                        to = minOf(range[1], totalSize)
                    }
                    if (!hashRange(from, to)) return
                    synchronized(rangeLock) { hashedUpTo = to }
                }
            } finally {
                hashPump.set(false)
            }
        }

        private fun hashRange(from: Long, to: Long): Boolean {
            val buf = hashBuf
            var pos = from
            while (pos < to) {
                val toRead = minOf(buf.size.toLong(), to - pos).toInt()
                val read = try {
                    readAt(buf, toRead, pos)
                } catch (_: Exception) {
                    hashValid = false
                    return false
                }
                if (read <= 0) {
                    hashValid = false
                    return false
                }
                digest.update(buf, 0, read)
                pos += read
            }
            return true
        }

        /** Final digest after the last chunk; covers out-of-order leftovers if any. */
        fun finalSha(): String? {
            hashFinal = true
            while (hashPump.get()) Thread.sleep(1)
            synchronized(rangeLock) {
                if (!hashValid) return null
                if (hashedUpTo < totalSize && !hashRange(hashedUpTo, totalSize)) return null
                hashedUpTo = totalSize
                return digest.digest().joinToString("") { "%02x".format(it) }
            }
        }

        /** True only when the written ranges fully cover [0, totalSize). */
        fun isComplete(): Boolean = synchronized(rangeLock) {
            totalSize == 0L ||
                (completedRanges.size == 1 &&
                    completedRanges[0][0] == 0L &&
                    completedRanges[0][1] >= totalSize)
        }

        /** Snapshot of written intervals, for resuming an interrupted upload. */
        fun completedRangesSnapshot(): List<LongArray> = synchronized(rangeLock) {
            completedRanges.map { it.clone() }
        }
    }

    private class PinAttemptState {
        var failures: Int = 0
        var lockedUntilMs: Long = 0L
    }

    private var serverSocket: ServerSocket? = null
    private var acceptJob: Job? = null
    private val sharedFiles = ConcurrentHashMap<String, SharedFileEntry>()
    private val chunkSessions = ConcurrentHashMap<String, ChunkedSession>()
    private val trustedIps = ConcurrentHashMap.newKeySet<String>()
    private val pinAttempts = ConcurrentHashMap<String, PinAttemptState>()
    private val pinAttemptLock = Any()
    private val trustedPeers = TrustedPeersStore(context)
    private val activeTransfers = AtomicInteger(0)
    private val activeClientConnections = AtomicInteger(0)
    private val activeClientSockets: MutableSet<Socket> = ConcurrentHashMap.newKeySet()
    private val chunkReadBuffer = ThreadLocal.withInitial { ByteArray(IO_BUFFER_SIZE) }
    private val lockGuard = Any()
    private var serverWakeLock: PowerManager.WakeLock? = null
    private var serverWifiLock: WifiManager.WifiLock? = null

    var pin: String = generatePin()
        private set

    var port: Int = 57890
        private set

    val isRunning: Boolean
        get() = serverSocket?.isClosed == false

    @Volatile
    var deviceName: String = Build.MODEL ?: "Android"

    @Volatile
    var requirePin: Boolean = true
        set(value) {
            if (field == value) return
            field = value
            // Changing the auth mode must not leave previously paired IPs with a permanent bypass.
            trustedIps.clear()
        }

    var onPeerActivity: ((ip: String, name: String, platform: String, status: String) -> Unit)? = null

    /** Called when a trusted PC asks us to forget it, so the app can drop its saved peer. */
    var onTrustForgotten: ((ip: String) -> Unit)? = null

    /** This phone's own token, offered to PCs that authenticated, so they can trust us back. */
    var trustOfferProvider: (() -> String?)? = null

    /**
     * Stores a PC token offered over an authenticated connection, so that PC can
     * reconnect to this phone without the rotating PIN.
     */
    fun trustPeerToken(token: String, name: String) {
        if (token.length >= TrustedPeersStore.MIN_TOKEN_LENGTH) {
            trustedPeers.trust(token, name)
        }
    }

    /** Drops a forgotten PC from this phone's IP trust, lockout state and token store. */
    fun forgetPeer(host: String, name: String) {
        if (host.isNotBlank()) {
            trustedIps.remove(host)
            synchronized(pinAttemptLock) { pinAttempts.remove(host) }
        }
        trustedPeers.revokeByName(name)
    }    fun start(listenPort: Int = 57890, customPin: String? = null) {
        stop()
        pin = customPin?.takeIf { it.isNotBlank() } ?: generatePin()
        serverSocket = ServerSocket().apply {
            reuseAddress = true
            receiveBufferSize = SOCKET_BUFFER_SIZE
            bind(InetSocketAddress(listenPort), 64)
        }
        port = serverSocket!!.localPort
        onLog("Android server listening on port $port (PIN: $pin)")

        acceptJob = scope.launch(Dispatchers.IO) {
            while (isActive && serverSocket?.isClosed == false) {
                try {
                    val client = serverSocket!!.accept()
                    activeClientSockets.add(client)
                    if (activeClientConnections.incrementAndGet() > MAX_CONCURRENT_CLIENTS) {
                        activeClientConnections.decrementAndGet()
                        activeClientSockets.remove(client)
                        onLog("Rejected client: too many concurrent connections")
                        try { client.close() } catch (_: Exception) {}
                        continue
                    }
                    client.tcpNoDelay = true
                    client.receiveBufferSize = SOCKET_BUFFER_SIZE
                    client.sendBufferSize = SOCKET_BUFFER_SIZE
                    client.soTimeout = SOCKET_READ_TIMEOUT_MS
                    launch(Dispatchers.IO) {
                        try {
                            handleClient(client)
                        } catch (e: CancellationException) {
                            throw e
                        } catch (e: java.net.SocketTimeoutException) {
                            // Idle or stalled peer: close quietly.
                        } catch (e: Exception) {
                            // A malformed or aborted request must never take down the server/app.
                            onLog("Client session error: ${e.message}")
                            try {
                                client.close()
                            } catch (_: Exception) {
                            }
                        } finally {
                            activeClientSockets.remove(client)
                            activeClientConnections.decrementAndGet()
                        }
                    }
                } catch (e: Exception) {
                    if (isActive) onLog("Server accept error: ${e.message}")
                }
            }
        }
    }

    fun stop() {
        acceptJob?.cancel()
        acceptJob = null
        try {
            serverSocket?.close()
        } catch (_: Exception) {
        }
        serverSocket = null
        chunkSessions.values.forEach { discardSession(it) }
        chunkSessions.clear()
        trustedIps.clear()
        synchronized(pinAttemptLock) { pinAttempts.clear() }
        activeTransfers.set(0)
        releaseTransferLocks()
    }

    /** Aborts in-flight transfers: closes sockets and discards partial uploads. */
    fun cancelActiveTransfers() {
        // Discard first so the partial files are deleted, then unblock the readers.
        chunkSessions.keys.toList().forEach { id ->
            chunkSessions.remove(id)?.let { discardSession(it) }
        }
        activeClientSockets.forEach {
            try {
                it.close()
            } catch (_: Exception) {
            }
        }
        activeClientSockets.clear()
    }

    /** Write target in the configured receive folder (used by parallel downloads). */
    class ReceiveTarget(
        val channel: FileChannel,
        private val onFinish: () -> Unit,
        private val onAbort: () -> Unit
    ) {
        fun finish() = onFinish()
        fun abort() = onAbort()
    }

    fun hasCustomReceiveFolder(): Boolean = receiveTreeUri() != null

    /** Opens a write target that honours the user-picked save folder. */
    fun openReceiveTarget(fileName: String, totalSize: Long): ReceiveTarget {
        val session = createWritableChannelSession(
            java.util.UUID.randomUUID().toString().replace("-", "").take(12),
            fileName,
            totalSize
        )
        return ReceiveTarget(
            channel = session.fileChannel,
            onFinish = { closeSession(session, commitMediaStore = true) },
            onAbort = { discardSession(session) }
        )
    }

    fun addSharedUri(uri: Uri): SharedFileEntry {
        val (name, size) = queryDisplayNameAndSize(uri)
        val id = java.util.UUID.randomUUID().toString().replace("-", "").take(12)
        val entry = SharedFileEntry(id = id, name = name, size = size, sha256 = "", uri = uri)
        sharedFiles[id] = entry
        // Hash off the UI thread; the transfer APIs include the digest once it is ready.
        if (size in 0..(64L * 1024 * 1024)) {
            scope.launch(Dispatchers.IO) {
                val sha = try { computeUriSha256(uri) } catch (_: Exception) { "" }
                if (sha.isNotEmpty()) {
                    val current = sharedFiles[id]
                    if (current != null) sharedFiles[id] = current.copy(sha256 = sha)
                }
            }
        }
        return entry
    }

    fun clearSharedFiles() = sharedFiles.clear()

    private fun acquireTransferLock() {
        // Treat a recovered (<=0) counter as "first transfer" so a stale reset cannot
        // prevent locks from being acquired for the next transfer.
        if (activeTransfers.incrementAndGet() <= 1) {
            synchronized(lockGuard) {
                try {
                    if (serverWakeLock == null) {
                        val pm = context.applicationContext.getSystemService(Context.POWER_SERVICE) as PowerManager
                        serverWakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "AirBridge::ServerWake").apply {
                            setReferenceCounted(false)
                            acquire() // released when the last transfer finishes
                        }
                    }
                    if (serverWifiLock == null) {
                        val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
                        val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                            WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                        } else {
                            @Suppress("DEPRECATION")
                            WifiManager.WIFI_MODE_FULL_HIGH_PERF
                        }
                        @Suppress("DEPRECATION")
                        serverWifiLock = wm.createWifiLock(mode, "AirBridge::ServerWifi").apply {
                            setReferenceCounted(false)
                            acquire()
                        }
                    }
                } catch (_: Exception) {
                }
            }
        }
    }

    private fun releaseTransferLock() {
        val remaining = activeTransfers.decrementAndGet()
        if (remaining <= 0) {
            // Normalize the counter, but only release after all overlapping transfers finished.
            activeTransfers.set(0)
            releaseTransferLocks()
        }
    }

    private fun releaseTransferLocks() {
        synchronized(lockGuard) {
            try {
                if (serverWakeLock?.isHeld == true) serverWakeLock?.release()
            } catch (_: Exception) {
            } finally {
                serverWakeLock = null
            }
            try {
                if (serverWifiLock?.isHeld == true) serverWifiLock?.release()
            } catch (_: Exception) {
            } finally {
                serverWifiLock = null
            }
        }
    }

    private fun handleClient(socket: Socket) {
        socket.use { sock ->
            val input = sock.getInputStream()
            val output = sock.getOutputStream()
            val rawRemoteIp = (sock.remoteSocketAddress as? java.net.InetSocketAddress)?.address?.hostAddress.orEmpty()
            val remoteIp = if (rawRemoteIp.startsWith("::ffff:", ignoreCase = true)) rawRemoteIp.substring(7) else rawRemoteIp

            if (!isAllowedRemoteAddress(sock.inetAddress)) {
                // AirBridge is LAN-only by design; refuse non-private peers (e.g. port forwarding).
                onLog("Rejected non-LAN client $rawRemoteIp")
                return
            }
            var pending = ByteArray(0)

            while (true) {
                val (headerText, leftover) = readHttpHeader(input, pending)
                if (headerText.isEmpty()) return
                pending = ByteArray(0)

                val lines = headerText.split("\r\n").filter { it.isNotEmpty() }
                if (lines.isEmpty()) return

                val reqParts = lines[0].split(" ")
                if (reqParts.size < 2) return
                val method = reqParts[0].uppercase()
                val rawTarget = reqParts[1]
                val (path, query) = parseTarget(rawTarget)

                val headers = mutableMapOf<String, String>()
                for (i in 1 until lines.size) {
                    val colon = lines[i].indexOf(':')
                    if (colon > 0) {
                        headers[lines[i].substring(0, colon).trim().lowercase()] =
                            lines[i].substring(colon + 1).trim()
                    }
                }

                // DNS-rebinding guard: only accept this machine's localhost/LAN address.
                val hostHdr = headers["host"]
                if (hostHdr != null && !isAllowedHostHeader(hostHdr, port)) {
                    writeJson(output, 403, "Forbidden", JSONObject().put("error", "Unexpected Host header"), keepAlive = false)
                    return
                }
                val originHdr = headers["origin"]
                if (originHdr != null && !isAllowedOriginHeader(originHdr, port)) {
                    writeJson(output, 403, "Forbidden", JSONObject().put("error", "Cross-origin request rejected"), keepAlive = false)
                    return
                }

                val closeAfter = headers["connection"]?.equals("close", ignoreCase = true) == true
                val suppliedPin = headers["x-airbridge-pin"] ?: query["pin"] ?: ""
                val pinOk = suppliedPin == pin
                val isTrusted = remoteIp.isNotEmpty() && trustedIps.contains(remoteIp)
                val suppliedTrust = headers["x-airbridge-trust"].orEmpty()
                val trustOk = trustedPeers.isTrusted(suppliedTrust)

                // A peer that proved its identity once can reconnect with its token
                // instead of the PIN (which rotates on every server restart).
                if (requirePin && !isTrusted && !trustOk) {
                    // The lockout is authoritative: while it is active, the PIN is not evaluated at all.
                    val retryAfter = pinLockoutSeconds(remoteIp)
                    if (retryAfter > 0) {
                        writeJson(
                            output,
                            429,
                            "Too Many Requests",
                            JSONObject()
                                .put("error", "Too many invalid PIN attempts")
                                .put("retryAfter", retryAfter),
                            keepAlive = false
                        )
                        return
                    }

                    if (!pinOk) {
                        // Only an actual PIN guess counts toward the lockout. Trust-only
                        // probes (empty PIN) must never lock a PC out.
                        if (suppliedPin.isNotEmpty()) recordPinFailure(remoteIp)
                        writeJson(output, 401, "Unauthorized", JSONObject().put("error", "Invalid PIN"), keepAlive = !closeAfter)
                        if (closeAfter) return
                        continue
                    }

                    if (remoteIp.isNotEmpty()) {
                        trustedIps.add(remoteIp)
                    }
                    clearPinFailures(remoteIp)
                } else if (pinOk || trustOk) {
                    clearPinFailures(remoteIp)
                }

                // The client offers its token with the first PIN-authenticated request;
                // remember it so future connections skip the PIN.
                if (pinOk && suppliedTrust.length >= TrustedPeersStore.MIN_TOKEN_LENGTH) {
                    trustedPeers.trust(suppliedTrust, headers["x-device-name"].orEmpty())
                }
                val forgetTrust = headers["x-airbridge-forget-trust"].orEmpty()
                if (forgetTrust.isNotEmpty() && (pinOk || trustOk || isTrusted)) {
                    trustedPeers.revoke(forgetTrust)
                    onTrustForgotten?.invoke(remoteIp)
                }

                onPeerActivity?.invoke(
                    remoteIp,
                    headers["x-device-name"].orEmpty(),
                    headers["x-device-platform"] ?: "PC",
                    if (path.contains("upload") || path.contains("files/")) "Active" else "Paired"
                )

                when {
                    method == "GET" && path == "/api/info" -> {
                        pending = leftover
                        val info = JSONObject()
                            .put("device", deviceName)
                            .put("platform", "Android")
                            .put("version", 1)
                            .put("band", SignalMonitor(context).readCurrentSignal().band)
                            .put("signalQuality", 100)
                        // The PC proved it can reach us; offer our token so it can trust us
                        // back and let us connect to it without its PIN.
                        val offer = trustOfferProvider?.invoke().orEmpty()
                        val offerHeader = if (offer.isNotBlank()) "X-AirBridge-Trust-Offer: $offer\r\n" else ""
                        writeJson(output, 200, "OK", info, keepAlive = !closeAfter, extraHeaders = offerHeader)
                    }

                    method == "POST" && path == "/api/pair" -> {
                        pending = leftover
                        writeJson(output, 200, "OK", JSONObject().put("paired", true).put("device", deviceName), keepAlive = !closeAfter)
                    }

                    method == "GET" && path == "/api/files" -> {
                        pending = leftover
                        val arr = JSONArray()
                        sharedFiles.values.forEach { f ->
                            arr.put(
                                JSONObject()
                                    .put("id", f.id)
                                    .put("name", f.name)
                                    .put("size", f.size)
                                    .put("sha256", f.sha256)
                            )
                        }
                        writeJsonArray(output, arr, keepAlive = !closeAfter)
                    }

                    method == "GET" && path.startsWith("/api/files/") -> {
                        val id = decodeUrlComponent(path.removePrefix("/api/files/"))
                        if (id == null) {
                            writeJson(output, 400, "Bad Request", JSONObject().put("error", "Malformed file id"), keepAlive = false)
                            return
                        }
                        acquireTransferLock()
                        try {
                            handleDownload(output, id, headers)
                        } finally {
                            releaseTransferLock()
                        }
                        return
                    }

                    method == "POST" && path == "/api/upload" -> {
                        acquireTransferLock()
                        try {
                            pending = handleUpload(input, output, headers, leftover, keepAlive = !closeAfter)
                        } finally {
                            releaseTransferLock()
                        }
                    }

                    method == "POST" && path == "/api/upload-init" -> {
                        pending = leftover
                        handleUploadInit(output, headers, keepAlive = !closeAfter)
                    }

                    method == "POST" && path == "/api/upload-chunk" -> {
                        acquireTransferLock()
                        try {
                            pending = handleUploadChunk(input, output, headers, leftover, keepAlive = !closeAfter)
                        } finally {
                            releaseTransferLock()
                        }
                    }

                    method == "POST" && path == "/api/upload-finish" -> {
                        pending = leftover
                        handleUploadFinish(output, headers, keepAlive = !closeAfter)
                    }

                    method == "GET" && path == "/api/upload-status" -> {
                        pending = leftover
                        handleUploadStatus(output, headers, keepAlive = !closeAfter)
                    }

                    else -> {
                        pending = leftover
                        writeJson(output, 404, "Not Found", JSONObject().put("error", "Not found"), keepAlive = !closeAfter)
                    }
                }

                if (closeAfter) return
            }
        }
    }

    private fun handleDownload(output: OutputStream, id: String, headers: Map<String, String>) {
        val entry = sharedFiles[id]
        val uri = entry?.uri
        if (entry == null || uri == null) {
            writeJson(output, 404, "Not Found", JSONObject().put("error", "File not found"))
            return
        }

        val total = entry.size
        var start = 0L
        var end = if (total > 0) total - 1 else 0L
        var isRange = false
        var rangeUnsatisfiable = false

        val rangeVal = headers["range"]
        if (total > 0 && rangeVal != null && rangeVal.startsWith("bytes=", ignoreCase = true)) {
            val parts = rangeVal.substring(6).split("-")
            val first = parts.getOrNull(0)?.trim().orEmpty()
            val second = parts.getOrNull(1)?.trim()
            if (parts.size >= 2 && first.isEmpty()) {
                // Suffix range: bytes=-N → the last N bytes.
                val suffixLen = second?.toLongOrNull() ?: -1L
                if (suffixLen > 0) {
                    start = maxOf(0L, total - suffixLen)
                    end = total - 1
                    isRange = true
                } else {
                    rangeUnsatisfiable = true
                }
            } else {
                val parsedStart = first.toLongOrNull()
                if (parsedStart != null && parsedStart in 0 until total) {
                    start = parsedStart
                    isRange = true
                    val parsedEnd = second?.toLongOrNull()
                    if (parsedEnd != null) {
                        if (parsedEnd < parsedStart) rangeUnsatisfiable = true
                        else end = minOf(parsedEnd, total - 1)
                    }
                } else {
                    rangeUnsatisfiable = true
                }
            }
        }

        if (rangeUnsatisfiable) {
            val badRange = "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */$total\r\nContent-Length: 0\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"
            output.write(badRange.toByteArray(Charsets.US_ASCII))
            output.flush()
            return
        }

        val lengthToSend = if (total <= 0) 0L else (end - start + 1)
        val statusLine = if (isRange) "HTTP/1.1 206 Partial Content" else "HTTP/1.1 200 OK"
        val header = buildString {
            append("$statusLine\r\n")
            append("Content-Type: application/octet-stream\r\n")
            append("Accept-Ranges: bytes\r\n")
            append("Cache-Control: no-store\r\n")
            append("Content-Length: $lengthToSend\r\n")
            val encodedName = java.net.URLEncoder.encode(entry.name, "UTF-8").replace("+", "%20")
            append("Content-Disposition: attachment; filename*=UTF-8''$encodedName\r\n")
            if (entry.sha256.isNotEmpty()) append("X-File-SHA256: ${entry.sha256}\r\n")
            if (isRange) append("Content-Range: bytes $start-$end/$total\r\n")
            append("Connection: close\r\n\r\n")
        }
        output.write(header.toByteArray(Charsets.US_ASCII))

        val buf = ByteArray(IO_BUFFER_SIZE)
        var sent = 0L
        val startNs = System.nanoTime()
        var lastReportNs = startNs
        val trackProgress = !isRange || start == 0L

        // Try direct FileChannel positional read via ParcelFileDescriptor first (fast zero-skip!)
        val pfd = try { context.contentResolver.openFileDescriptor(uri, "r") } catch (_: Exception) { null }
        if (pfd != null) {
            pfd.use { fd ->
                FileInputStream(fd.fileDescriptor).channel.use { ch ->
                    if (start > 0) ch.position(start)
                    val bb = ByteBuffer.wrap(buf)
                    while (sent < lengthToSend) {
                        bb.clear()
                        val limit = minOf(buf.size.toLong(), lengthToSend - sent).toInt()
                        bb.limit(limit)
                        val read = ch.read(bb)
                        if (read <= 0) break
                        output.write(buf, 0, read)
                        sent += read

                        if (trackProgress) {
                            val now = System.nanoTime()
                            if (now - lastReportNs > 200_000_000L) {
                                lastReportNs = now
                                val secs = (now - startNs) / 1e9
                                val mbps = if (secs > 0) (sent / 1_048_576.0) / secs else 0.0
                                onProgress(TransferProgress(entry.name, "SEND", start + sent, total, mbps))
                            }
                        }
                    }
                }
            }
        } else {
            context.contentResolver.openInputStream(uri)?.use { fileStream ->
                var toSkip = start
                while (toSkip > 0) {
                    val skipped = fileStream.skip(toSkip)
                    if (skipped <= 0) break
                    toSkip -= skipped
                }
                while (sent < lengthToSend) {
                    val toRead = minOf(buf.size.toLong(), lengthToSend - sent).toInt()
                    val read = fileStream.read(buf, 0, toRead)
                    if (read <= 0) break
                    output.write(buf, 0, read)
                    sent += read
                }
            }
        }

        output.flush()
        if (trackProgress) {
            val secs = (System.nanoTime() - startNs) / 1e9
            val mbps = if (secs > 0) (sent / 1_048_576.0) / secs else 0.0
            onProgress(TransferProgress(entry.name, "SEND", total, total, mbps, completed = true))
            onLog("Sent '${entry.name}' (${sent} bytes) at ${"%.1f".format(mbps)} MB/s")
        }
    }

    private fun handleUpload(input: InputStream, output: OutputStream, headers: Map<String, String>, leftover: ByteArray, keepAlive: Boolean = true): ByteArray {
        val contentLength = headers["content-length"]?.toLongOrNull() ?: -1L
        if (contentLength < 0) {
            writeJson(output, 411, "Length Required", JSONObject().put("error", "Missing Content-Length"), keepAlive = keepAlive)
            return ByteArray(0)
        }
        if (contentLength > MAX_SINGLE_TRANSFER_BYTES) {
            writeJson(output, 413, "Payload Too Large", JSONObject().put("error", "File exceeds maximum allowed size"), keepAlive = false)
            return ByteArray(0)
        }

        val rawName = headers["x-file-name"]?.let { decodeUrlComponent(it) } ?: "received_${System.currentTimeMillis()}.bin"
        val safeName = File(rawName).name.replace(Regex("[\\\\/:*?\"<>|]"), "_")
        val expectedSha = headers["x-file-sha256"]?.lowercase().orEmpty()
        val computeSha = expectedSha.isNotEmpty()

        val buf = ByteArray(IO_BUFFER_SIZE)
        val digest = if (computeSha) MessageDigest.getInstance("SHA-256") else null
        var received = 0L
        val startNs = System.nanoTime()
        var lastReportNs = startNs
        var nextPending = ByteArray(0)

        var actualSha = ""
        var shaMismatch = false
        try {
            saveToDownloadsAirBridge(safeName, writer = { rawDest ->
                val destOut = BufferedOutputStream(rawDest, IO_BUFFER_SIZE)
                if (leftover.isNotEmpty()) {
                    val initLen = minOf(leftover.size.toLong(), contentLength).toInt()
                    if (initLen > 0) {
                        destOut.write(leftover, 0, initLen)
                        digest?.update(leftover, 0, initLen)
                        received += initLen
                    }
                    if (leftover.size > initLen) {
                        nextPending = leftover.copyOfRange(initLen, leftover.size)
                    }
                }

                while (received < contentLength) {
                    val toRead = minOf(buf.size.toLong(), contentLength - received).toInt()
                    val read = input.read(buf, 0, toRead)
                    if (read <= 0) error("Stream ended unexpectedly")
                    destOut.write(buf, 0, read)
                    digest?.update(buf, 0, read)
                    received += read

                    val now = System.nanoTime()
                    if (now - lastReportNs > 200_000_000L) {
                        lastReportNs = now
                        val secs = (now - startNs) / 1e9
                        val mbps = if (secs > 0) (received / 1_048_576.0) / secs else 0.0
                        onProgress(TransferProgress(safeName, "RECV", received, contentLength, mbps))
                    }
                }
                destOut.flush()
            }, verify = {
                // Runs inside the save scope, before the MediaStore entry is published.
                actualSha = digest?.digest()?.joinToString("") { "%02x".format(it) }.orEmpty()
                if (computeSha && !actualSha.equals(expectedSha, ignoreCase = true)) {
                    shaMismatch = true
                    error("SHA-256 mismatch")
                }
            })
        } catch (e: Exception) {
            // A mismatch discards the partial file in saveToDownloadsAirBridge; report 422.
            if (shaMismatch) {
                writeJson(output, 422, "Unprocessable Entity", JSONObject().put("error", "SHA-256 mismatch"), keepAlive = keepAlive)
                onProgress(TransferProgress(safeName, "RECV", received, contentLength, 0.0, error = "SHA-256 mismatch"))
                return nextPending
            }
            throw e
        }

        val secs = (System.nanoTime() - startNs) / 1e9
        val mbps = if (secs > 0) (received / 1_048_576.0) / secs else 0.0
        onProgress(TransferProgress(safeName, "RECV", contentLength, contentLength, mbps, completed = true))
        onLog("Received '$safeName' ($received bytes) at ${"%.1f".format(mbps)} MB/s")
        writeJson(output, 200, "OK", JSONObject().put("savedAs", safeName).put("sha256", actualSha), keepAlive = keepAlive)
        return nextPending
    }

    private fun handleUploadInit(output: OutputStream, headers: Map<String, String>, keepAlive: Boolean = true) {
        pruneExpiredSessions()

        val totalSize = headers["x-total-size"]?.toLongOrNull() ?: -1L
        if (totalSize < 0) {
            writeJson(output, 400, "Bad Request", JSONObject().put("error", "Missing X-Total-Size"), keepAlive = keepAlive)
            return
        }
        if (totalSize > MAX_CHUNKED_UPLOAD_BYTES) {
            writeJson(output, 413, "Payload Too Large", JSONObject().put("error", "File exceeds maximum allowed size"), keepAlive = false)
            return
        }
        if (chunkSessions.size >= MAX_CONCURRENT_CHUNK_SESSIONS) {
            writeJson(output, 429, "Too Many Requests", JSONObject().put("error", "Too many concurrent uploads"), keepAlive = false)
            return
        }
        val inFlightBytes = chunkSessions.values.sumOf { it.totalSize }
        if (inFlightBytes + totalSize > MAX_IN_FLIGHT_CHUNKED_BYTES) {
            writeJson(output, 429, "Too Many Requests", JSONObject().put("error", "Too many bytes in flight"), keepAlive = false)
            return
        }

        val rawName = headers["x-file-name"]?.let { decodeUrlComponent(it) } ?: "received_${System.currentTimeMillis()}.bin"
        val safeName = File(rawName).name.replace(Regex("[\\\\/:*?\"<>|]"), "_")
        val transferId = java.util.UUID.randomUUID().toString().replace("-", "").take(12)

        val session = try {
            createWritableChannelSession(transferId, safeName, totalSize)
        } catch (e: Exception) {
            onLog("Failed to create upload session: ${e.message}")
            writeJson(output, 500, "Server Error", JSONObject().put("error", "Could not create upload session"), keepAlive = false)
            return
        }
        chunkSessions[transferId] = session
        writeJson(output, 200, "OK", JSONObject().put("transferId", transferId).put("savedAs", safeName), keepAlive = keepAlive)
    }

    /** Reports which byte ranges a resumable upload already received. */
    private fun handleUploadStatus(output: OutputStream, headers: Map<String, String>, keepAlive: Boolean = true) {
        pruneExpiredSessions()
        val transferId = headers["x-transfer-id"]
        val session = if (transferId != null) chunkSessions[transferId] else null
        if (session == null) {
            writeJson(output, 404, "Not Found", JSONObject().put("error", "Unknown session"), keepAlive = keepAlive)
            return
        }
        session.touch()
        val ranges = JSONArray()
        session.completedRangesSnapshot().forEach { ranges.put(JSONArray().put(it[0]).put(it[1])) }
        writeJson(
            output,
            200,
            "OK",
            JSONObject()
                .put("transferId", session.id)
                .put("totalSize", session.totalSize)
                .put("received", session.receivedBytes.get())
                .put("ranges", ranges),
            keepAlive = keepAlive
        )
    }

    private fun handleUploadChunk(input: InputStream, output: OutputStream, headers: Map<String, String>, leftover: ByteArray, keepAlive: Boolean = true): ByteArray {
        val transferId = headers["x-transfer-id"]
        val session = if (transferId != null) chunkSessions[transferId] else null
        if (session == null) {
            writeJson(output, 404, "Not Found", JSONObject().put("error", "Unknown session"), keepAlive = keepAlive)
            return ByteArray(0)
        }
        val chunkLen = headers["content-length"]?.toLongOrNull() ?: -1L
        val offset = headers["x-chunk-offset"]?.toLongOrNull() ?: -1L
        if (chunkLen < 0 || offset < 0) {
            writeJson(output, 400, "Bad Request", JSONObject().put("error", "Missing chunk headers"), keepAlive = keepAlive)
            return ByteArray(0)
        }

        if (chunkLen > 0 && (offset > session.totalSize || chunkLen > session.totalSize - offset)) {
            // Reject out-of-bounds writes instead of extending the file past its declared size.
            // Close the connection because the request body is left unread.
            chunkSessions.remove(transferId)
            discardSession(session)
            writeJson(
                output,
                416,
                "Range Not Satisfiable",
                JSONObject().put("error", "Chunk exceeds declared file size").put("totalSize", session.totalSize),
                keepAlive = false
            )
            return ByteArray(0)
        }

        session.touch()

        // One buffer per connection thread instead of a fresh 1 MB allocation per chunk.
        val buf = chunkReadBuffer.get()
        var chunkReceived = 0L
        var buffered = 0
        var nextPending = ByteArray(0)

        if (leftover.isNotEmpty()) {
            val initLen = minOf(leftover.size.toLong(), chunkLen).toInt()
            if (initLen > 0) {
                if (initLen <= IO_BUFFER_SIZE) {
                    System.arraycopy(leftover, 0, buf, 0, initLen)
                    buffered = initLen
                } else {
                    writeChannelFully(session.fileChannel, leftover, initLen, offset)
                    session.markRange(offset, initLen.toLong())
                    reportChunkProgress(session, initLen.toLong())
                }
                chunkReceived += initLen
            }
            if (leftover.size > initLen) {
                nextPending = leftover.copyOfRange(initLen, leftover.size)
            }
        }

        if (buffered > 0 && chunkReceived == chunkLen) {
            writeChannelFully(session.fileChannel, buf, buffered, offset)
            session.markRange(offset, buffered.toLong())
            reportChunkProgress(session, buffered.toLong())
            buffered = 0
        }

        while (chunkReceived < chunkLen) {
            val toRead = minOf((IO_BUFFER_SIZE - buffered).toLong(), chunkLen - chunkReceived).toInt()
            val read = input.read(buf, buffered, toRead)
            if (read <= 0) error("Client disconnected mid-chunk")
            buffered += read
            chunkReceived += read

            if (buffered == IO_BUFFER_SIZE || chunkReceived == chunkLen) {
                val writePos = offset + chunkReceived - buffered
                writeChannelFully(session.fileChannel, buf, buffered, writePos)
                session.markRange(writePos, buffered.toLong())
                reportChunkProgress(session, buffered.toLong())
                buffered = 0
            }
        }

        writeJson(output, 200, "OK", JSONObject().put("ok", true).put("bytes", chunkReceived), keepAlive = keepAlive)
        return nextPending
    }

    private fun handleUploadFinish(output: OutputStream, headers: Map<String, String>, keepAlive: Boolean = true) {
        val transferId = headers["x-transfer-id"]
        val session = if (transferId != null) chunkSessions.remove(transferId) else null
        if (session == null) {
            writeJson(output, 404, "Not Found", JSONObject().put("error", "Unknown session"), keepAlive = keepAlive)
            return
        }

        val received = session.receivedBytes.get()
        if (!session.isComplete()) {            // Do not report success (or keep a zero-filled/truncated file) unless every byte arrived.
            discardSession(session)
            onProgress(TransferProgress(session.fileName, "RECV", received, session.totalSize, 0.0, error = "Incomplete upload"))
            onLog("Rejected incomplete upload '${session.fileName}' ($received/${session.totalSize} bytes)")
            writeJson(
                output,
                422,
                "Unprocessable Entity",
                JSONObject()
                    .put("error", "Incomplete upload")
                    .put("receivedBytes", received)
                    .put("expectedBytes", session.totalSize),
                keepAlive = keepAlive
            )
            return
        }

        val expectedSha = headers["x-file-sha256"]?.lowercase().orEmpty()
        if (expectedSha.isNotEmpty()) {
            val actualSha = try {
                session.fileChannel.force(false)
                // The digest was computed while chunks arrived, so this is O(1) normally.
                session.finalSha()
            } catch (e: Exception) {
                onLog("Could not verify '${session.fileName}': ${e.message}")
                null
            }

            if (actualSha == null || !actualSha.equals(expectedSha, ignoreCase = true)) {
                discardSession(session)
                onProgress(TransferProgress(session.fileName, "RECV", received, session.totalSize, 0.0, error = "SHA-256 mismatch"))
                onLog("Rejected '${session.fileName}': SHA-256 mismatch")
                writeJson(output, 422, "Unprocessable Entity", JSONObject().put("error", "SHA-256 mismatch"), keepAlive = keepAlive)
                return
            }
        }

        closeSession(session, commitMediaStore = true)
        val secs = (System.nanoTime() - session.startNs) / 1e9
        val mbps = if (secs > 0) (session.totalSize / 1_048_576.0) / secs else 0.0
        onProgress(TransferProgress(session.fileName, "RECV", session.totalSize, session.totalSize, mbps, completed = true))
        onLog("Received '${session.fileName}' (${session.totalSize} bytes) at ${"%.1f".format(mbps)} MB/s (4-stream)")
        writeJson(output, 200, "OK", JSONObject().put("savedAs", session.fileName).put("bytes", session.totalSize), keepAlive = keepAlive)
    }

    private fun reportChunkProgress(session: ChunkedSession, delta: Long) {
        val totalRec = session.receivedBytes.addAndGet(delta)
        val mbps = session.speedMeter.add(delta)
        val now = System.nanoTime()
        if (now - session.lastReportNs > 200_000_000L) {
            session.lastReportNs = now
            onProgress(TransferProgress(session.fileName, "RECV", totalRec, session.totalSize, mbps))
        }
    }

    /** User-picked SAF folder for saved files, or null for the default Downloads/AirBridge. */
    private fun receiveTreeUri(): Uri? = SettingsRepository(context).load().receiveTreeUri
        .takeIf { it.isNotBlank() }
        ?.let { runCatching { Uri.parse(it) }.getOrNull() }

    /** Creates a uniquely named document inside the chosen tree and returns its URI. */
    private fun createTreeDocument(treeUri: Uri, fileName: String): Uri? {
        val resolver = context.contentResolver
        return try {
            val treeDocId = DocumentsContract.getTreeDocumentId(treeUri)
            val parentUri = DocumentsContract.buildDocumentUriUsingTree(treeUri, treeDocId)
            val childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, treeDocId)
            val existing = HashSet<String>()
            resolver.query(
                childrenUri,
                arrayOf(DocumentsContract.Document.COLUMN_DISPLAY_NAME),
                null, null, null
            )?.use { c ->
                while (c.moveToNext()) c.getString(0)?.let { existing.add(it) }
            }

            val safeName = File(fileName).name
                .replace(Regex("[\\\\/:*?\"<>|]"), "_")
                .ifBlank { "received_${System.currentTimeMillis()}.bin" }
            var candidate = safeName
            if (existing.contains(candidate)) {
                val dot = safeName.lastIndexOf('.')
                val base = if (dot > 0) safeName.substring(0, dot) else safeName
                val ext = if (dot > 0) safeName.substring(dot) else ""
                var n = 1
                while (existing.contains(candidate)) {
                    candidate = "$base ($n)$ext"
                    n++
                }
            }
            DocumentsContract.createDocument(resolver, parentUri, "application/octet-stream", candidate)
        } catch (e: Exception) {
            onLog("Could not create file in chosen folder: ${e.message}")
            null
        }
    }

    private fun createWritableChannelSession(transferId: String, fileName: String, totalSize: Long): ChunkedSession {
        // Honour the user-picked save folder first; fall back to Downloads/AirBridge.
        val tree = receiveTreeUri()
        if (tree != null) {
            val docUri = createTreeDocument(tree, fileName)
            if (docUri != null) {
                val pfd = context.contentResolver.openFileDescriptor(docUri, "rw")
                    ?: error("Failed to open RW descriptor for chosen folder")
                try {
                    if (totalSize > 0) Os.ftruncate(pfd.fileDescriptor, totalSize)
                } catch (_: Exception) {
                }
                val ch = FileOutputStream(pfd.fileDescriptor).channel
                return ChunkedSession(transferId, File(fileName).name, totalSize, pfd, ch, null, null, docUri)
            }
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, fileName)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/AirBridge")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = context.contentResolver
            val itemUri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: error("Failed to create MediaStore entry")
            val pfd = resolver.openFileDescriptor(itemUri, "rw")
                ?: error("Failed to open RW descriptor")
            try {
                if (totalSize > 0) Os.ftruncate(pfd.fileDescriptor, totalSize)
            } catch (_: Exception) {
            }
            val ch = FileOutputStream(pfd.fileDescriptor).channel
            return ChunkedSession(transferId, fileName, totalSize, pfd, ch, itemUri, null)
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "AirBridge")
            dir.mkdirs()
            val outFile = uniqueLegacyFile(dir, fileName)
            val raf = java.io.RandomAccessFile(outFile, "rw").apply { setLength(totalSize) }
            return ChunkedSession(transferId, fileName, totalSize, null, raf.channel, null, outFile)
        }
    }

    private fun discardSession(session: ChunkedSession) {
        closeSession(session, commitMediaStore = false)
        try {
            if (session.treeDocUri != null) {
                DocumentsContract.deleteDocument(context.contentResolver, session.treeDocUri)
            } else if (session.mediaUri != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                context.contentResolver.delete(session.mediaUri, null, null)
            } else {
                session.legacyFile?.delete()
            }
        } catch (e: Exception) {
            onLog("Failed to delete incomplete upload: ${e.message}")
        }
    }

    private fun pruneExpiredSessions() {
        if (chunkSessions.isEmpty()) return
        val cutoff = System.currentTimeMillis() - CHUNK_SESSION_IDLE_TIMEOUT_MS
        val expired = chunkSessions.entries.filter { it.value.lastActivityMs < cutoff }
        expired.forEach { entry ->
            if (chunkSessions.remove(entry.key, entry.value)) {
                discardSession(entry.value)
                onLog("Discarded idle upload session '${entry.value.fileName}'")
            }
        }
    }

    private fun closeSession(session: ChunkedSession, commitMediaStore: Boolean = false) {
        try {
            session.fileChannel.force(false)
            session.fileChannel.close()
        } catch (_: Exception) {
        }
        try {
            session.pfd?.close()
        } catch (_: Exception) {
        }
        if (commitMediaStore && session.mediaUri != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
            context.contentResolver.update(session.mediaUri, values, null, null)
        }
    }

    private fun writeChannelFully(channel: FileChannel, data: ByteArray, length: Int, startPos: Long) {
        val bb = ByteBuffer.wrap(data, 0, length)
        var pos = startPos
        while (bb.hasRemaining()) {
            val written = channel.write(bb, pos)
            pos += written
        }
    }

    fun saveToDownloadsAirBridge(
        fileName: String,
        writer: (OutputStream) -> Unit,
        verify: (() -> Unit)? = null
    ) {
        // Honour the user-picked save folder first; fall back to Downloads/AirBridge
        // only when the folder cannot even be opened (never after writing started,
        // because the source stream would already be consumed).
        val tree = receiveTreeUri()
        if (tree != null) {
            val docUri = createTreeDocument(tree, fileName)
            if (docUri != null) {
                val stream = try {
                    context.contentResolver.openOutputStream(docUri)
                } catch (_: Exception) {
                    null
                }
                if (stream == null) {
                    onLog("Could not open the chosen folder; using Downloads/AirBridge.")
                    try {
                        DocumentsContract.deleteDocument(context.contentResolver, docUri)
                    } catch (_: Exception) {
                    }
                } else {
                    try {
                        stream.use { out ->
                            writer(out)
                            out.flush()
                            verify?.invoke()
                        }
                    } catch (e: Exception) {
                        try {
                            DocumentsContract.deleteDocument(context.contentResolver, docUri)
                        } catch (_: Exception) {
                        }
                        throw e
                    }
                    return
                }
            }
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, fileName)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/AirBridge")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = context.contentResolver
            val itemUri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: error("Failed to create MediaStore download entry")
            try {
                resolver.openOutputStream(itemUri)?.use { stream ->
                    writer(stream)
                    stream.flush()
                    verify?.invoke()
                } ?: error("Failed to open MediaStore output stream")
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                resolver.update(itemUri, values, null, null)
            } catch (e: Exception) {
                // Never publish a partial or unverified file.
                try { resolver.delete(itemUri, null, null) } catch (_: Exception) {}
                throw e
            }
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "AirBridge")
            dir.mkdirs()
            val outFile = uniqueLegacyFile(dir, fileName)
            try {
                FileOutputStream(outFile).use { stream ->
                    writer(stream)
                    stream.flush()
                    verify?.invoke()
                }
            } catch (e: Exception) {
                try { outFile.delete() } catch (_: Exception) {}
                throw e
            }
        }
    }

    private fun uniqueLegacyFile(dir: File, fileName: String): File {
        var candidate = File(dir, fileName)
        if (!candidate.exists()) return candidate
        val dot = fileName.lastIndexOf('.')
        val base = if (dot > 0) fileName.substring(0, dot) else fileName
        val ext = if (dot > 0) fileName.substring(dot) else ""
        var i = 1
        while (candidate.exists()) {
            candidate = File(dir, "$base ($i)$ext")
            i++
        }
        return candidate
    }

    private fun queryDisplayNameAndSize(uri: Uri): Pair<String, Long> {
        var name = "file_${System.currentTimeMillis()}"
        var size = 0L
        context.contentResolver.query(uri, null, null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) {
                val nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE)
                if (nameIdx >= 0) name = cursor.getString(nameIdx) ?: name
                if (sizeIdx >= 0) size = cursor.getLong(sizeIdx)
            }
        }
        return name to size
    }

    private fun computeUriSha256(uri: Uri): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buf = ByteArray(IO_BUFFER_SIZE)
        context.contentResolver.openInputStream(uri)?.use { stream ->
            while (true) {
                val read = stream.read(buf)
                if (read <= 0) break
                digest.update(buf, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    private fun readHttpHeader(input: InputStream, pending: ByteArray = ByteArray(0)): Pair<String, ByteArray> {
        val buf = ByteArray(maxOf(16384, pending.size + 4096))
        var total = 0
        if (pending.isNotEmpty()) {
            System.arraycopy(pending, 0, buf, 0, pending.size)
            total = pending.size
            val end = findHeaderTerminator(buf, total)
            if (end >= 0) {
                val header = String(buf, 0, end, Charsets.US_ASCII)
                val bodyStart = end + 4
                val leftover = if (total > bodyStart) buf.copyOfRange(bodyStart, total) else ByteArray(0)
                return header to leftover
            }
        }
        while (total < buf.size) {
            val read = input.read(buf, total, buf.size - total)
            if (read <= 0) return "" to ByteArray(0)
            total += read
            val end = findHeaderTerminator(buf, total)
            if (end >= 0) {
                val header = String(buf, 0, end, Charsets.US_ASCII)
                val bodyStart = end + 4
                val leftover = if (total > bodyStart) buf.copyOfRange(bodyStart, total) else ByteArray(0)
                return header to leftover
            }
        }
        return "" to ByteArray(0)
    }

    private fun findHeaderTerminator(buf: ByteArray, len: Int): Int {
        for (i in 0..len - 4) {
            if (buf[i] == '\r'.code.toByte() && buf[i + 1] == '\n'.code.toByte() &&
                buf[i + 2] == '\r'.code.toByte() && buf[i + 3] == '\n'.code.toByte()
            ) {
                return i
            }
        }
        return -1
    }

    private fun parseTarget(raw: String): Pair<String, Map<String, String>> {
        val idx = raw.indexOf('?')
        val path = if (idx >= 0) raw.substring(0, idx) else raw
        val map = mutableMapOf<String, String>()
        if (idx >= 0 && idx + 1 < raw.length) {
            raw.substring(idx + 1).split("&").forEach { pair ->
                val eq = pair.indexOf('=')
                if (eq > 0) {
                    // Ignore malformed percent escapes instead of throwing (remote crash vector).
                    val key = decodeUrlComponent(pair.substring(0, eq)) ?: return@forEach
                    val value = decodeUrlComponent(pair.substring(eq + 1)) ?: return@forEach
                    map[key.lowercase()] = value
                }
            }
        }
        return path to map
    }

    /**
     * AirBridge is a LAN tool. Allow loopback, RFC1918, link-local, shared address space and
     * IPv6 ULA/link-local; reject everything else so an accidentally forwarded port is not
     * reachable from the internet.
     */
    private fun isAllowedRemoteAddress(address: InetAddress?): Boolean {
        if (address == null) return false
        if (address.isLoopbackAddress || address.isSiteLocalAddress || address.isLinkLocalAddress) return true

        val bytes = address.address
        if (bytes.size == 4) {
            val b0 = bytes[0].toInt() and 0xff
            val b1 = bytes[1].toInt() and 0xff
            // 100.64.0.0/10 shared address space (also used by some VPNs).
            return b0 == 100 && b1 in 64..127
        }
        if (bytes.size == 16) {
            // fc00::/7 unique-local.
            return (bytes[0].toInt() and 0xfe) == 0xfc
        }
        return false
    }

    /**
     * DNS-rebinding guard. Browsers send the URL hostname in Host/Origin; only accept
     * "localhost" or a literal loopback/LAN address so a public hostname resolving here
     * is not treated as same-origin.
     */
    private fun isAllowedHostHeader(hostValue: String, expectedPort: Int): Boolean {
        val host = hostValue.trim()
        if (host.isEmpty()) return false

        var portNum = 0
        val hostPart: String
        if (host.startsWith("[")) {
            val end = host.indexOf(']')
            if (end < 0) return false
            hostPart = host.substring(1, end)
            if (end + 1 < host.length) {
                if (host[end + 1] != ':') return false
                portNum = host.substring(end + 2).toIntOrNull() ?: return false
            }
        } else {
            val first = host.indexOf(':')
            val last = host.lastIndexOf(':')
            if (first > 0 && first == last) {
                portNum = host.substring(last + 1).toIntOrNull() ?: return false
                hostPart = host.substring(0, last)
            } else {
                hostPart = host
            }
        }

        if (portNum != 0 && expectedPort != 0 && portNum != expectedPort) return false
        return isAllowedHostLiteral(hostPart)
    }

    private fun isAllowedOriginHeader(originValue: String, expectedPort: Int): Boolean {
        val origin = originValue.trim()
        if (origin.equals("null", ignoreCase = true)) return false
        val uri = try { java.net.URI(origin) } catch (_: Exception) { return false }
        val scheme = uri.scheme?.lowercase() ?: return false
        if (scheme != "http" && scheme != "https") return false
        if (uri.port != -1 && expectedPort != 0 && uri.port != expectedPort) return false
        val host = uri.host ?: return false
        return isAllowedHostLiteral(host)
    }

    private fun isAllowedHostLiteral(hostPart: String): Boolean {
        if (hostPart.equals("localhost", ignoreCase = true)) return true
        val isIpLiteral = hostPart.contains(':') ||
            (hostPart.isNotEmpty() && hostPart.all { it.isDigit() || it == '.' })
        if (!isIpLiteral) return false
        val addr = try { InetAddress.getByName(hostPart) } catch (_: Exception) { return false }
        return isAllowedRemoteAddress(addr)
    }

    /** URLDecoder.decode throws IllegalArgumentException on malformed %-escapes. */
    private fun decodeUrlComponent(value: String): String? =
        try {
            URLDecoder.decode(value, "UTF-8")
        } catch (_: IllegalArgumentException) {
            null
        }

    private fun pinLockoutSeconds(remoteIp: String): Int {
        if (remoteIp.isEmpty()) return 0
        return synchronized(pinAttemptLock) {
            val state = pinAttempts[remoteIp]
            if (state == null) {
                0
            } else {
                val remainingMs = state.lockedUntilMs - System.currentTimeMillis()
                if (remainingMs > 0) ((remainingMs + 999) / 1000).toInt() else 0
            }
        }
    }

    private fun recordPinFailure(remoteIp: String) {
        if (remoteIp.isEmpty()) return
        synchronized(pinAttemptLock) {
            val state = pinAttempts.getOrPut(remoteIp) { PinAttemptState() }
            state.failures++
            if (state.failures >= MAX_PIN_FAILURES) {
                val exponent = (state.failures - MAX_PIN_FAILURES).coerceAtMost(4)
                val delaySeconds = (30 shl exponent).coerceAtMost(300)
                state.lockedUntilMs = System.currentTimeMillis() + delaySeconds * 1000L
            }

            // Bound the table if a large number of source addresses fail authentication.
            if (pinAttempts.size > 1024) {
                val cutoff = System.currentTimeMillis() - 10 * 60 * 1000L
                val stale = pinAttempts.entries.filter { it.value.lockedUntilMs < cutoff }
                stale.forEach { pinAttempts.remove(it.key) }
            }
        }
    }

    private fun clearPinFailures(remoteIp: String) {
        if (remoteIp.isEmpty()) return
        synchronized(pinAttemptLock) {
            pinAttempts.remove(remoteIp)
        }
    }

    private fun writeJson(output: OutputStream, code: Int, reason: String, obj: JSONObject, keepAlive: Boolean = true, extraHeaders: String = "") {
        val bytes = obj.toString().toByteArray(Charsets.UTF_8)
        val conn = if (keepAlive) "keep-alive" else "close"
        val header = "HTTP/1.1 $code $reason\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n${extraHeaders}Connection: $conn\r\n\r\n"
        output.write(header.toByteArray(Charsets.US_ASCII))
        output.write(bytes)
        output.flush()
    }

    private fun writeJsonArray(output: OutputStream, arr: JSONArray, keepAlive: Boolean = true) {
        val bytes = arr.toString().toByteArray(Charsets.UTF_8)
        val conn = if (keepAlive) "keep-alive" else "close"
        val header = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: $conn\r\n\r\n"
        output.write(header.toByteArray(Charsets.US_ASCII))
        output.write(bytes)
        output.flush()
    }
}
