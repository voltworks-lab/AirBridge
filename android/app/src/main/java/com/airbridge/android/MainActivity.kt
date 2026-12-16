package com.airbridge.android

import android.Manifest
import android.animation.ValueAnimator
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.text.Spannable
import android.text.SpannableString
import android.text.style.ForegroundColorSpan
import android.provider.DocumentsContract
import android.provider.Settings
import android.view.LayoutInflater
import android.view.View
import android.view.WindowManager
import android.widget.FrameLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.widget.doAfterTextChanged
import androidx.lifecycle.lifecycleScope
import com.airbridge.android.databinding.ActivityMainBinding
import com.airbridge.android.model.ActiveDevice
import com.airbridge.android.model.AppSettings
import com.airbridge.android.model.PairingPayload
import com.airbridge.android.model.TransferProgress
import com.airbridge.android.network.BatteryOptimizationHelper
import com.airbridge.android.network.DeviceDiscoveryManager
import com.airbridge.android.network.HotspotManager
import com.airbridge.android.network.HotspotStartResult
import com.airbridge.android.network.HttpTransferClient
import com.airbridge.android.network.HttpTransferServer
import com.airbridge.android.network.LastPeerStore
import com.airbridge.android.network.SettingsRepository
import com.airbridge.android.network.SignalMonitor
import com.airbridge.android.service.TransferForegroundService
import com.airbridge.android.ui.FluidMotion
import com.airbridge.android.ui.QrCodeHelper
import com.google.android.material.button.MaterialButton
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import com.airbridge.android.service.TransferControl
import org.json.JSONObject

class MainActivity : AppCompatActivity() {

    private lateinit var binding: ActivityMainBinding
    private lateinit var settingsRepo: SettingsRepository
    private lateinit var appSettings: AppSettings
    private lateinit var hotspotManager: HotspotManager
    private lateinit var signalMonitor: SignalMonitor
    private lateinit var server: HttpTransferServer
    private lateinit var client: HttpTransferClient
    private lateinit var discovery: DeviceDiscoveryManager
    private lateinit var lastPeerStore: LastPeerStore

    private var pulseAnimator: ValueAnimator? = null
    private var dockAtSend = false
    private var currentHotspotPayloadJson: String? = null
    private var lastConnCheckMs = 0L
    private var connCheckRunning = false
    private var consecutiveConnFailures = 0
    private var lastConnOk: Boolean? = null
    private var lastReverseProbeMs = 0L
    private var activeTransferJob: Job? = null

    @Volatile
    private var cancelRequested = false
    @Volatile
    private var isTransferring = false

    /** True while the activity is visible; animations must not run below STARTED. */
    private var uiResumed = false

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ ->
        refreshHealthBadges()
    }

    private val pickFilesToSendLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isEmpty()) return@registerForActivityResult
        val host = binding.etWindowsHost.text.toString().trim()
        val port = binding.etWindowsPort.text.toString().toIntOrNull() ?: 57890
        val pin = binding.etWindowsPin.text.toString().trim()
        if (host.isBlank()) {
            Toast.makeText(this, "Select an Active Device or enter Windows Host IP first", Toast.LENGTH_SHORT).show()
            return@registerForActivityResult
        }

        val job = lifecycleScope.launch {
            isTransferring = true
            binding.btnCancelTransfer.visibility = View.VISIBLE
            binding.btnCancelTransfer.isEnabled = true
            TransferForegroundService.start(this@MainActivity, "Sending ${uris.size} file(s)", "Starting transfer...")
            try {
                uris.forEach { uri ->
                    client.uploadUri(host, port, pin, uri)
                }
                appendLog("Uploaded ${uris.size} file(s) to Windows.")
                lastPeerStore.save(host, port, pin, lastPeerStore.load()?.name ?: host, client.trustToken)
            } catch (e: CancellationException) {
                appendLog("Transfer cancelled.")
                throw e
            } catch (e: Exception) {
                val msg = if (e.message?.contains("401") == true && pin.isBlank()) {
                    "Windows requires a PIN — enter it or disable 'Require 6-digit Pairing PIN' in Windows Settings."
                } else e.message
                appendLog("Upload error: $msg")
            } finally {
                isTransferring = false
                binding.btnCancelTransfer.isEnabled = false
                updateReadyNotification()
            }
        }
        attachCancelHandler(job)
    }

    private val pickFilesToShareLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isEmpty()) return@registerForActivityResult
        uris.forEach { uri ->
            val entry = server.addSharedUri(uri)
            appendLog("Queued for Windows pull: ${entry.name}")
        }
    }

    private val receiveFolderLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocumentTree()
    ) { uri ->
        if (uri == null) return@registerForActivityResult
        try {
            contentResolver.takePersistableUriPermission(
                uri,
                Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
            )
        } catch (_: Exception) {
        }
        appSettings = appSettings.copy(receiveTreeUri = uri.toString())
        settingsRepo.save(appSettings)
        updateReceiveFolderLabel()
        appendLog("Save folder set to ${uri.lastPathSegment}.")
    }

    private val qrScanLauncher = registerForActivityResult(ScanContract()) { result ->
        val raw = result.contents ?: return@registerForActivityResult
        try {
            val payload = PairingPayload.parse(raw)
            binding.etWindowsHost.setText(payload.host)
            binding.etWindowsPort.setText(payload.port.toString())
            binding.etWindowsPin.setText(payload.pin)
            lastPeerStore.save(payload.host, payload.port, payload.pin, payload.device, client.trustToken)
            appendLog("Scanned Windows QR: ${payload.device} (${payload.host}:${payload.port})")
            updateConnectionUi(null, "Scanned ${payload.device}",
                "${payload.host}:${payload.port} — verifying…")
            verifyConnection(showToast = false)
        } catch (e: Exception) {
            Toast.makeText(this, "Invalid QR: ${e.message}", Toast.LENGTH_SHORT).show()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        applyEdgeToEdgeAndResponsiveSizing()

        settingsRepo = SettingsRepository(this)
        appSettings = settingsRepo.load()
        lastPeerStore = LastPeerStore(this)
        hotspotManager = HotspotManager(this)
        signalMonitor = SignalMonitor(this)

        server = HttpTransferServer(
            context = this,
            scope = lifecycleScope,
            onProgress = ::handleTransferProgress,
            onLog = ::appendLog
        ).apply {
            deviceName = appSettings.deviceName
            requirePin = appSettings.requirePin
        }

        client = HttpTransferClient(
            context = this,
            serverHelper = server,
            onProgress = ::handleTransferProgress
        ).apply {
            parallelStreams = appSettings.parallelStreams
            parallelThresholdBytes = appSettings.parallelThresholdMb * 1024L * 1024L
            // Reuse the remembered token so a restarted peer accepts us without a PIN.
            trustToken = lastPeerStore.load()?.token?.takeIf { it.isNotBlank() }
                ?: LastPeerStore.newTrustToken()
        }
        // Offer this token to PCs that authenticate to us, so they can trust us back.
        server.trustOfferProvider = { client.trustToken }

        discovery = DeviceDiscoveryManager(
            context = this,
            scope = lifecycleScope,
            beaconProvider = {
                val sig = signalMonitor.readCurrentSignal()
                JSONObject()
                    .put("device", appSettings.deviceName)
                    .put("platform", "Android")
                    .put("port", server.port)
                    .put("band", sig.band)
                    .put("busy", isTransferring)
                    .put("requirePin", appSettings.requirePin)
            },
            onDevicesChanged = ::renderActiveDevices
        ).apply {
            isEnabled = appSettings.enableDiscovery
        }

        server.onPeerActivity = { ip, name, platform, status ->
            discovery.registerPeerActivity(ip, name, platform, appSettings.serverPort, "Wi-Fi", status)
            runOnUiThread {
                val who = name.ifBlank { ip }
                binding.tvConnIncoming.text = "PC → phone: $who ($ip) • ${status.lowercase()}"
                // Incoming traffic is live proof of the link; show green if we have no better state.
                if (lastConnOk != true) {
                    updateConnectionUi(true, "PC connected to this phone",
                        "Last contact: $who ($ip) • ${status.lowercase()}")
                }
            }
            maybeReverseConnect(ip, name)
        }

        server.onTrustForgotten = { ip ->
            val peer = lastPeerStore.load()
            if (peer != null && peer.host == ip) {
                // The PC dropped this phone: forget it here too so it stops auto-reconnecting.
                server.forgetPeer(ip, peer.name)
                lastPeerStore.clear()
                client.trustToken = LastPeerStore.newTrustToken()
                runOnUiThread {
                    binding.etWindowsHost.setText("")
                    binding.etWindowsPin.setText("")
                    binding.tvConnLatency.text = ""
                    consecutiveConnFailures = 0
                    lastConnOk = null
                    updateConnectionUi(null, "No Windows PC selected",
                        "The PC forgot this phone. Select it again and enter its PIN.")
                }
                appendLog("The Windows PC forgot this phone; saved connection cleared.")
            }
        }

        applySettingsToUi()
        prefillLastPeer()
        setupFluidAnimations()
        setupClickListeners()
        requestStartupPermissions()

        server.startWithFallback(appSettings.serverPort)
        refreshPinLabels()
        installCancelHandler()
        if (server.isRunning) {
            // Keep a foreground service alive while the app is open so the PC can reach
            // this phone (and transfers survive the screen turning off).
            TransferForegroundService.start(
                this,
                "AirBridge ready",
                "Open on your PC to send files to this phone."
            )
        }
        discovery.start()
        startSignalPolling()
    }

    private fun HttpTransferServer.startWithFallback(preferredPort: Int) {
        var lastError: Exception? = null
        repeat(8) { attempt ->
            try {
                start(preferredPort)
                return
            } catch (e: Exception) {
                lastError = e
                // The previous instance may still be releasing the socket right after a
                // restart; retry briefly before settling for a random port.
                if (attempt < 7) Thread.sleep(400)
            }
        }
        appendLog("Port $preferredPort unavailable (${lastError?.message}); using a temporary port.")
        try {
            start(0)
        } catch (e2: Exception) {
            appendLog("Could not start transfer server: ${e2.message}")
        }
    }

    private fun applyEdgeToEdgeAndResponsiveSizing() {
        // Full-bleed technical canvas: no clock / battery / notification icons on top.
        WindowCompat.getInsetsController(window, window.decorView).apply {
            isAppearanceLightStatusBars = false
            isAppearanceLightNavigationBars = false
            hide(WindowInsetsCompat.Type.statusBars())
            systemBarsBehavior =
                androidx.core.view.WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }
        window.statusBarColor = android.graphics.Color.TRANSPARENT
        window.navigationBarColor = android.graphics.Color.TRANSPARENT

        val basePadding = resources.getDimensionPixelSize(R.dimen.page_padding)
        val topInsetBase = (20 * resources.displayMetrics.density).toInt()
        ViewCompat.setOnApplyWindowInsetsListener(binding.rootContainer) { _, insets ->
            val sys = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            val cutout = insets.getInsets(WindowInsetsCompat.Type.displayCutout())
            binding.mainContentColumn.setPadding(
                basePadding + sys.left,
                topInsetBase + cutout.top,
                basePadding + sys.right,
                basePadding
            )
            binding.bottomDock.setPadding(
                binding.bottomDock.paddingLeft,
                binding.bottomDock.paddingTop,
                binding.bottomDock.paddingRight,
                10.dp() + sys.bottom
            )
            binding.settingsSheet.setPadding(sys.left, 0, sys.right, sys.bottom)
            insets
        }

        // Constrain max width on large tablets/foldables so cards stay crisp and balanced
        val screenWidthDp = resources.configuration.screenWidthDp
        if (screenWidthDp >= 600) {
            val maxPx = resources.getDimensionPixelSize(R.dimen.content_max_width)
            val lp = binding.mainContentColumn.layoutParams as FrameLayout.LayoutParams
            lp.width = maxPx
            binding.mainContentColumn.layoutParams = lp
        }
    }

    private fun Int.dp(): Int = (this * resources.displayMetrics.density).toInt()

    private fun setupFluidAnimations() {
        FluidMotion.animateStaggeredEntrance(
            binding.cardHeader,
            binding.cardActiveDevices,
            binding.cardHotspotHost,
            binding.cardConnectWindows,
            binding.cardActivity
        )
        FluidMotion.applyAquaSpringTouch(
            binding.btnOpenSettings,
            binding.btnStartHotspot,
            binding.btnCopyPairing,
            binding.btnQueueForWindows,
            binding.btnScanWindowsQr,
            binding.btnPairWindows,
            binding.btnSendToWindows,
            binding.btnDownloadFromWindows,
            binding.btnSaveSettings,
            binding.btnFixBattery,
            binding.btnQuickReceive,
            binding.btnQuickSend
        )
        layoutDockPill()
    }

    /** The dock pill is exactly half of the inner capsule; sized once laid out. */
    private fun layoutDockPill() {
        binding.dockContainer.post {
            val inner = binding.dockContainer.width - binding.dockContainer.paddingLeft * 2
            if (inner <= 0) return@post
            val lp = binding.dockPill.layoutParams
            if (lp.width != inner / 2) {
                lp.width = inner / 2
                binding.dockPill.layoutParams = lp
            }
            binding.dockPill.translationX = if (dockAtSend) (inner / 2).toFloat() else 0f
        }
    }

    /** Glides the white pill between RECEIVE and SEND (~220ms, no overshoot). */
    private fun animateDock(send: Boolean, source: View) {
        FluidMotion.tapHaptic(source)
        if (dockAtSend == send) return
        dockAtSend = send
        val half = (binding.dockContainer.width - binding.dockContainer.paddingLeft * 2) / 2f
        FluidMotion.glidePill(
            binding.dockPill,
            if (send) 0f else half,
            if (send) half else 0f
        )
        binding.btnQuickReceive.setTextColor(
            if (send) getColor(R.color.text_secondary) else getColor(R.color.cta_text)
        )
        binding.btnQuickSend.setTextColor(
            if (send) getColor(R.color.cta_text) else getColor(R.color.text_secondary)
        )
    }

    /** The beacon only breathes while a transfer runs; idle costs zero frames. */
    private fun setPulseActive(active: Boolean) {
        if (active && pulseAnimator == null) {
            pulseAnimator = FluidMotion.startAquaPulse(binding.vAquaDot)
        } else if (!active) {
            pulseAnimator?.cancel()
            pulseAnimator = null
            binding.vAquaDot.alpha = 1f
        }
    }

    override fun onResume() {
        super.onResume()
        uiResumed = true
        installCancelHandler()
        refreshHealthBadges()
        layoutDockPill()
        if (!isTransferring && !binding.etWindowsHost.text.isNullOrBlank()) {
            verifyConnection(showToast = false)
        }
    }

    override fun onPause() {
        uiResumed = false
        // No animation runs while unfocused or below STARTED.
        setPulseActive(false)
        super.onPause()
    }

    private fun applySettingsToUi() {
        refreshPinLabels()
        binding.etWindowsPort.setText(appSettings.serverPort.toString())
        binding.btnSettingsBattery.text =
            "Battery Exemption Settings (${BatteryOptimizationHelper.getOemShortName()})"
        updateReceiveFolderLabel()
        if (appSettings.keepScreenOn) {
            window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        } else {
            window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        }
    }

    /** The server PIN rotates on every (re)start; every label must show the same current one. */
    private fun refreshPinLabels() {
        val subtitle = "${appSettings.deviceName} • DEVICE PIN: ${server.pin}"
        if (binding.tvHeaderSubtitle.text.toString() != subtitle) {
            binding.tvHeaderSubtitle.text = subtitle
        }
    }

    /** Shows the chosen save folder on the settings button. */
    private fun updateReceiveFolderLabel() {
        val text = if (appSettings.receiveTreeUri.isBlank()) {
            "Save folder: Downloads/AirBridge"
        } else {
            val docId = try {
                DocumentsContract.getTreeDocumentId(Uri.parse(appSettings.receiveTreeUri))
            } catch (_: Exception) {
                ""
            }
            val name = docId.substringAfter(':').substringAfterLast('/').ifBlank { "Selected folder" }
            "Save folder: $name"
        }
        runOnUiThread { binding.btnReceiveFolder.text = text }
    }

    /** Restores the last verified Windows PC so the app and share sheet are one-tap. */
    private fun prefillLastPeer() {
        val peer = lastPeerStore.load()
        if (peer == null) {
            updateConnectionUi(false, "No Windows PC selected",
                "Pick a device below or enter its IP, then tap Verify Connection.")
            return
        }
        binding.etWindowsHost.setText(peer.host)
        binding.etWindowsPort.setText(peer.port.toString())
        binding.etWindowsPin.setText(peer.pin)
        val label = peer.name.ifBlank { "Windows PC" }
        updateConnectionUi(null, "Not verified yet",
            "$label • ${peer.host}:${peer.port} — tap Verify Connection to test the link.")
    }

    private fun renderActiveDevices(devices: List<ActiveDevice>) {
        runOnUiThread {
            binding.tvActiveBadge.text = if (devices.size == 1) "1 Active" else "${devices.size} Active"
            binding.tvDiscoveryState.text = if (!appSettings.enableDiscovery) {
                "Discovery Off"
            } else if (devices.isEmpty()) {
                "Scanning Wi-Fi..."
            } else {
                "${devices.size} Online"
            }

            binding.llActiveDevicesList.removeAllViews()
            binding.tvNoActiveDevices.visibility = if (devices.isEmpty()) View.VISIBLE else View.GONE

            // Do not auto-target a discovered device: a spoofed beacon must never become
            // the transfer destination without an explicit user click. The one exception
            // is a PC the user already verified before: if its address changed, follow it
            // by name so reconnection needs no manual re-entry.
            val remembered = lastPeerStore.load()
            if (remembered != null && devices.isNotEmpty() && devices.none { it.ip == remembered.host }) {
                val sameName = devices.filter { it.name.equals(remembered.name, ignoreCase = true) }
                if (sameName.size == 1) {
                    val dev = sameName.first()
                    binding.etWindowsHost.setText(dev.ip)
                    binding.etWindowsPort.setText(dev.port.toString())
                    lastPeerStore.save(dev.ip, dev.port, remembered.pin, dev.name, remembered.token)
                    appendLog("'${dev.name}' moved to ${dev.ip}:${dev.port}; target updated.")
                }
            }

            val inflater = LayoutInflater.from(this)
            for (dev in devices) {
                val itemView = inflater.inflate(R.layout.item_active_device, binding.llActiveDevicesList, false)
                itemView.findViewById<TextView>(R.id.tvDeviceName).text = dev.name
                itemView.findViewById<TextView>(R.id.tvDeviceMeta).text = "${dev.platform} • ${dev.ip}:${dev.port} • ${dev.band}"
                itemView.findViewById<TextView>(R.id.tvDeviceStatus).apply {
                    text = dev.status
                    // The badge must match its own words: green when reachable, red when
                    // the device dropped off, neutral while unknown.
                    val s = dev.status.lowercase()
                    val (pill, fg) = when {
                        s.contains("online") || s.contains("paired") || s.contains("connect") ->
                            R.drawable.bg_pill_green to R.color.success
                        s.contains("transfer") ->
                            R.drawable.bg_pill_accent to R.color.accent_red
                        s.contains("offline") || s.contains("disconnect") || s.contains("fail") ->
                            R.drawable.bg_pill_accent to R.color.accent_red
                        else -> R.drawable.bg_pill_neutral to R.color.text_secondary
                    }
                    setBackgroundResource(pill)
                    setTextColor(ContextCompat.getColor(context, fg))
                    itemView.findViewById<View>(R.id.vDeviceDot).setBackgroundResource(
                        when (fg) {
                            R.color.success -> R.drawable.bg_dot_green
                            R.color.accent_red -> R.drawable.bg_dot_red
                            else -> R.drawable.bg_dot_neutral
                        }
                    )
                }
                val btnUse = itemView.findViewById<MaterialButton>(R.id.btnUseDevice)
                FluidMotion.applyAquaSpringTouch(btnUse)
                btnUse.setOnClickListener {
                    binding.etWindowsHost.setText(dev.ip)
                    binding.etWindowsPort.setText(dev.port.toString())
                    val pin = binding.etWindowsPin.text.toString().trim()
                    lastPeerStore.save(dev.ip, dev.port, pin, dev.name, client.trustToken)
                    if (dev.requirePin && pin.isEmpty()) {
                        // Do not let the 15 s auto-check fire a PIN-less request at a PC
                        // that needs one: ask for the PIN first.
                        appendLog("Selected '${dev.name}' (${dev.ip}:${dev.port}). Enter the PIN shown on the Windows app.")
                        updateConnectionUi(null, "Selected ${dev.name}",
                            "${dev.ip}:${dev.port} - enter the PIN shown on Windows.")
                        binding.etWindowsPin.requestFocus()
                        Toast.makeText(this, "Enter the PIN shown on Windows", Toast.LENGTH_SHORT).show()
                        return@setOnClickListener
                    }
                    appendLog(
                        if (dev.requirePin) "Selected '${dev.name}' (${dev.ip}:${dev.port}). Enter PIN if prompted."
                        else "Selected '${dev.name}' (${dev.ip}:${dev.port}) — direct transfer ready."
                    )
                    updateConnectionUi(null, "Selected ${dev.name}",
                        "${dev.ip}:${dev.port} — tap Verify Connection to test the link.")
                    Toast.makeText(this, "Selected ${dev.name}", Toast.LENGTH_SHORT).show()
                }
                binding.llActiveDevicesList.addView(itemView)
            }
        }
    }

    private fun setupClickListeners() {
        binding.btnOpenSettings.setOnClickListener {
            binding.etSetDeviceName.setText(appSettings.deviceName)
            binding.etSetPort.setText(appSettings.serverPort.toString())
            binding.swSetAutoTune.isChecked = appSettings.autoTune
            binding.etSetStreams.setText(appSettings.parallelStreams.toString())
            binding.etSetThresholdMb.setText(appSettings.parallelThresholdMb.toString())
            binding.swSetDiscovery.isChecked = appSettings.enableDiscovery
            binding.swSetWeakSignal.isChecked = appSettings.weakSignalAlert
            binding.swSetRequirePin.isChecked = appSettings.requirePin
            binding.swSetKeepScreenOn.isChecked = appSettings.keepScreenOn
            FluidMotion.openFluidSheet(binding.settingsOverlay, binding.settingsScrim, binding.settingsSheet)
        }

        binding.btnCloseSettings.setOnClickListener {
            FluidMotion.closeFluidSheet(binding.settingsOverlay, binding.settingsScrim, binding.settingsSheet)
        }
        binding.settingsScrim.setOnClickListener {
            FluidMotion.closeFluidSheet(binding.settingsOverlay, binding.settingsScrim, binding.settingsSheet)
        }

        binding.btnSettingsBattery.setOnClickListener {
            openBatteryExemption()
        }

        binding.swSetAutoTune.setOnCheckedChangeListener { _, checked ->
            // Fields stay editable: checking auto-tune snaps them to the measured-best values.
            if (checked) {
                binding.etSetStreams.setText("4")
                binding.etSetThresholdMb.setText("4")
            }
        }

        binding.btnSaveSettings.setOnClickListener {            val newName = binding.etSetDeviceName.text.toString().trim().ifBlank { Build.MODEL ?: "Android" }
            val newPort = binding.etSetPort.text.toString().toIntOrNull()?.coerceIn(1024, 65535) ?: 57890
            val autoRequested = binding.swSetAutoTune.isChecked
            val newStreams = binding.etSetStreams.text.toString().toIntOrNull()?.coerceIn(1, 8) ?: 4
            val newThreshold = binding.etSetThresholdMb.text.toString().toIntOrNull()?.coerceIn(1, 128) ?: 4
            // Typing your own turbo values means you no longer want auto-tune.
            val autoTune = autoRequested && newStreams == 4 && newThreshold == 4

            val portChanged = newPort != appSettings.serverPort
            appSettings = AppSettings(
                deviceName = newName,
                serverPort = newPort,
                parallelStreams = newStreams,
                parallelThresholdMb = newThreshold,
                weakSignalAlert = binding.swSetWeakSignal.isChecked,
                enableDiscovery = binding.swSetDiscovery.isChecked,
                requirePin = binding.swSetRequirePin.isChecked,
                keepScreenOn = binding.swSetKeepScreenOn.isChecked,
                receiveTreeUri = appSettings.receiveTreeUri,
                autoTune = autoTune
            )
            settingsRepo.save(appSettings)

            server.deviceName = appSettings.deviceName
            server.requirePin = appSettings.requirePin
            client.parallelStreams = appSettings.parallelStreams
            client.parallelThresholdBytes = appSettings.parallelThresholdMb * 1024L * 1024L
            discovery.isEnabled = appSettings.enableDiscovery

            if (portChanged) {
                server.startWithFallback(appSettings.serverPort)
            }
            applySettingsToUi()
            appendLog("Settings saved (${appSettings.deviceName}, ${appSettings.parallelStreams}x streams, port ${appSettings.serverPort}).")
            FluidMotion.closeFluidSheet(binding.settingsOverlay, binding.settingsScrim, binding.settingsSheet)
        }

        binding.btnFixBattery.setOnClickListener { openBatteryExemption() }
        binding.tvReadinessSummary.setOnClickListener { toggleReadinessDetails() }
        binding.btnFixFileAccess.setOnClickListener { openFileAccessSettings() }

        binding.btnReceiveFolder.setOnClickListener {
            val current = appSettings.receiveTreeUri.takeIf { it.isNotBlank() }?.let { Uri.parse(it) }
            receiveFolderLauncher.launch(current)
        }
        binding.btnReceiveFolderReset.setOnClickListener {
            appSettings = appSettings.copy(receiveTreeUri = "")
            settingsRepo.save(appSettings)
            updateReceiveFolderLabel()
            appendLog("Save folder reset to Downloads/AirBridge.")
        }

        binding.btnVerifyConnection.setOnClickListener { verifyConnection(showToast = true) }
        binding.btnForgetPeer.setOnClickListener { forgetPeer() }

        binding.btnCancelTransfer.setOnClickListener {
            appendLog("Cancelling transfer...")
            TransferControl.cancelActive()
        }

        // Bottom action dock: Send opens the file picker, Receive jumps to the pairing card.
        binding.btnQuickSend.setOnClickListener {
            animateDock(send = true, source = binding.btnQuickSend)
            pickFilesToSendLauncher.launch(arrayOf("*/*"))
        }
        binding.btnQuickReceive.setOnClickListener {
            animateDock(send = false, source = binding.btnQuickReceive)
            binding.mainScroll.smoothScrollTo(0, binding.cardHotspotHost.top)
        }

        // A target change must reset the auto-check backoff so a corrected IP/PIN retries.
        binding.etWindowsHost.doAfterTextChanged { consecutiveConnFailures = 0 }
        binding.etWindowsPort.doAfterTextChanged { consecutiveConnFailures = 0 }
        binding.etWindowsPin.doAfterTextChanged { consecutiveConnFailures = 0 }

        binding.btnStartHotspot.setOnClickListener {
            TransferForegroundService.start(this, "AirBridge Hotspot", "Waiting for Windows laptop...")
            hotspotManager.startLocalHotspot { result ->
                when (result) {
                    is HotspotStartResult.Started -> {
                        val signal = signalMonitor.readCurrentSignal()
                        val payload = PairingPayload(
                            ssid = result.ssid,
                            password = result.password,
                            host = result.hostIp,
                            port = server.port,
                            pin = server.pin,
                            band = signal.band,
                            device = appSettings.deviceName
                        )
                        val json = payload.toJson()
                        currentHotspotPayloadJson = json
                        binding.ivHotspotQr.setImageBitmap(QrCodeHelper.generateBitmap(json))
                        binding.llHotspotInfo.visibility = View.VISIBLE
                        binding.btnCopyPairing.visibility = View.VISIBLE
                        binding.tvHotspotDetails.text =
                            "SSID: ${result.ssid}\nPass: ${result.password}\nIP: ${result.hostIp}:${server.port} | HOTSPOT PIN: ${server.pin}"
                        appendLog("LocalOnlyHotspot started (${result.ssid}).")
                    }

                    is HotspotStartResult.PermissionMissing -> {
                        permissionLauncher.launch(result.permissions.toTypedArray())
                    }

                    HotspotStartResult.LocationDisabled -> {
                        AlertDialog.Builder(this)
                            .setTitle("Location Required for Local Hotspot")
                            .setMessage("Android requires Location services ON to start a LocalOnlyHotspot. Enable Location now, or turn on your regular Portable Hotspot manually.")
                            .setPositiveButton("Enable Location") { _, _ ->
                                startActivity(hotspotManager.createLocationSettingsIntent())
                            }
                            .setNeutralButton("Use Manual Hotspot") { _, _ ->
                                startActivity(hotspotManager.createManualHotspotSettingsIntent())
                            }
                            .setNegativeButton("Cancel", null)
                            .show()
                    }

                    is HotspotStartResult.Failed -> {
                        appendLog("Hotspot warning: ${result.reason}")
                        AlertDialog.Builder(this)
                            .setTitle("Use Manual Hotspot Fallback")
                            .setMessage("${result.reason}\n\nTip: In your phone's Hotspot settings, you can also select 2.4 GHz if 5 GHz drops through walls.")
                            .setPositiveButton("Open Hotspot Settings") { _, _ ->
                                startActivity(hotspotManager.createManualHotspotSettingsIntent())
                            }
                            .setNegativeButton("OK", null)
                            .show()
                    }
                }
            }
        }

        binding.btnCopyPairing.setOnClickListener {
            val payload = currentHotspotPayloadJson ?: run {
                val ip = hotspotManager.findLocalHotspotOrLanIp() ?: "192.168.43.1"
                PairingPayload(host = ip, port = server.port, pin = server.pin, device = appSettings.deviceName).toJson()
            }
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            cm.setPrimaryClip(ClipData.newPlainText("AirBridge Pairing", payload))
            Toast.makeText(this, "Pairing payload copied", Toast.LENGTH_SHORT).show()
        }

        binding.btnScanWindowsQr.setOnClickListener {
            val opts = ScanOptions().apply {
                setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                setPrompt("Scan the QR code on AirBridge Windows")
                setBeepEnabled(false)
            }
            qrScanLauncher.launch(opts)
        }

        binding.btnPairWindows.setOnClickListener {
            val host = binding.etWindowsHost.text.toString().trim()
            val port = binding.etWindowsPort.text.toString().toIntOrNull() ?: 57890
            val pin = binding.etWindowsPin.text.toString().trim()
            if (host.isBlank()) {
                Toast.makeText(this, "Select an Active Device or enter Windows IP first", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            lifecycleScope.launch {
                try {
                    val info = client.pair(host, port, pin)
                    val devName = info.optString("device", host)
                    val band = info.optString("band", "Wi-Fi")
                    discovery.registerPeerActivity(host, devName, info.optString("platform", "Windows"), port, band, "Paired")
                    lastPeerStore.save(host, port, pin, devName, client.trustToken)
                    appendLog("Paired with $devName ($band)")
                    updateConnectionUi(true, "Connected to $devName",
                        "$host:$port • $band • verified just now")
                } catch (e: Exception) {
                    val msg = if (e.message?.contains("401") == true && pin.isBlank()) {
                        "Windows requires a PIN — enter it or turn off 'Require 6-digit Pairing PIN' in Windows Settings."
                    } else e.message
                    appendLog("Pair failed: $msg")
                    updateConnectionUi(false, "Connection failed", "$host:$port • $msg")
                }
            }
        }

        binding.btnSendToWindows.setOnClickListener {
            pickFilesToSendLauncher.launch(arrayOf("*/*"))
        }

        binding.btnQueueForWindows.setOnClickListener {
            pickFilesToShareLauncher.launch(arrayOf("*/*"))
        }

        binding.btnDownloadFromWindows.setOnClickListener {
            val host = binding.etWindowsHost.text.toString().trim()
            val port = binding.etWindowsPort.text.toString().toIntOrNull() ?: 57890
            val pin = binding.etWindowsPin.text.toString().trim()
            if (host.isBlank()) {
                Toast.makeText(this, "Select an Active Device or enter Windows IP first", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            val job = lifecycleScope.launch {
                isTransferring = true
                binding.btnCancelTransfer.visibility = View.VISIBLE
            binding.btnCancelTransfer.isEnabled = true
                TransferForegroundService.start(this@MainActivity, "Receiving from Windows", "Fetching file list...")
                try {
                    val files = client.listRemoteFiles(host, port, pin)
                    if (files.isEmpty()) {
                        appendLog("No files queued on Windows.")
                    } else {
                        files.forEach { entry ->
                            client.downloadRemoteFile(host, port, pin, entry)
                        }
                        lastPeerStore.save(host, port, pin, lastPeerStore.load()?.name ?: host, client.trustToken)
                        appendLog("Downloaded ${files.size} file(s) to Downloads/AirBridge.")
                    }
                } catch (e: CancellationException) {
                    appendLog("Transfer cancelled.")
                    throw e
                } catch (e: Exception) {
                    val msg = if (e.message?.contains("401") == true && pin.isBlank()) {
                        "Windows requires a PIN — enter it or turn off 'Require 6-digit Pairing PIN' in Windows Settings."
                    } else e.message
                    appendLog("Download error: $msg")
                } finally {
                    isTransferring = false
                    binding.btnCancelTransfer.isEnabled = false
                    updateReadyNotification()
                }
            }
            attachCancelHandler(job)
        }
    }

    private fun openBatteryExemption() {
        try {
            startActivity(BatteryOptimizationHelper.createExemptionIntent(this))
        } catch (_: Exception) {
            AlertDialog.Builder(this)
                .setTitle("Battery Optimization")
                .setMessage(BatteryOptimizationHelper.getOemBatteryGuidance())
                .setPositiveButton("OK", null)
                .show()
        }
    }

    private fun requestStartupPermissions() {
        val reqs = hotspotManager.getRequiredHotspotPermissions().toMutableList()
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.P &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED
        ) {
            // Android 8/9 write received files directly to public Downloads.
            reqs += Manifest.permission.WRITE_EXTERNAL_STORAGE
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            reqs += Manifest.permission.POST_NOTIFICATIONS
        }

        // Ask for the storage/media permissions at least once: an OEM skin otherwise keeps
        // the "Files" toggle out of Settings → App info → Permissions entirely.
        reqs += pendingStoragePermissions()

        if (reqs.isNotEmpty()) {
            permissionLauncher.launch(reqs.toTypedArray())
        }
    }

    private fun refreshHealthBadges() {
        val batteryExempt = BatteryOptimizationHelper.isIgnoringBatteryOptimizations(this)
        binding.tvBatteryStatus.text = if (batteryExempt) {
            "Battery: Unrestricted ✓"
        } else {
            "Battery: Optimized (Tap Allow for screen-off transfers)"
        }
        binding.btnFixBattery.visibility = if (batteryExempt) View.GONE else View.VISIBLE

        val locOn = hotspotManager.isLocationEnabled()
        binding.tvLocationStatus.text = if (locOn) "Location: ON ✓" else "Location: OFF (needed for pre-13 hotspot)"

        val fileAccess = hasFullFileAccess()
        binding.tvFileAccessStatus.text = when {
            fileAccess -> "Files: All accessible ✓"
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.R ->
                "Files: Limited (Allow → \"All files access\", or App info → Permissions)"
            else -> "Files: Limited (Allow, then App info → Permissions → Files)"
        }
        binding.btnFixFileAccess.visibility = if (fileAccess) View.GONE else View.VISIBLE

        // One compact pill when everything is healthy; the detailed rows expand
        // automatically only when a permission still needs action.
        val allHealthy = locOn && batteryExempt && fileAccess
        binding.tvReadinessSummary.visibility = if (allHealthy) View.VISIBLE else View.GONE
        val detailVisibility = if (allHealthy) View.GONE else View.VISIBLE
        binding.tvLocationStatus.visibility = detailVisibility
        binding.llBatteryRow.visibility = detailVisibility
        binding.llFileAccessRow.visibility = detailVisibility
    }

    /** Tapping the summary expands the detailed permission rows (and back). */
    private fun toggleReadinessDetails() {
        val show = binding.tvLocationStatus.visibility != View.VISIBLE
        val v = if (show) View.VISIBLE else View.GONE
        binding.tvLocationStatus.visibility = v
        binding.llBatteryRow.visibility = v
        binding.llFileAccessRow.visibility = v
    }


    /** True when shared files can be opened even without a grant from the sending app. */
    private fun hasFullFileAccess(): Boolean =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            Environment.isExternalStorageManager()
        } else {
            ContextCompat.checkSelfPermission(this, Manifest.permission.READ_EXTERNAL_STORAGE) ==
                PackageManager.PERMISSION_GRANTED
        }

    /**
     * Sends the user somewhere they can actually flip a switch: Android 11+ opens the
     * "All files access" page for this package, older releases ask for the runtime
     * storage permission that App info lists under Permissions.
     */
    private fun openFileAccessSettings() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            try {
                startActivity(
                    Intent(
                        Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION,
                        Uri.parse("package:$packageName")
                    )
                )
                return
            } catch (_: Exception) {
            }
            try {
                startActivity(Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION))
                return
            } catch (_: Exception) {
            }
        }
        requestStoragePermissions()
    }

    /** The runtime storage permissions that App info shows as an Allowed/Not-allowed toggle. */
    private fun pendingStoragePermissions(): List<String> {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            return listOf(
                Manifest.permission.READ_MEDIA_IMAGES,
                Manifest.permission.READ_MEDIA_VIDEO,
                Manifest.permission.READ_MEDIA_AUDIO
            ).filter {
                ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED
            }
        }
        return listOf(Manifest.permission.READ_EXTERNAL_STORAGE).filter {
            ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED
        }
    }

    private fun requestStoragePermissions() {
        val reqs = pendingStoragePermissions()
        if (reqs.isNotEmpty()) permissionLauncher.launch(reqs.toTypedArray())
    }

    private fun startSignalPolling() {
        lifecycleScope.launch {
            while (isActive) {
                val snap = signalMonitor.readCurrentSignal()
                val localIp = hotspotManager.findLocalHotspotOrLanIp() ?: "--"
                // Keep the header in sync: the PIN rotates whenever the server restarts.
                refreshPinLabels()
                val pinLabel = if (appSettings.requirePin) "HOTSPOT PIN: ${server.pin}" else "Direct (No PIN)"
                binding.tvSignalStatus.text = if (snap.isHotspotApMode) {
                    "Hotspot / Direct • IP: $localIp:${server.port} • $pinLabel"
                } else {
                    "${snap.band} • ${snap.rssiDbm} dBm • ${snap.linkSpeedMbps} Mbps | IP: $localIp • $pinLabel"
                }
                binding.cardSignalWarning.visibility =
                    if (appSettings.weakSignalAlert && snap.isWeakFiveGhz) View.VISIBLE else View.GONE

                // Re-verify the link every 15 s, but stop after repeated failures to avoid
                // burning PIN attempts (the PC locks out after 5 wrong tries).
                if (!isTransferring && !connCheckRunning && consecutiveConnFailures < 2 &&
                    System.currentTimeMillis() - lastConnCheckMs >= 15_000
                ) {
                    verifyConnection(showToast = false)
                }
                delay(2000)
            }
        }
    }

    /**
     * The PC just proved it can reach us; try the reverse direction too. Uses the
     * remembered PIN when there is one, otherwise only our trust token (an empty PIN
     * never counts as an attempt). At most once per 20 s.
     */
    private fun maybeReverseConnect(ip: String, name: String) {
        if (lastConnOk == true || connCheckRunning || isTransferring) return
        val now = System.currentTimeMillis()
        if (now - lastReverseProbeMs < 20_000) return
        lastReverseProbeMs = now
        lifecycleScope.launch {
            // Give the PC a moment to store the trust offer from the response it just sent.
            delay(2000)
            if (lastConnOk == true || connCheckRunning || isTransferring) return@launch
            // Never hijack a target the user picked for another device.
            val current = binding.etWindowsHost.text.toString().trim()
            if (current.isNotEmpty() && !current.equals(ip, ignoreCase = true)) return@launch
            val peer = lastPeerStore.load()
            if (peer != null && !peer.host.equals(ip, ignoreCase = true)) return@launch
            binding.etWindowsHost.setText(ip)
            binding.etWindowsPort.setText((peer?.port ?: 57890).toString())
            binding.etWindowsPin.setText(peer?.pin.orEmpty())
            appendLog("'${name.ifBlank { ip }}' connected to this phone; checking the reverse link automatically...")
            verifyConnection(showToast = false)
        }
    }

    /** Real HTTP round-trip to the PC, so "connected" means verified rather than nearby. */
    private fun verifyConnection(showToast: Boolean) {        if (connCheckRunning) return
        val host = binding.etWindowsHost.text.toString().trim()
        val port = binding.etWindowsPort.text.toString().toIntOrNull()?.coerceIn(1, 65535) ?: 57890
        val pin = binding.etWindowsPin.text.toString().trim()

        if (host.isEmpty()) {
            updateConnectionUi(false, "No Windows PC selected",
                "Pick a device below or enter its IP first.")
            if (showToast) {
                Toast.makeText(this, "Select or enter a Windows PC first", Toast.LENGTH_SHORT).show()
            }
            return
        }

        connCheckRunning = true
        lastConnCheckMs = System.currentTimeMillis()
        if (showToast || lastConnOk != true) {
            updateConnectionUi(null, "Checking ${if (showToast) host else "link"}...", "$host:$port")
        }

        lifecycleScope.launch {
            val startedNs = System.nanoTime()
            try {
                val info = client.pair(host, port, pin)
                val ms = (System.nanoTime() - startedNs) / 1_000_000
                val name = info.optString("device", host)
                val platform = info.optString("platform", "Windows")
                val band = info.optString("band", "Wi-Fi")
                discovery.registerPeerActivity(host, name, platform, port, band, "Connected")
                lastPeerStore.save(host, port, pin, name, client.trustToken)
                // The PC offered its token over this authenticated link: remember it so the
                // PC can connect back to this phone without the rotating PIN.
                client.trustOffer?.let { offer ->
                    server.trustPeerToken(offer, name)
                    client.trustOffer = null
                }
                updateConnectionUi(true, "Connected to $name", "$host:$port • $band • $ms ms")
                binding.tvConnLatency.text = "$ms ms"
                if (lastConnOk != true || showToast) {
                    appendLog("Connection verified with $name ($host:$port, $ms ms).")
                }
                lastConnOk = true
                consecutiveConnFailures = 0
                if (showToast) {
                    Toast.makeText(this@MainActivity, "Connected to $name ✓", Toast.LENGTH_SHORT).show()
                }
            } catch (e: Exception) {
                val code = Regex("HTTP (\\d{3})").find(e.message.orEmpty())?.groupValues?.get(1)
                val msg = when {
                    code == "401" && pin.isEmpty() ->
                        "PIN required — enter the 6-digit PIN shown on Windows."
                    code == "401" ->
                        "PIN rejected — it changes when the PC restarts. Enter the current PIN shown on Windows."
                    code == "429" ->
                        "PC temporarily locked after wrong PIN attempts. Wait a few minutes, then enter the current PIN."
                    else -> e.message ?: "Unreachable."
                }
                updateConnectionUi(false, "Not connected", "$host:$port • $msg")
                binding.tvConnLatency.text = ""
                if (lastConnOk == true || showToast) {
                    appendLog("Connection check failed: $msg")
                }
                lastConnOk = false
                // Never auto-retry a rejected PIN: the PC locks out after 5 wrong attempts.
                if (code == "401" || code == "429") {
                    consecutiveConnFailures = 2
                    if (code == "401" && pin.isNotEmpty()) {
                        // Drop the rejected PIN so it can never be retried automatically.
                        lastPeerStore.save(host, port, "", lastPeerStore.load()?.name ?: host, client.trustToken)
                    }
                } else {
                    consecutiveConnFailures += 1
                }
                if (showToast) {
                    Toast.makeText(this@MainActivity, msg, Toast.LENGTH_LONG).show()
                }
            } finally {
                connCheckRunning = false
            }
        }
    }

    private fun updateConnectionUi(ok: Boolean?, state: String, detail: String) {
        runOnUiThread {
            binding.tvConnState.text = state
            binding.tvConnDetail.text = detail
            binding.vConnStatusDot.setBackgroundResource(
                when (ok) {
                    true -> R.drawable.bg_dot_green
                    false -> R.drawable.bg_dot_red
                    else -> R.drawable.bg_dot_neutral
                }
            )
        }
    }

    /** Downgrades the transfer notification back to the idle "ready to receive" state. */
    private fun updateReadyNotification() {
        if (cancelRequested) {
            // The user stopped the transfer; don't pop the idle notification right back.
            cancelRequested = false
            TransferForegroundService.stop(this)
            return
        }
        if (server.isRunning) {
            TransferForegroundService.start(
                this,
                "AirBridge ready",
                "Open on your PC to send files to this phone."
            )
        } else {
            TransferForegroundService.stop(this)
        }
    }

    /** Makes the in-app Cancel button and the notification Stop action abort this job. */
    private fun attachCancelHandler(job: Job) {
        activeTransferJob = job
        job.invokeOnCompletion { activeTransferJob = null }
    }

    /** Cancel action shared by the button and the notification (sends and receives). */
    private fun installCancelHandler() {
        TransferControl.setHandler {
            activeTransferJob?.cancel()
            client.cancelActiveTransfers()
            server.cancelActiveTransfers()
        }
    }

    /** Drops the remembered PC and revokes trust on both sides when the peer is reachable. */
    private fun forgetPeer() {
        val peer = lastPeerStore.load()
        if (peer != null && peer.token.isNotBlank()) {
            lifecycleScope.launch {
                try {
                    client.revokeTrust(peer.host, peer.port, peer.token)
                } catch (_: Exception) {
                }
            }
        }
        // Forget is mutual: also drop the PC from this phone's trust store, otherwise
        // the PC could still connect back without the PIN.
        server.forgetPeer(peer?.host.orEmpty(), peer?.name.orEmpty())
        lastPeerStore.clear()
        client.trustToken = LastPeerStore.newTrustToken()
        binding.etWindowsHost.setText("")
        binding.etWindowsPin.setText("")
        binding.tvConnLatency.text = ""
        consecutiveConnFailures = 0
        lastConnOk = null
        updateConnectionUi(null, "No Windows PC selected",
            "Pick a device below or enter its IP, then tap Verify Connection.")
        appendLog("Forgot the remembered Windows PC.")
    }

    private fun handleTransferProgress(progress: TransferProgress) {
        val active = !progress.completed && progress.error == null
        runOnUiThread {
            setPulseActive(active && uiResumed)
            FluidMotion.animateProgressSmooth(binding.progressTransfer, progress.percent)
            binding.tvProgressLabel.text = when {
                progress.completed ->
                    if (progress.speedMBps > 0.1)
                        "Done ✓ ${progress.fileName} • ${"%.1f".format(progress.speedMBps)} MB/s"
                    else
                        "Done ✓ ${progress.fileName}"
                progress.error != null ->
                    "Failed: ${progress.fileName} • ${progress.error}"
                progress.direction == "VERIFY" ->
                    "Verifying SHA-256: ${progress.fileName} • almost done"
                else ->
                    "${progress.direction}: ${progress.fileName} (${progress.percent}%) • ${"%.1f".format(progress.speedMBps)} MB/s"
            }
            // The cancel affordance only makes sense while something is running.
            binding.btnCancelTransfer.visibility = if (active) View.VISIBLE else View.GONE
            binding.btnCancelTransfer.isEnabled = active
        }
        TransferForegroundService.updateProgress(
            this,
            if (progress.completed) "Done ✓ ${progress.fileName}" else "${progress.direction}: ${progress.fileName}",
            if (progress.error != null) progress.error!!
            else "${progress.percent}% • ${"%.1f".format(progress.speedMBps)} MB/s",
            progress.percent
        )
        // Inbound transfers have no launcher job to restore the idle notification.
        if ((progress.completed || progress.error != null) && activeTransferJob == null) {
            updateReadyNotification()
        }
    }

    /**
     * Telemetry entries carry a color-coded level badge so the feed reads like a
     * log stream ([INFO] muted, [OK] green, [NET] blue-gray, [ERR] red).
     */
    private fun appendLog(msg: String) {
        runOnUiThread {
            val level = when {
                msg.contains("error", true) || msg.contains("failed", true) ||
                    msg.contains("could not", true) || msg.contains("rejected", true) -> "ERR"
                msg.contains("verified", true) || msg.contains("received", true) ||
                    msg.contains("uploaded", true) || msg.contains("sent", true) ||
                    msg.contains("done", true) || msg.contains("saved", true) ||
                    msg.contains("started", true) -> "OK"
                msg.contains("listening", true) || msg.contains("link", true) ||
                    msg.contains("connect", true) || msg.contains("wi-fi", true) ||
                    msg.contains("hotspot", true) || msg.contains("discover", true) -> "NET"
                else -> "INFO"
            }
            val colorRes = when (level) {
                "ERR" -> R.color.accent_red
                "OK" -> R.color.success
                "NET" -> R.color.text_secondary
                else -> R.color.text_muted
            }
            val tag = "[$level] "
            val line = SpannableString(tag + msg + "\n")
            line.setSpan(
                ForegroundColorSpan(ContextCompat.getColor(this, colorRes)),
                0, tag.length, Spannable.SPAN_EXCLUSIVE_EXCLUSIVE
            )
            binding.tvLog.append(line)
        }
    }

    override fun onDestroy() {
        pulseAnimator?.cancel()
        discovery.stop()
        hotspotManager.stopLocalHotspot()
        server.stop()
        TransferForegroundService.stop(this)
        super.onDestroy()
    }
}
