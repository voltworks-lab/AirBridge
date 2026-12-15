package com.airbridge.android

import android.content.Intent
import android.content.res.Configuration
import android.net.Uri
import android.os.Bundle
import android.provider.OpenableColumns
import android.view.View
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.WindowCompat
import androidx.lifecycle.lifecycleScope
import com.airbridge.android.databinding.ActivityShareBinding
import com.airbridge.android.model.TransferProgress
import com.airbridge.android.network.HttpTransferClient
import com.airbridge.android.network.LastPeerStore
import com.airbridge.android.network.SettingsRepository
import com.airbridge.android.service.TransferControl
import com.airbridge.android.service.TransferForegroundService
import kotlinx.coroutines.launch
import java.io.File

/**
 * Share-sheet target: lets the user pick AirBridge from Android's share sheet
 * (alongside Quick Share, WhatsApp, Bluetooth, ...) and push the selected files
 * straight to the last verified Windows PC.
 */
class ShareActivity : AppCompatActivity() {

    private data class SharedItem(val uri: Uri, val name: String, val size: Long)

    private lateinit var binding: ActivityShareBinding
    private lateinit var lastPeerStore: LastPeerStore
    private lateinit var client: HttpTransferClient
    private val items = mutableListOf<SharedItem>()
    private var sending = false

    /**
     * SAF picker used when the sending app did not attach a read grant to its URI.
     * Files chosen here always come with a permission, so the transfer can proceed.
     */
    private val pickFilesInstead = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isEmpty() || sending) return@registerForActivityResult
        items.clear()
        uris.forEach { items += describe(it) }
        binding.tvShareSummary.text = summaryText()
        binding.tvShareStatus.text = "Ready."
        binding.shareProgress.progress = 0
        binding.btnShareSend.isEnabled = true
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityShareBinding.inflate(layoutInflater)
        setContentView(binding.root)

        WindowCompat.setDecorFitsSystemWindows(window, false)
        WindowCompat.getInsetsController(window, window.decorView).apply {
            isAppearanceLightStatusBars = false
            isAppearanceLightNavigationBars = false
            hide(androidx.core.view.WindowInsetsCompat.Type.statusBars())
            systemBarsBehavior =
                androidx.core.view.WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }
        window.statusBarColor = android.graphics.Color.TRANSPARENT
        window.navigationBarColor = android.graphics.Color.TRANSPARENT

        val settings = SettingsRepository(this).load()
        lastPeerStore = LastPeerStore(this)
        client = HttpTransferClient(
            context = this,
            onProgress = { p -> runOnUiThread { renderProgress(p) } }
        ).apply {
            parallelStreams = settings.parallelStreams
            parallelThresholdBytes = settings.parallelThresholdMb * 1024L * 1024L
            trustToken = lastPeerStore.load()?.token?.takeIf { it.isNotBlank() }
                ?: LastPeerStore.newTrustToken()
        }

        items += collectItems(intent)
        if (items.isEmpty()) {
            Toast.makeText(this, "AirBridge can only share files, not plain text.", Toast.LENGTH_LONG).show()
            finish()
            return
        }

        binding.tvShareSummary.text = summaryText()
        prefillTarget()
        renderTarget()
        wireButtons()

        // Some senders hand over a URI without a read grant; say so now instead of
        // letting the user tap Send and get a permission error.
        if (items.any { !isReadable(it.uri) }) {
            binding.tvShareStatus.text = noAccessMessage
        }
    }

    /**
     * A second share lands here because the activity is singleTop, and without this the
     * new files were silently ignored (the first share stayed on screen).
     */
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)

        if (sending) {
            Toast.makeText(this, "A transfer is already running.", Toast.LENGTH_SHORT).show()
            return
        }

        items.clear()
        items += collectItems(intent)
        if (items.isEmpty()) {
            Toast.makeText(this, "AirBridge can only share files, not plain text.", Toast.LENGTH_LONG).show()
            finish()
            return
        }

        binding.tvShareSummary.text = summaryText()
        renderTarget()
        binding.shareProgress.progress = 0
        binding.btnShareSend.isEnabled = true
        binding.btnShareOpenApp.isEnabled = true
        binding.tvShareStatus.text =
            if (items.any { !isReadable(it.uri) }) noAccessMessage else "Ready."
    }

    private val noAccessMessage =
        "Android did not grant AirBridge access to this file. Tap \"Choose file instead\" below, " +
            "or allow \"All files access\" in AirBridge → App info → Permissions."

    /** Cheap probe: can this process actually open the shared URI right now? */
    private fun isReadable(uri: Uri): Boolean = try {
        if (uri.scheme == "file") {
            File(uri.path.orEmpty()).canRead()
        } else {
            contentResolver.openInputStream(uri)?.use { true } ?: false
        }
    } catch (_: Exception) {
        false
    }

    private fun summaryText(): String {
        val total = items.sumOf { if (it.size > 0) it.size else 0L }
        val count = "${items.size} file" + if (items.size == 1) "" else "s"
        return if (total > 0) "$count • ${formatBytes(total)}" else count
    }

    private fun formatBytes(bytes: Long): String {
        val mb = bytes / 1_048_576.0
        return if (mb >= 1024) "%.2f GB".format(mb / 1024) else "%.1f MB".format(mb)
    }

    private fun prefillTarget() {
        val peer = lastPeerStore.load() ?: return
        binding.etShareHost.setText(peer.host)
        binding.etSharePort.setText(peer.port.toString())
        binding.etSharePin.setText(peer.pin)
    }

    private fun renderTarget() {
        val peer = lastPeerStore.load()
        if (peer != null) {
            val label = peer.name.ifBlank { "Windows PC" }
            binding.tvShareTarget.text = "$label • ${peer.host}:${peer.port}"
            binding.tvShareTargetHint.text =
                "Remembered from your last pairing. Tap Send to upload these files."
            binding.llShareInputs.visibility = View.GONE
            binding.vShareTargetDot.setBackgroundResource(R.drawable.bg_dot_green)
        } else {
            binding.tvShareTarget.text = "No Windows PC remembered yet."
            binding.tvShareTargetHint.text =
                "Enter the PC address below, or open AirBridge and verify the connection once."
            binding.llShareInputs.visibility = View.VISIBLE
            binding.vShareTargetDot.setBackgroundResource(R.drawable.bg_dot_neutral)
        }
    }

    private fun wireButtons() {
        binding.btnShareSend.setOnClickListener { sendNow() }
        binding.btnSharePickFile.setOnClickListener { pickFilesInstead.launch(arrayOf("*/*")) }
        binding.btnShareOpenApp.setOnClickListener {
            startActivity(Intent(this, MainActivity::class.java))
        }
        // Without this the inputs stay hidden whenever a peer is remembered and
        // there was no way to target a different PC.
        binding.btnChangeTarget.setOnClickListener {
            binding.llShareInputs.visibility =
                if (binding.llShareInputs.visibility == View.VISIBLE) View.GONE else View.VISIBLE
        }
        binding.etShareHost.setOnFocusChangeListener { _, hasFocus ->
            if (hasFocus) binding.llShareInputs.visibility = View.VISIBLE
        }
    }

    private fun sendNow() {
        if (sending) return
        val host = binding.etShareHost.text.toString().trim()
        val port = binding.etSharePort.text.toString().toIntOrNull()?.coerceIn(1, 65535) ?: 57890
        val pin = binding.etSharePin.text.toString().trim()

        if (host.isEmpty()) {
            binding.tvShareStatus.text = "Enter the Windows PC IP address first (or pair in the app)."
            binding.llShareInputs.visibility = View.VISIBLE
            binding.etShareHost.requestFocus()
            return
        }

        if (items.any { !isReadable(it.uri) }) {
            binding.tvShareStatus.text = noAccessMessage
            return
        }

        sending = true
        binding.btnShareSend.isEnabled = false
        binding.btnShareOpenApp.isEnabled = false
        binding.shareProgress.progress = 0
        val total = items.size
        val label = lastPeerStore.load()?.name?.ifBlank { host } ?: host

        val job = lifecycleScope.launch {
            TransferForegroundService.start(this@ShareActivity, "Sending $total file(s)", "Connecting to $host...")
            var sent = 0
            var failure: String? = null
            try {
                items.forEachIndexed { index, item ->
                    binding.tvShareStatus.text =
                        "Sending ${index + 1}/$total: ${item.name}"
                    client.uploadUri(host, port, pin, item.uri, item.name, item.size)
                    sent++
                }
            } catch (e: Exception) {
                failure = e.message ?: "Upload failed"
            } finally {
                TransferForegroundService.stop(this@ShareActivity)
                sending = false
                binding.btnShareSend.isEnabled = true
                binding.btnShareOpenApp.isEnabled = true
            }

            if (failure == null) {
                lastPeerStore.save(host, port, pin, label, client.trustToken)
                binding.shareProgress.progress = 100
                binding.vShareTargetDot.setBackgroundResource(R.drawable.bg_dot_green)
                binding.tvShareStatus.text = "Sent $sent file(s) to $label."
                Toast.makeText(
                    this@ShareActivity,
                    "Sent to $label via AirBridge",
                    Toast.LENGTH_SHORT
                ).show()
                finish()
            } else {
                val message = when {
                    failure.contains("401") && pin.isEmpty() ->
                        "Windows requires its 6-digit PIN. Enter the PIN above and retry."
                    failure.contains("401") ->
                        "PIN rejected. Check the PIN shown in AirBridge on Windows."
                    failure.contains("Permission Denial", true) || failure.contains("EACCES") ->
                        noAccessMessage
                    else -> failure
                }
                binding.vShareTargetDot.setBackgroundResource(R.drawable.bg_dot_red)
                binding.tvShareStatus.text =
                    if (sent > 0) "Sent $sent/$total, then stopped: $message" else "Could not send: $message"
            }
        }
        // The notification's Stop action aborts this upload too.
        TransferControl.setHandler {
            job.cancel()
            client.cancelActiveTransfers()
        }
        job.invokeOnCompletion { TransferControl.setHandler(null) }
    }

    private fun renderProgress(progress: TransferProgress) {
        if (!sending) return
        binding.shareProgress.progress = progress.percent
        binding.tvShareStatus.text = when {
            progress.error != null -> "Failed: ${progress.error}"
            progress.direction == "VERIFY" -> "Verifying SHA-256: ${progress.fileName} • almost done"
            else -> "${progress.direction}: ${progress.fileName} (${progress.percent}%) • " +
                "%.1f MB/s".format(progress.speedMBps)
        }
    }

    override fun onDestroy() {
        // Temp notes created for shared text must not pile up in the cache dir.
        try {
            cacheDir.listFiles { f -> f.name.startsWith("shared_note_") }?.forEach { it.delete() }
        } catch (_: Exception) {
        }
        super.onDestroy()
    }

    /** Pulls ACTION_SEND / ACTION_SEND_MULTIPLE streams (and text notes) out of the intent. */
    @Suppress("DEPRECATION")
    private fun collectItems(intent: Intent?): List<SharedItem> {
        if (intent == null) return emptyList()
        val uris = LinkedHashSet<Uri>()

        when (intent.action) {
            Intent.ACTION_SEND -> {
                intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)?.let { uris += it }
            }
            Intent.ACTION_SEND_MULTIPLE -> {
                intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)?.forEach { uris += it }
            }
        }
        intent.clipData?.let { clip ->
            for (i in 0 until clip.itemCount) {
                clip.getItemAt(i)?.uri?.let { uris += it }
            }
        }

        val described = uris.map { describe(it) }
        if (described.isNotEmpty()) return described

        // Some apps share plain text rather than a stream; wrap it in a small text file.
        val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
        if (!text.isNullOrBlank()) {
            try {
                val file = File(cacheDir, "shared_note_${System.currentTimeMillis()}.txt")
                file.writeText(text)
                return listOf(SharedItem(Uri.fromFile(file), file.name, file.length()))
            } catch (_: Exception) {
            }
        }
        return emptyList()
    }

    private fun describe(uri: Uri): SharedItem {
        var name = "shared_file"
        var size = -1L
        try {
            contentResolver.query(uri, null, null, null, null)?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val nameCol = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    val sizeCol = cursor.getColumnIndex(OpenableColumns.SIZE)
                    if (nameCol >= 0) cursor.getString(nameCol)?.let { name = it }
                    if (sizeCol >= 0 && !cursor.isNull(sizeCol)) size = cursor.getLong(sizeCol)
                }
            }
        } catch (_: Exception) {
        }
        if (size <= 0) {
            try {
                contentResolver.openAssetFileDescriptor(uri, "r")?.use { fd ->
                    if (fd.length > 0) size = fd.length
                }
            } catch (_: Exception) {
            }
        }
        return SharedItem(uri, name, size)
    }
}
