package com.airbridge.android.network

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.system.Os
import com.airbridge.android.model.SharedFileEntry
import com.airbridge.android.model.TransferProgress
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedOutputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URL
import java.net.URLEncoder
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

class HttpTransferClient(
    private val context: Context,
    private val serverHelper: HttpTransferServer? = null,
    private val onProgress: (TransferProgress) -> Unit
) {
    companion object {
        private const val IO_BUFFER_SIZE = 2 * 1024 * 1024 // 2 MB I/O buffer (increased from 1 MB)
        private const val SOCKET_BUFFER_SIZE = 8 * 1024 * 1024 // 8 MB TCP window (increased from 4 MB)
        private const val MAX_TRANSFER_BYTES = 64L * 1024 * 1024 * 1024 // 64 GB per transfer
        private const val MAX_UPLOAD_HASH_BYTES = 64L * 1024 * 1024 // hash files up to 64 MB before upload
        private const val SOCKET_READ_TIMEOUT_MS = 60_000
        // A peer that stops reading hangs a blocking socket write forever; the watchdog
        // below closes the socket so the retry/resume path can run.
        private const val STALL_TIMEOUT_MS = 20_000L
        private const val CHUNK_SIZE = 12L * 1024 * 1024 // 12 MB parallel slice (increased from 8 MB)
        private const val MAX_CHUNK_RETRIES = 3
    }

    @Volatile
    var parallelStreams: Int = 4

    @Volatile
    var parallelThresholdBytes: Long = 8L * 1024 * 1024

    /**
     * Long-lived token that lets this client reconnect to a peer after restarts
     * without the rotating PIN. Offered on every request when set.
     */
    @Volatile
    var trustToken: String? = null

    /** Token the peer offered after authenticating us, so it can connect back without our PIN. */
    var trustOffer: String? = null

    @Volatile
    private var cancelled = false

    private val activeSockets: MutableSet<Socket> =
        java.util.Collections.synchronizedSet(java.util.HashSet())

    /** Closes every open socket so a blocked read/write aborts immediately. */
    fun cancelActiveTransfers() {
        cancelled = true
        synchronized(activeSockets) {
            activeSockets.forEach {
                try {
                    it.close()
                } catch (_: Exception) {
                }
            }
            activeSockets.clear()
        }
    }

    private fun trackSocket(sock: Socket): Socket {
        if (cancelled) {
            try {
                sock.close()
            } catch (_: Exception) {
            }
            throw CancellationException("Transfer cancelled")
        }
        synchronized(activeSockets) {
            activeSockets.removeIf { it.isClosed }
            activeSockets.add(sock)
        }
        return sock
    }

    private fun resetCancelState() {
        cancelled = false
    }

    private fun applyAuth(conn: HttpURLConnection, pin: String) {
        conn.setRequestProperty("X-AirBridge-Pin", pin)
        trustToken?.takeIf { it.isNotBlank() }?.let {
            conn.setRequestProperty("X-AirBridge-Trust", it)
        }
    }

    private fun authHeaderLines(pin: String): String = buildString {
        append("X-AirBridge-Pin: $pin\r\n")
        trustToken?.takeIf { it.isNotBlank() }?.let { append("X-AirBridge-Trust: $it\r\n") }
    }

    /** Best-effort server-side revocation of a token before forgetting the peer. */
    suspend fun revokeTrust(host: String, port: Int, token: String) = withContext(Dispatchers.IO) {
        if (token.isBlank()) return@withContext
        val conn = (URL("http://$host:$port/api/info").openConnection() as HttpURLConnection).apply {
            connectTimeout = 3000
            readTimeout = 3000
            setRequestProperty("X-AirBridge-Trust", token)
            setRequestProperty("X-AirBridge-Forget-Trust", token)
        }
        try {
            conn.responseCode
        } catch (_: Exception) {
        } finally {
            conn.disconnect()
        }
    }

    suspend fun pair(host: String, port: Int, pin: String): JSONObject = withContext(Dispatchers.IO) {
        val conn = (URL("http://$host:$port/api/info").openConnection() as HttpURLConnection).apply {
            connectTimeout = 5000
            readTimeout = 5000
            applyAuth(this, pin)
        }
        try {
            val code = conn.responseCode
            if (code !in 200..299) error("Pair failed with HTTP $code")
            conn.getHeaderField("X-AirBridge-Trust-Offer")
                ?.takeIf { it.isNotBlank() }
                ?.let { trustOffer = it }
            JSONObject(conn.inputStream.bufferedReader().readText())
        } finally {
            conn.disconnect()
        }
    }

    suspend fun listRemoteFiles(host: String, port: Int, pin: String): List<SharedFileEntry> = withContext(Dispatchers.IO) {
        val conn = (URL("http://$host:$port/api/files").openConnection() as HttpURLConnection).apply {
            connectTimeout = 5000
            readTimeout = 10000
            applyAuth(this, pin)
        }
        try {
            if (conn.responseCode !in 200..299) error("List failed with HTTP ${conn.responseCode}")
            val arr = JSONArray(conn.inputStream.bufferedReader().readText())
            List(arr.length()) { i ->
                val obj = arr.getJSONObject(i)
                SharedFileEntry(
                    id = obj.getString("id"),
                    name = obj.getString("name"),
                    size = obj.getLong("size"),
                    sha256 = obj.optString("sha256")
                )
            }
        } finally {
            conn.disconnect()
        }
    }

    suspend fun uploadUri(
        host: String,
        port: Int,
        pin: String,
        uri: Uri,
        displayName: String? = null,
        sizeHint: Long = -1L
    ) = withContext(Dispatchers.IO) {
        resetCancelState()
        var fileName = displayName?.takeIf { it.isNotBlank() } ?: "file_${System.currentTimeMillis()}"
        var fileSize = sizeHint

        if (displayName.isNullOrBlank() || fileSize <= 0) {
            try {
                context.contentResolver.query(uri, null, null, null, null)?.use { c ->
                    if (c.moveToFirst()) {
                        val n = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                        val s = c.getColumnIndex(OpenableColumns.SIZE)
                        if (displayName.isNullOrBlank() && n >= 0) fileName = c.getString(n) ?: fileName
                        if (fileSize <= 0 && s >= 0 && !c.isNull(s)) fileSize = c.getLong(s)
                    }
                }
            } catch (_: Exception) {
                // file:// URIs have no content provider; the name/size hint is used instead.
            }
        }

        if (fileSize <= 0) {
            try {
                context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { afd ->
                    if (afd.length > 0) fileSize = afd.length
                }
            } catch (_: Exception) {
            }
        }

        if (fileSize >= parallelThresholdBytes) {
            val pfd = context.contentResolver.openFileDescriptor(uri, "r")
            if (pfd != null) {
                pfd.use {
                    uploadParallelFromChannel(host, port, pin, fileName, fileSize, FileInputStream(it.fileDescriptor).channel)
                    return@withContext
                }
            }
        }

        // Single-pass upload over raw tuned TCP socket (no double-read of disk!)
        uploadSinglePassRawSocket(host, port, pin, uri, fileName, fileSize)
    }

    private fun computeChannelSha256(channel: FileChannel, totalSize: Long): String {        val digest = MessageDigest.getInstance("SHA-256")
        val buf = ByteArray(IO_BUFFER_SIZE)
        var hashed = 0L
        while (hashed < totalSize) {
            val toRead = minOf(buf.size.toLong(), totalSize - hashed).toInt()
            val read = channel.read(ByteBuffer.wrap(buf, 0, toRead), hashed)
            if (read <= 0) break
            digest.update(buf, 0, read)
            hashed += read
        }
        if (hashed != totalSize) error("Could not hash upload: read $hashed of $totalSize bytes")
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    private data class ResumeInfo(
        val host: String,
        val port: Int,
        val name: String,
        val size: Long,
        val transferId: String
    )

    private fun resumePrefs() = context.applicationContext
        .getSharedPreferences("airbridge_resume", Context.MODE_PRIVATE)

    private fun loadResume(): ResumeInfo? {
        val prefs = resumePrefs()
        val id = prefs.getString("transfer_id", "").orEmpty()
        val host = prefs.getString("host", "").orEmpty()
        if (id.isBlank() || host.isBlank()) return null
        return ResumeInfo(
            host = host,
            port = prefs.getInt("port", 57890),
            name = prefs.getString("name", "").orEmpty(),
            size = prefs.getLong("size", -1L),
            transferId = id
        )
    }

    private fun saveResume(host: String, port: Int, name: String, size: Long, transferId: String) {
        resumePrefs().edit()
            .putString("host", host)
            .putInt("port", port)
            .putString("name", name)
            .putLong("size", size)
            .putString("transfer_id", transferId)
            .apply()
    }

    private fun clearResume() {
        resumePrefs().edit().clear().apply()
    }

    private fun queryUploadStatus(host: String, port: Int, pin: String, transferId: String): JSONObject? {
        val conn = (URL("http://$host:$port/api/upload-status").openConnection() as HttpURLConnection).apply {
            connectTimeout = 3000
            readTimeout = 5000
            applyAuth(this, pin)
            setRequestProperty("X-Transfer-Id", transferId)
        }
        return try {
            if (conn.responseCode !in 200..299) null
            else JSONObject(conn.inputStream.bufferedReader().readText())
        } catch (_: Exception) {
            null
        } finally {
            conn.disconnect()
        }
    }

    private fun parseRanges(status: JSONObject): List<LongArray> {
        val arr = status.optJSONArray("ranges") ?: return emptyList()
        return List(arr.length()) { i ->
            val r = arr.getJSONArray(i)
            longArrayOf(r.getLong(0), r.getLong(1))
        }
    }

    private suspend fun uploadParallelFromChannel(
        host: String,
        port: Int,
        pin: String,
        fileName: String,
        totalSize: Long,
        fileChannel: FileChannel
    ) = coroutineScope {
        val chunkSize = if (totalSize >= 64L * 1024 * 1024) 16L * 1024 * 1024 else 8L * 1024 * 1024

        // Resume a previously interrupted upload to the same peer when its session survives.
        var transferId: String? = null
        var alreadyRanges = emptyList<LongArray>()
        val saved = loadResume()
        if (saved != null && saved.host == host && saved.port == port &&
            saved.name == fileName && saved.size == totalSize
        ) {
            val status = queryUploadStatus(host, port, pin, saved.transferId)
            if (status != null) {
                transferId = saved.transferId
                alreadyRanges = parseRanges(status)
            }
        }
        if (transferId == null) {
            val initConn = (URL("http://$host:$port/api/upload-init").openConnection() as HttpURLConnection).apply {
                requestMethod = "POST"
                connectTimeout = 5000
                readTimeout = 10000
                applyAuth(this, pin)
                setRequestProperty("X-File-Name", URLEncoder.encode(fileName, "UTF-8").replace("+", "%20"))
                setRequestProperty("X-Total-Size", totalSize.toString())
            }
            transferId = try {
                if (initConn.responseCode !in 200..299) error("Init failed (${initConn.responseCode})")
                JSONObject(initConn.inputStream.bufferedReader().readText()).getString("transferId")
            } finally {
                initConn.disconnect()
            }
        }
        val sessionId: String = transferId

        // Skip chunks the peer already has; partially covered chunks are re-sent intact.
        val offsets = ArrayList<Long>()
        var planned = 0L
        while (planned < totalSize) {
            val len = minOf(chunkSize, totalSize - planned)
            val covered = alreadyRanges.any { it[0] <= planned && it[1] >= planned + len }
            if (!covered) offsets.add(planned)
            planned += chunkSize
        }
        val offsetIndex = AtomicInteger(0)
        val alreadyBytes = alreadyRanges.sumOf { it[1] - it[0] }
        val sentTotal = AtomicLong(alreadyBytes)
        val speedMeter = SpeedMeter()
        val startNs = System.nanoTime()
        val lastReportNs = AtomicLong(startNs)
        val lastProgressNs = AtomicLong(startNs)
        val liveSockets = java.util.Collections.synchronizedList(ArrayList<Socket>())
        val workersDone = java.util.concurrent.atomic.AtomicBoolean(false)

        // One socket per worker, chunks handed out in order; a slow worker never stalls the rest.
        val workers = List(parallelStreams.coerceIn(1, 8)) {
            async(Dispatchers.IO) {
                val ioBuf = ByteArray(IO_BUFFER_SIZE)
                var sock: Socket? = null
                var sockOut: java.io.OutputStream? = null
                var input: InputStream? = null
                try {
                    while (true) {
                        val i = offsetIndex.getAndIncrement()
                        if (i >= offsets.size) break
                        val offset = offsets[i]
                        val chunkLen = minOf(chunkSize, totalSize - offset)

                        var attempt = 0
                        while (true) {
                            try {
                                if (sock == null || sock.isClosed) {
                                    sock = trackSocket(openTunedSocket(host, port))
                                    liveSockets.add(sock)
                                    sockOut = sock.getOutputStream()
                                    input = sock.getInputStream()
                                }

                                val reqHeader = buildString {
                                    append("POST /api/upload-chunk HTTP/1.1\r\n")
                                    append("Host: $host:$port\r\n")
                                    append(authHeaderLines(pin))
                                    append("X-Transfer-Id: $sessionId\r\n")
                                    append("X-Chunk-Offset: $offset\r\n")
                                    append("Content-Length: $chunkLen\r\n")
                                    append("Connection: keep-alive\r\n\r\n")
                                }
                                sockOut!!.write(reqHeader.toByteArray(Charsets.US_ASCII))

                                var remaining = chunkLen
                                var pos = offset
                                while (remaining > 0) {
                                    val toRead = minOf(IO_BUFFER_SIZE.toLong(), remaining).toInt()
                                    val bb = ByteBuffer.wrap(ioBuf, 0, toRead)
                                    while (bb.hasRemaining()) {
                                        val r = fileChannel.read(bb, pos)
                                        if (r <= 0) break
                                        pos += r
                                    }
                                    val readNow = bb.position()
                                    if (readNow <= 0) break
                                    sockOut.write(ioBuf, 0, readNow)
                                    remaining -= readNow

                                    val cur = sentTotal.addAndGet(readNow.toLong())
                                    lastProgressNs.set(System.nanoTime())
                                    // Show the average of this attempt: a 2 s window swings
                                    // wildly on Wi-Fi and made a 34 MB/s transfer look like 10.
                                    val elapsedSec = (System.nanoTime() - startNs) / 1e9
                                    val mbps = if (elapsedSec > 0.3)
                                        ((cur - alreadyBytes) / 1_048_576.0) / elapsedSec
                                    else 0.0
                                    speedMeter.add(readNow.toLong())
                                    val now = System.nanoTime()
                                    val prev = lastReportNs.get()
                                    if (now - prev > 200_000_000L && lastReportNs.compareAndSet(prev, now)) {
                                        onProgress(TransferProgress(fileName, "SEND", cur, totalSize, mbps))
                                    }
                                }
                                sockOut.flush()

                                val (status, respHeaders, leftover) = readHttpResponseHeader(input!!)
                                if (status !in 200..299) error("Chunk failed at $offset (HTTP $status)")
                                val respLen = respHeaders["content-length"]?.toIntOrNull() ?: 0
                                var remainingBody = respLen - leftover.size
                                while (remainingBody > 0) {
                                    val skipBuf = ByteArray(minOf(remainingBody, 4096))
                                    val r = input.read(skipBuf)
                                    if (r <= 0) break
                                    remainingBody -= r
                                }
                                if (respHeaders["connection"]?.equals("close", ignoreCase = true) == true) {
                                    liveSockets.remove(sock)
                                    try { sock.close() } catch (_: Exception) {}
                                    sock = null
                                }
                                break
                            } catch (e: CancellationException) {
                                throw e
                            } catch (e: Exception) {
                                // Brief Wi-Fi dropouts should retry the same chunk, not restart.
                                if (cancelled) throw CancellationException("Transfer cancelled")
                                attempt++
                                liveSockets.remove(sock)
                                try { sock?.close() } catch (_: Exception) {}
                                sock = null

                                if (attempt >= MAX_CHUNK_RETRIES) {
                                    // The link dropped. The peer may already have this chunk
                                    // (it wrote it before the reply was lost), and its session
                                    // usually survives a tether/Wi-Fi reset, so re-plan instead
                                    // of failing a 1.5 GB transfer at 38%.
                                    val status = queryUploadStatus(host, port, pin, sessionId)
                                    val ranges = status?.let { parseRanges(it) }
                                    if (ranges != null) {
                                        sentTotal.set(ranges.sumOf { it[1] - it[0] })
                                        val covered = ranges.any { it[0] <= offset && it[1] >= offset + chunkLen }
                                        if (covered) break
                                        if (attempt < MAX_CHUNK_RETRIES * 4) {
                                            attempt = 0   // session alive: keep retrying this chunk
                                        }
                                    }
                                    if (attempt >= MAX_CHUNK_RETRIES * 4) throw e
                                }
                                delay(500L * attempt.coerceAtLeast(1))
                            }
                        }
                    }
                } finally {
                    liveSockets.remove(sock)
                    try { sock?.close() } catch (_: Exception) {}
                }
            }
        }

        // Closes a socket whose peer went silent: a blocked write never returns on its own.
        val stallGuard = launch(Dispatchers.IO) {
            while (!workersDone.get()) {
                delay(5_000)
                if ((System.nanoTime() - lastProgressNs.get()) / 1_000_000 < STALL_TIMEOUT_MS) continue
                lastProgressNs.set(System.nanoTime())
                synchronized(liveSockets) {
                    liveSockets.forEach { s -> try { s.close() } catch (_: Exception) {} }
                    liveSockets.clear()
                }
            }
        }

        try {
            workers.awaitAll()
        } catch (e: CancellationException) {
            // Keep the session so the next attempt resumes from the last received chunk.
            saveResume(host, port, fileName, totalSize, sessionId)
            throw e
        } catch (e: Exception) {
            // Keep the session so the next attempt resumes from the last received chunk.
            saveResume(host, port, fileName, totalSize, sessionId)
            // Surface the failure: otherwise the card stays frozen at the last percentage.
            onProgress(
                TransferProgress(
                    fileName, "SEND", sentTotal.get(), totalSize, 0.0,
                    error = e.message?.take(140) ?: "connection lost"
                )
            )
            throw e
        } finally {
            workersDone.set(true)
            stallGuard.cancel()
        }

        // Hash after the last byte: a second full-file read running alongside the four
        // upload streams fights them for FUSE/flash bandwidth and burns a full core.
        val fileSha256 = run {
            onProgress(TransferProgress(fileName, "VERIFY", totalSize, totalSize, 0.0))
            computeChannelSha256(fileChannel, totalSize)
        }

        // "finish" is the one request that must not be lost: the server would forget the
        // completed object and a retry would push all 1.5 GB again. Retry network failures.
        var finishFailure: Exception? = null
        for (attempt in 1..3) {
            try {
                val finConn = (URL("http://$host:$port/api/upload-finish").openConnection() as HttpURLConnection).apply {
                    requestMethod = "POST"
                    connectTimeout = 5000
                    readTimeout = 30000
                    applyAuth(this, pin)
                    setRequestProperty("X-Transfer-Id", sessionId)
                    setRequestProperty("X-File-SHA256", fileSha256)
                    doInput = true
                }
                try {
                    val code = finConn.responseCode
                    // Drain the reply before disconnecting; hanging up mid-body is what
                    // produced "connection forcibly closed" in the server log.
                    finConn.inputStream?.use { it.readBytes() }
                    if (code !in 200..299) error("Finish failed ($code)")
                    finishFailure = null
                    break
                } finally {
                    finConn.disconnect()
                }
            } catch (e: java.io.IOException) {
                finishFailure = e
                if (attempt < 3) delay(750L * attempt)
            }
        }
        finishFailure?.let { throw it }
        clearResume()

        // When part of the file was already on the peer, the elapsed time of this
        // attempt would produce a nonsense (inflated) average, so report the meter.
        val finalMbps = if (alreadyBytes > 0) speedMeter.add(0L) else {
            val secs = (System.nanoTime() - startNs) / 1e9
            if (secs > 0) ((totalSize - alreadyBytes) / 1_048_576.0) / secs else 0.0
        }
        onProgress(TransferProgress(fileName, "SEND", totalSize, totalSize, finalMbps, completed = true))
    }

    private fun uploadSinglePassRawSocket(
        host: String,
        port: Int,
        pin: String,
        uri: Uri,
        fileName: String,
        knownSize: Long
    ) {
        val totalSize = if (knownSize >= 0) knownSize else {
            var measured = 0L
            val tmp = ByteArray(IO_BUFFER_SIZE)
            context.contentResolver.openInputStream(uri)?.use { s ->
                while (true) {
                    val r = s.read(tmp)
                    if (r <= 0) break
                    measured += r
                }
            }
            measured
        }

        trackSocket(openTunedSocket(host, port)).use { sock ->
            val out = BufferedOutputStream(sock.getOutputStream(), IO_BUFFER_SIZE)
            val encodedName = URLEncoder.encode(fileName, "UTF-8").replace("+", "%20")
            // Hash small/medium files up front so the receiver can verify the upload.
            // Large files skip this to avoid a full extra read pass before sending.
            val sha256 = if (totalSize > 0 && totalSize <= MAX_UPLOAD_HASH_BYTES) computeUriSha256(uri) else ""
            val reqHeader = buildString {
                append("POST /api/upload HTTP/1.1\r\n")
                append("Host: $host:$port\r\n")
                append(authHeaderLines(pin))
                append("X-File-Name: $encodedName\r\n")
                append("X-File-Size: $totalSize\r\n")
                if (sha256.isNotEmpty()) append("X-File-SHA256: $sha256\r\n")
                append("Content-Length: $totalSize\r\n")
                append("Connection: close\r\n\r\n")
            }
            out.write(reqHeader.toByteArray(Charsets.US_ASCII))

            val buf = ByteArray(IO_BUFFER_SIZE)
            val startNs = System.nanoTime()
            var lastReportNs = startNs
            var sent = 0L
            val speedMeter = SpeedMeter()

            context.contentResolver.openInputStream(uri)?.use { input ->
                while (true) {
                    if (cancelled) throw CancellationException("Transfer cancelled")
                    val read = input.read(buf)
                    if (read <= 0) break
                    out.write(buf, 0, read)
                    sent += read

                    val mbps = speedMeter.add(read.toLong())
                    val now = System.nanoTime()
                    if (now - lastReportNs > 200_000_000L) {
                        lastReportNs = now
                        onProgress(TransferProgress(fileName, "SEND", sent, totalSize, mbps))
                    }
                }
            }
            out.flush()

            val status = readHttpStatusCode(sock.getInputStream())
            if (status !in 200..299) error("Upload rejected (HTTP $status)")

            val secs = (System.nanoTime() - startNs) / 1e9
            val mbps = if (secs > 0) (sent / 1_048_576.0) / secs else 0.0
            onProgress(TransferProgress(fileName, "SEND", totalSize, totalSize, mbps, completed = true))
        }
    }

    suspend fun downloadRemoteFile(host: String, port: Int, pin: String, entry: SharedFileEntry) = withContext(Dispatchers.IO) {
        resetCancelState()
        val safeName = File(entry.name).name.replace(Regex("[\\\\/:*?\"<>|]"), "_")
        if (entry.size >= parallelThresholdBytes) {
            downloadParallelRawSockets(host, port, pin, entry, safeName)
            return@withContext
        }

        val encodedId = URLEncoder.encode(entry.id, "UTF-8").replace("+", "%20")
        trackSocket(openTunedSocket(host, port)).use { sock ->
            val out = sock.getOutputStream()
            val req = "GET /api/files/$encodedId HTTP/1.1\r\nHost: $host:$port\r\n" +
                authHeaderLines(pin) + "Connection: close\r\n\r\n"
            out.write(req.toByteArray(Charsets.US_ASCII))
            out.flush()

            val input = sock.getInputStream()
            val (status, headers, leftover) = readHttpResponseHeader(input)
            if (status !in 200..299) error("Download failed (HTTP $status)")

            val expectedSha = headers["x-file-sha256"]?.lowercase() ?: entry.sha256.lowercase()
            val total = headers["content-length"]?.toLongOrNull() ?: entry.size
            if (total < 0 || total > MAX_TRANSFER_BYTES) {
                error("Refusing suspicious download size: $total bytes")
            }
            val digest = if (expectedSha.isNotEmpty()) MessageDigest.getInstance("SHA-256") else null
            val buf = ByteArray(IO_BUFFER_SIZE)
            var received = 0L
            val startNs = System.nanoTime()
            var lastReportNs = startNs

            val saveToDownloads = serverHelper
                ?: error("Downloads are unavailable in this context")

            saveToDownloads.saveToDownloadsAirBridge(safeName, writer = { rawDest ->
                val destOut = BufferedOutputStream(rawDest, IO_BUFFER_SIZE)
                if (leftover.isNotEmpty()) {
                    destOut.write(leftover)
                    digest?.update(leftover)
                    received += leftover.size
                }
                while (received < total) {
                    val read = input.read(buf)
                    if (read <= 0) break
                    destOut.write(buf, 0, read)
                    digest?.update(buf, 0, read)
                    received += read

                    val now = System.nanoTime()
                    if (now - lastReportNs > 200_000_000L) {
                        lastReportNs = now
                        val secs = (now - startNs) / 1e9
                        val mbps = if (secs > 0) (received / 1_048_576.0) / secs else 0.0
                        onProgress(TransferProgress(safeName, "RECV", received, total, mbps))
                    }
                }
                destOut.flush()
            }, verify = {
                // Runs before the file is published; a partial/truncated file is deleted.
                if (received != total) {
                    error("Downloaded $received of $total bytes")
                }
                if (digest != null) {
                    val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
                    if (actualSha != expectedSha) error("SHA-256 mismatch for $safeName")
                }
            })

            val secs = (System.nanoTime() - startNs) / 1e9
            val mbps = if (secs > 0) (received / 1_048_576.0) / secs else 0.0
            onProgress(TransferProgress(safeName, "RECV", total, total, mbps, completed = true))
        }
    }

    private suspend fun downloadParallelRawSockets(
        host: String,
        port: Int,
        pin: String,
        entry: SharedFileEntry,
        safeName: String
    ) = coroutineScope {
        val total = entry.size
        if (total < 0 || total > MAX_TRANSFER_BYTES) {
            error("Refusing suspicious download size: $total bytes")
        }
        val encodedId = URLEncoder.encode(entry.id, "UTF-8").replace("+", "%20")
        val streams = parallelStreams.coerceIn(1, 8)
        val sliceSize = (total + streams - 1) / streams
        val receivedTotal = AtomicLong(0L)
        val startNs = System.nanoTime()
        val lastReportNs = AtomicLong(startNs)

        val (mediaUri, pfd, channel, legacyFile, receiveTarget) = openWritableDownloadChannel(safeName, total)
        var success = false
        try {
            val workers = List(streams) { idx ->
                async(Dispatchers.IO) {
                    val start = idx * sliceSize
                    if (start >= total) return@async
                    val end = minOf(total - 1, start + sliceSize - 1)
                    val expectedLen = end - start + 1

                    trackSocket(openTunedSocket(host, port)).use { sock ->
                        val out = sock.getOutputStream()
                        val req = buildString {
                            append("GET /api/files/$encodedId HTTP/1.1\r\n")
                            append("Host: $host:$port\r\n")
                            append(authHeaderLines(pin))
                            append("Range: bytes=$start-$end\r\n")
                            append("Connection: close\r\n\r\n")
                        }
                        out.write(req.toByteArray(Charsets.US_ASCII))
                        out.flush()

                        val input = sock.getInputStream()
                        val (status, responseHeaders, leftover) = readHttpResponseHeader(input)
                        if (status != 206) error("Range download failed (HTTP $status)")
                        val declaredLength = responseHeaders["content-length"]?.toLongOrNull()
                        if (declaredLength != null && declaredLength != expectedLen) {
                            error("Server declared $declaredLength bytes for a $expectedLen byte range")
                        }

                        var offset = start
                        var sliceRec = 0L
                        var buffered = 0
                        val buf = ByteArray(IO_BUFFER_SIZE)

                        if (leftover.isNotEmpty()) {
                            val initLen = minOf(leftover.size.toLong(), expectedLen).toInt()
                            if (initLen > 0) {
                                if (initLen <= IO_BUFFER_SIZE) {
                                    System.arraycopy(leftover, 0, buf, 0, initLen)
                                    buffered = initLen
                                } else {
                                    writeChannelFully(channel, leftover, initLen, offset)
                                    offset += initLen
                                }
                                sliceRec += initLen
                                receivedTotal.addAndGet(initLen.toLong())
                            }
                        }

                        if (buffered > 0 && sliceRec == expectedLen) {
                            writeChannelFully(channel, buf, buffered, offset)
                            offset += buffered
                            buffered = 0
                        }

                        while (sliceRec < expectedLen) {
                            val toRead = minOf((IO_BUFFER_SIZE - buffered).toLong(), expectedLen - sliceRec).toInt()
                            val read = input.read(buf, buffered, toRead)
                            if (read <= 0) break
                            buffered += read
                            sliceRec += read
                            val cur = receivedTotal.addAndGet(read.toLong())

                            if (buffered == IO_BUFFER_SIZE || sliceRec == expectedLen) {
                                writeChannelFully(channel, buf, buffered, offset)
                                offset += buffered
                                buffered = 0
                            }

                            val now = System.nanoTime()
                            val prev = lastReportNs.get()
                            if (now - prev > 200_000_000L && lastReportNs.compareAndSet(prev, now)) {
                                val secs = (now - startNs) / 1e9
                                val mbps = if (secs > 0) (cur / 1_048_576.0) / secs else 0.0
                                onProgress(TransferProgress(safeName, "RECV", cur, total, mbps))
                            }
                        }

                        if (buffered > 0) {
                            writeChannelFully(channel, buf, buffered, offset)
                        }

                        if (sliceRec != expectedLen) {
                            error("Range slice ended ${expectedLen - sliceRec} bytes early")
                        }
                    }
                }
            }
            workers.awaitAll()
            channel.force(false)

            val received = receivedTotal.get()
            if (received != total) error("Downloaded $received of $total bytes")

            // Verify the assembled file before the MediaStore entry becomes visible.
            if (entry.sha256.isNotEmpty()) {
                val digest = MessageDigest.getInstance("SHA-256")
                val hashBuf = ByteArray(IO_BUFFER_SIZE)
                var pos = 0L
                while (pos < total) {
                    val toRead = minOf(hashBuf.size.toLong(), total - pos).toInt()
                    val read = channel.read(ByteBuffer.wrap(hashBuf, 0, toRead), pos)
                    if (read <= 0) break
                    digest.update(hashBuf, 0, read)
                    pos += read
                }
                val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
                if (!actualSha.equals(entry.sha256, ignoreCase = true)) {
                    error("SHA-256 mismatch for $safeName")
                }
            }

            success = true
        } finally {
            if (receiveTarget != null) {
                if (success) receiveTarget.finish() else receiveTarget.abort()
            } else {
                try { channel.close() } catch (_: Exception) {}
                try { pfd?.close() } catch (_: Exception) {}
                if (mediaUri != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    if (success) {
                        val values = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
                        context.contentResolver.update(mediaUri, values, null, null)
                    } else {
                        // Never publish a partial or corrupted file.
                        try { context.contentResolver.delete(mediaUri, null, null) } catch (_: Exception) {}
                    }
                } else if (!success) {
                    try { legacyFile?.delete() } catch (_: Exception) {}
                }
            }
        }

        val secs = (System.nanoTime() - startNs) / 1e9
        val mbps = if (secs > 0) (total / 1_048_576.0) / secs else 0.0
        onProgress(TransferProgress(safeName, "RECV", total, total, mbps, completed = true))
    }

    private data class WritableDownloadChannel(
        val mediaUri: Uri?,
        val pfd: android.os.ParcelFileDescriptor?,
        val channel: FileChannel,
        val legacyFile: File?,
        val receiveTarget: HttpTransferServer.ReceiveTarget? = null
    )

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

    private fun openWritableDownloadChannel(fileName: String, totalSize: Long): WritableDownloadChannel {
        // Downloads must land wherever the user chose, exactly like received uploads.
        val helper = serverHelper
        if (helper != null && helper.hasCustomReceiveFolder()) {
            val target = helper.openReceiveTarget(fileName, totalSize)
            return WritableDownloadChannel(null, null, target.channel, null, target)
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
            return WritableDownloadChannel(itemUri, pfd, FileOutputStream(pfd.fileDescriptor).channel, null)
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "AirBridge")
            dir.mkdirs()
            val outFile = uniqueLegacyFile(dir, fileName)
            val raf = java.io.RandomAccessFile(outFile, "rw").apply { setLength(totalSize) }
            return WritableDownloadChannel(null, null, raf.channel, outFile)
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

    private fun writeChannelFully(channel: FileChannel, data: ByteArray, length: Int, startPos: Long) {
        val bb = ByteBuffer.wrap(data, 0, length)
        var pos = startPos
        while (bb.hasRemaining()) {
            pos += channel.write(bb, pos)
        }
    }

    private fun openTunedSocket(host: String, port: Int): Socket {
        return Socket().apply {
            tcpNoDelay = true
            sendBufferSize = SOCKET_BUFFER_SIZE
            receiveBufferSize = SOCKET_BUFFER_SIZE
            soTimeout = SOCKET_READ_TIMEOUT_MS
            connect(InetSocketAddress(host, port), 5000)
        }
    }

    private fun readHttpStatusCode(input: InputStream): Int {
        val (status, _, _) = readHttpResponseHeader(input)
        return status
    }

    private fun readHttpResponseHeader(input: InputStream): Triple<Int, Map<String, String>, ByteArray> {
        val baos = ByteArrayOutputStream()
        val buf = ByteArray(4096)
        while (baos.size() < 16384) {
            val read = input.read(buf)
            if (read <= 0) break
            baos.write(buf, 0, read)
            val raw = baos.toByteArray()
            val end = findHeaderTerminator(raw)
            if (end >= 0) {
                val text = String(raw, 0, end, Charsets.US_ASCII)
                val lines = text.split("\r\n")
                val code = lines.firstOrNull()?.split(" ")?.getOrNull(1)?.toIntOrNull() ?: 0
                val map = mutableMapOf<String, String>()
                for (i in 1 until lines.size) {
                    val colon = lines[i].indexOf(':')
                    if (colon > 0) {
                        map[lines[i].substring(0, colon).trim().lowercase()] = lines[i].substring(colon + 1).trim()
                    }
                }
                val bodyStart = end + 4
                val leftover = if (raw.size > bodyStart) raw.copyOfRange(bodyStart, raw.size) else ByteArray(0)
                return Triple(code, map, leftover)
            }
        }
        return Triple(0, emptyMap(), ByteArray(0))
    }

    private fun findHeaderTerminator(buf: ByteArray): Int {
        for (i in 0..buf.size - 4) {
            if (buf[i] == '\r'.code.toByte() && buf[i + 1] == '\n'.code.toByte() &&
                buf[i + 2] == '\r'.code.toByte() && buf[i + 3] == '\n'.code.toByte()
            ) {
                return i
            }
        }
        return -1
    }
}
