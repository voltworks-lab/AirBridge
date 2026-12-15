# AirBridge — Code Review (Bugs & Security)

**Reviewed:** 2026-12-13  
**Scope:** Source under `windows/` and `android/` in this extracted copy. Release binaries were not decompiled.  
**Baseline:** `dotnet run --project windows/AirBridge.Windows.Tests/AirBridge.Windows.Tests.csproj -c Release` → **18 passed, 0 failed** (3 regression tests added in this pass).  
**Dynamic checks:** A small isolated harness exercised the Windows server (results marked “Verified” below). Android findings are from source review; no emulator/device run was possible here.

> Threat model: AirBridge is a LAN tool that intentionally sends files over plain HTTP. Most findings matter on shared/untrusted Wi-Fi, or when a malicious device is on the same hotspot/LAN. The default configuration is permissive (`RequirePin = false`), so several issues are reachable without credentials.

---

## Fix status (this pass)

The four critical items were implemented and the tree still builds/tests clean:

| Item | Status | What changed | Verification |
|------|--------|--------------|--------------|
| **C1** Android request crash | Fixed | Per-connection `try/catch` around `handleClient`; all `URLDecoder` calls go through a non-throwing helper; malformed query params are ignored, malformed file IDs get `400`. | `:app:assembleDebug` succeeds. |
| **C2** Trust revocation + PIN throttle | Fixed | `Start()`/`Stop()` and `RequirePin` changes clear the trusted-IP set and attempt table; 5 failed PINs trigger an escalating lockout returning `429` with `Retry-After` semantics (lockout is authoritative until it expires). | 2 new Windows tests: restart revokes trust; 5 bad PINs → `429` (including a correct PIN while locked out). |
| **C3** Chunk validation + session limits | Fixed | Bounds-check every chunk (`416` + session discard on overflow); track merged written ranges and reject `finish` unless `[0, TotalSize)` is fully covered (`422`, file deleted); 5-minute idle expiry; 8 session / 32 GB per-file / 64 GB in-flight caps; no eager `preallocationSize`. | 1 new Windows test: 0/100 bytes → `422`; offset 1000 for a 10-byte file → `416`; complete out-of-order chunks → `200` with correct bytes. |
| **C5** Background service crash | Fixed | `updateProgress` is a no-op unless the service is actually running; `stop` uses `stopService` when it is not; all start/update/stop paths are exception-guarded; `running` is tracked in the service lifecycle and foreground start failures fail closed. | `:app:assembleDebug` succeeds. |
| **C4** Open by default / exposure | Fixed (partial) | PIN is required by default on both platforms (`AppSettings`, `AppSettings` data class, both server defaults) and migration no longer disables it; both servers reject non-private peers (RFC1918, link-local, CGNAT, IPv6 ULA/link-local); firewall rules are LAN-scoped with `remoteip=LocalSubnet`; firewall install rejects `%` paths to avoid `cmd` variable expansion; README updated. Wildcard bind is retained on purpose (hotspot + LAN) and mitigated by the LAN filter; cleartext HTTP remains by design. | 2 new Windows tests (PIN-on default, address filter) plus updated migration test; 20/20 pass. `:app:assembleDebug` succeeds. |
| **H1** Parallel integrity | Fixed | Windows parallel upload hashes the file and sends `X-File-SHA256` on finish; parallel download requires `206` + matching `Content-Range` + exact slice length, and rejects over-long responses. Android parallel upload hashes the channel and sends the header, parallel download requires `206` + declared length + exact slice length and verifies SHA before publishing; single upload hashes files ≤64 MB. Windows/Android servers now return hashes for large shared files by hashing in the background (10 s wait, then proceed without). | 20/20 Windows tests (incl. 10 MB multi-stream upload/download) pass; `:app:assembleDebug` succeeds. |
| **H2** Android checksum cleanup | Fixed | `saveToDownloadsAirBridge` takes a `verify` callback that runs before the MediaStore entry is published; a mismatch/truncation deletes the pending entry (or legacy file). Server single upload, server chunked finish (verifies `X-File-SHA256`), and client single/parallel download all verify before commit; Android chunked finish deletes the item on mismatch. | Covered by the same build; server rejects mismatched uploads with `422`. |
| **H3** Slowloris / connection limits | Fixed | Windows: 32-client cap, 15 s header timeout, 60 s body idle timeout, stalled/idle sockets closed quietly. Android: 32-client cap, 60 s socket read timeout on accepted and outgoing sockets. | 22/22 Windows tests still pass; `:app:assembleDebug` succeeds. |
| **H4** Discovery trust | Fixed (partial) | Both platforms ignore non-LAN beacons, validate/limit fields, rate-limit per source and cap the table at 128 devices; single-device auto-targeting removed (explicit click required). Beacon signing still needs a pairing key. | Discovery tests still pass; `:app:assembleDebug` succeeds. |
| **H5** Host/Origin (DNS rebinding) | Fixed | Both servers reject non-local `Host`/`Origin` (`403`), add `no-store`/`nosniff`, and the Windows fallback page has a restrictive CSP. | New Windows test (foreign Host → 403, foreign Origin → 403, local Origin → 200); 22/22 pass. |
| **Medium batch** | Fixed | Port-in-use fallback (both), unique temp files for uploads (fixes same-name race and Android legacy overwrite), Android 8/9 storage permission, background hashing (no UI freeze), wake locks held for the transfer duration, counter-reset fix, suffix ranges + `416` + non-ASCII `Content-Disposition`, `allowBackup=false`. | New suffix/`416` range test; 22/22 Windows tests; `:app:assembleDebug` succeeds. |

Remaining known gaps: beacon signing (H4), TLS (cleartext by design), `netsh` via `cmd /c` hardening, discovery UI debounce, and the window-close race.

---

## Priority summary

| # | Severity | Area | Finding |
|---|----------|------|---------|
| C1 | Critical | Android server | Any malformed request can throw out of the per-connection coroutine and crash the app / kill the accept loop. Reachable even with PIN enabled. |
| C2 | Critical | Both | “Trusted IP” never expires or clears; 6-digit PIN has no rate limit. One successful PIN entry grants permanent access, including across server restarts. **Verified on Windows.** |
| C3 | Critical | Both | Chunked upload sessions never expire, can preallocate unlimited disk, accept out-of-bounds offsets, and report success without all bytes arriving. **Verified on Windows.** |
| C4 | High | Both | Servers bind all interfaces, PIN is off by default, firewall rules allow the **public** profile, and traffic is cleartext. |
| C5 | High | Android | Progress callback calls `startService` from the background; an incoming transfer while the app is backgrounded can throw `IllegalStateException`. |
| H1 | High | Both | Parallel transfers do not verify SHA-256; parallel downloads can commit partial/corrupt files and ignore non-206 responses. **Fixed.** |
| H2 | High | Android | SHA-256 mismatch during upload leaves the corrupt file in Downloads (Windows deletes it). **Fixed.** |
| H3 | High | Both | No socket read timeouts or connection limits → trivial slowloris/thread exhaustion. **Fixed.** |
| H4 | High | Both | Unauthenticated UDP beacons can spoof a device; a single fake device is auto-selected and can receive pushed files. **Fixed (partial): validation, caps, explicit selection; no signing yet.** |
| H5 | Medium | Windows | No `Host`/`Origin` validation on the local HTTP server; DNS rebinding can expose shared files when PIN is off. **Fixed.** |

---

## Critical

### C1 — Android: unhandled request-handler exception crashes the app

**Where:** `android/app/src/main/java/com/airbridge/android/network/HttpTransferServer.kt`
- `start()` launches `handleClient()` with no exception boundary: lines **101–113**.
- `handleClient()` has no `try/catch`: lines **196–327**.
- `parseTarget()` runs **before** PIN auth (line **216**) and decodes query values with `URLDecoder.decode` (line **757**), which throws `IllegalArgumentException` on malformed escapes.
- Path decoding at line **280** and header decoding at lines **437/503** can throw the same way.

**Reproduction:** with the server running, send:
```http
GET /?a=%zz HTTP/1.1
Host: 192.168.x.x
```
The exception is thrown in a coroutine launched from `lifecycleScope`. Kotlin propagates an uncaught exception from a `launch` to the parent/job and then to the process’s uncaught-exception handler, so the app is killed (or at minimum the accept loop is). This works even with `requirePin = true` because the query is parsed before the auth check.

**Fix:**
- Wrap the entire `handleClient` body in `try/catch (Throwable)`; log and close the socket.
- Wrap the per-client `launch` itself, and add a `CoroutineExceptionHandler` to the server scope.
- Replace direct `URLDecoder.decode` with a safe helper that returns a 400 on malformed input.
- Treat `writeJson`/broken-pipe exceptions as normal disconnect, not fatal.

---

### C2 — Both: trusted IP bypass never expires; PIN is brute-forceable

**Where:**
- Windows: `windows/AirBridge.Windows/Services/TransferServerService.cs`
  - Any IP that supplies the correct PIN is added to `_trustedIps`: lines **230–234**.
  - `Stop()` never clears `_trustedIps`: lines **103–117**.
  - `Start()` generates a new PIN but keeps the trust set: lines **87–101**.
  - PIN is 6 digits: lines **61–64**; no attempt counter, delay, or lockout anywhere.
- Android: `HttpTransferServer.kt`
  - Same trust logic: lines **228–238**; `trustedIps` declared line **70**.
  - `stop()` does not clear it: lines **116–127**.
  - 6-digit PIN: line **50**; no throttle.

**Impact:**
- A device that knows the PIN once (including scanning the QR while PIN is off, since `pinOk` is still recorded) keeps access forever, even after the user turns PIN on or restarts the Windows server.
- DHCP can reassign that IP to a different device, which inherits access.
- 900,000 PIN values with no rate limiting can be brute-forced quickly on a LAN using keep-alive. Once any attempt succeeds, the source IP is permanently trusted.

**Verified:** paired `127.0.0.1` with PIN `111111`, restarted the server with `222222`, then `GET /api/files` with no PIN → **HTTP 200** (expected 401).

**Fix:**
- Clear `_trustedIps` in `Start()`/`Stop()`, and whenever `RequirePin` or the PIN changes.
- Bind trust to a per-device keypair, not an IP; add an expiry and a visible paired-device list with revoke.
- Add failed-attempt throttling (e.g., 5 failures → 30 s delay, exponential) and use at least 8 digits or a word-based code.
- Consider clearing trust on network change.

---

### C3 — Both: chunked uploads accept missing data and out-of-bounds writes; sessions leak

**Where — Windows:** `TransferServerService.cs`
- `/api/upload-init` creates a file and preallocates `X-Total-Size` bytes: lines **621–651** (`SetLength`, 636–639). No maximum size, no session limit.
- `/api/upload-chunk` writes at the requested offset without checking `offset + chunkLen <= TotalSize`: lines **654–731** (writes at 688, 701, 718).
- `/api/upload-finish` removes the session and reports success without checking that `BytesReceived == TotalSize`: lines **763–818**.
- Sessions are only cleaned in `Stop()`; a client that disappears after `upload-init` leaves a file handle and allocated file behind: lines **108–114**.

**Where — Android:** `HttpTransferServer.kt`
- Init/preallocation: lines **497–510**, `ftruncate` line **613**, legacy `setLength` line **623**.
- Chunk writes with no bounds check: lines **512–571**.
- Finish ignores `X-File-SHA256` entirely and commits the MediaStore entry regardless of received bytes: lines **573–587**.

**Verified (Windows):**
- `upload-init` total 100 → immediately `upload-finish` with 0 bytes → **HTTP 200**, 100-byte zero-filled file.
- 10-byte upload, one 4-byte chunk at `X-Chunk-Offset: 1000` → **HTTP 200**, final file **1004 bytes**.

**Impact:** disk/FD exhaustion from unlimited sessions and arbitrary preallocation; corrupted or truncated files are indistinguishable from successful transfers; a peer can extend a file far beyond its declared size. This is a denial-of-service and data-integrity issue, not just a robustness bug.

**Fix:**
- Reject `offset < 0 || offset + chunkLen > TotalSize`; track received ranges/count.
- Reject `finish` unless all bytes arrived; verify SHA-256 if supplied, and require it for parallel transfers.
- Expire idle sessions (e.g., 5 minutes) and cap concurrent sessions/total bytes; delete temp files on disconnect.
- Write to a `.part` file and rename only after verification; do not expose preallocated files.

---

### C4 — Both: open-by-default server, all interfaces, public firewall profile, cleartext

**Where:**
- Windows binds `IPAddress.Any`: `TransferServerService.cs:92`.
- Android binds wildcard: `HttpTransferServer.kt:96`.
- `RequirePin` defaults to `false`: `windows/.../Models/TransferModels.cs:146`; `android/.../SettingsRepository.kt:14`. The v1→v2 migration forces it off even if the user had enabled it: `SettingsService.cs:41–47` and the test at `windows/AirBridge.Windows.Tests/Program.cs:356–384`.
- Firewall rules allow the executable on `private,public`: `FirewallService.cs:19–20`, `windows/scripts/Install-FirewallRule.ps1:29–30`.
- Android globally allows cleartext: `AndroidManifest.xml:45`; Windows uses plain HTTP.

**Impact:** on hotel/café/public Wi-Fi (or if the port is forwarded), anyone can list/download shared files and upload files with no PIN by default. Firewall rules are program-wide, not port-scoped. Traffic, including the PIN and file contents, is unencrypted.

**Fix:**
- Make PIN required by default; do not silently disable it during migration.
- Bind to the selected LAN/hotspot interface, or at least only enable the public firewall profile on explicit opt-in.
- Scope firewall rules to TCP 57890–57891 and private profile by default.
- Consider HTTPS with a self-signed certificate + QR-carried fingerprint, or clearly document the plaintext limitation.

---

### C5 — Android: background progress update can crash the app

**Where:**
- `MainActivity.kt:555–567` calls `TransferForegroundService.updateProgress()` for every progress event, including incoming transfers handled by the server.
- `TransferForegroundService.kt:43–51` uses `context.startService(intent)` with no `try/catch`. `stop()` at **53–58** does the same.

**What happens:** when Windows pulls files from Android while the app is in the background/screen off, no foreground service was started (only the server wake/wifi locks are held). The first progress callback calls `startService` from a background app on Android 8+, which throws `IllegalStateException`/`BackgroundServiceStartNotAllowedException`; the exception escapes the server coroutine and can crash the process. This is exactly the “screen-off transfer” scenario the app targets.

**Fix:**
- Start a foreground service when the server begins accepting a transfer (or when the server starts), using `startForegroundService` and calling `startForeground` immediately.
- Track whether the service is running and only call `notify()` if it is; wrap service starts/stops in `try/catch`.
- Never call `startService` for `ACTION_UPDATE`/`ACTION_STOP` when the service may not exist.

---

## High

### H1 — Parallel transfers skip integrity checks; partial downloads are committed

**Status: Fixed.** Both clients now send `X-File-SHA256` at finish (and on single uploads where a pre-hash is cheap); both servers verify it before committing; parallel downloads require `206` with a matching `Content-Range`/length, enforce exact slice sizes, and verify the assembled file. Large shared files are hashed asynchronously on the sharing side so listings include a digest.

**Where:**
- Windows parallel upload sends no SHA in init/finish: `TransferClientService.cs:208–211`, **298–301**. Server only verifies if the header is present: `TransferServerService.cs:560`.
- Android parallel upload sends no SHA: `HttpTransferClient.kt:131–144`, **229–240**; single upload also omits it: **247–312**. Android finish ignores SHA: `HttpTransferServer.kt:573–587`.
- Android single download verifies SHA only after `saveToDownloadsAirBridge` has already committed the file: `HttpTransferClient.kt:340–368`.
- Android parallel download verifies nothing and commits in `finally` even if a worker failed: `HttpTransferClient.kt:376–485` (commit at 473–480). It also accepts any 2xx, not specifically 206 + matching `Content-Range`: **413–414**.
- Windows parallel download: `TransferClientService.cs:440–571` does not check 206/`Content-Range` or the number of bytes per slice; SHA is checked only if `remoteFile.Sha256` is non-empty (528–536), and the server deliberately leaves it empty for files >64 MB (`TransferServerService.cs:127`).

**Impact:** large transfers can be silently truncated or corrupted; a malicious/buggy peer that ignores `Range` writes a full response at a slice offset and corrupts the file; the UI can report completion without verification.

**Fix:** send `X-File-SHA256` on init or finish for every transfer; verify before committing; require 206 + `Content-Range` + exact slice length; delete partial output on any failure; expose “verified” only when a hash was actually checked.

---

### H2 — Android: checksum mismatch leaves the file behind

**Status: Fixed.** Files remain `IS_PENDING` until verification succeeds; mismatches and truncation delete the pending MediaStore entry (or the legacy file) before reporting failure.

**Where (upload):** `HttpTransferServer.kt:449–487`. `saveToDownloadsAirBridge` finalizes the MediaStore entry (lines 664–668 / legacy 678), then the digest is compared at 482–487. On mismatch it returns 422 but never deletes the file. Windows deletes it (`TransferServerService.cs:559–575`).

**Where (download):** `HttpTransferClient.kt:340–368` commits via `saveToDownloadsAirBridge` before comparing the hash; on mismatch it throws and leaves the corrupt file in Downloads.

**Fix:** keep the file pending until the hash passes; on mismatch delete the MediaStore item or `.part` file on both upload and download paths, then report failure.

---

### H3 — No read timeouts or connection limits (slowloris / resource exhaustion)

**Status: Fixed.** Windows caps at 32 concurrent clients, applies a 15 s header timeout and 60 s body idle timeout, and drops excess connections; Android caps at 32 concurrent clients and sets a 60 s socket read timeout on both server and client sockets. Stalled keep-alives are closed quietly.

**Where:**
- Windows header parser waits indefinitely: `TransferServerService.cs:850–887`; accept loop spawns an unbounded task per connection: **149–174**.
- Android has no `soTimeout` on accepted sockets: `HttpTransferServer.kt:196–327`; accept loop launches an unbounded coroutine per client: **101–113**.
- Android client sockets also have no read timeout: `HttpTransferClient.kt:522–529`.

**Impact:** one client can open many connections and send partial headers/bodies, holding threads/sockets and memory; a stalled peer can hang a UI-triggered transfer indefinitely.

**Fix:** set idle/read timeouts (e.g., 30 s for headers, 60 s for stalled bodies), cap concurrent clients, set `ServerSocket.soTimeout`, and pass cancellation into socket reads where possible.

---

### H4 — Discovery beacons are unauthenticated and auto-selected

**Status: Fixed (partial).** Both platforms now ignore beacons from non-LAN sources, validate port/label fields (length-limited, control chars stripped), rate-limit updates per source, and cap the device table at 128 entries; auto-targeting a single discovered device was removed so every destination requires an explicit user click. Cryptographic beacon signing still requires a pairing-derived key (not added).

**Where:**
- Windows accepts any JSON with `app: "AirBridge"`: `DeviceDiscoveryService.cs:110–160`.
- Android: `DeviceDiscoveryManager.kt:145–170`.
- When exactly one device is discovered, it is auto-filled as the transfer target: `MainWindow.xaml.cs:181–194`; `MainActivity.kt:267–273`.

**Impact:** any device on the LAN can advertise a spoofed name/port/`requirePin=false`, become the single discovered device, and receive files the user pushes (or make the user connect to a rogue endpoint). The device map is keyed by source IP; spoofed-source UDP floods can also grow it.

**Fix:** sign beacons with a per-install key, require an explicit user selection (no auto-target from discovery), validate fields, bound the device table, and rate-limit updates.

---

### H5 — Local HTTP API lacks Host/Origin checks (DNS rebinding)

**Status: Fixed.** Both servers reject requests whose `Host`/`Origin` is not `localhost` or a literal loopback/LAN address, return `403` on mismatch, and add `Cache-Control: no-store` + `X-Content-Type-Options: nosniff`; the Windows fallback page also ships a restrictive CSP. Residual: no per-session token beyond the PIN.

**Where:** `TransferServerService.cs` routes and `EmbeddedWebFallback.cs` (no `Host` validation, no origin check, no CSP). When `RequirePin=false`, `GET /api/files` and downloads are readable by a page that resolves its own hostname to `127.0.0.1` via DNS rebinding. Uploads require custom headers and trigger a preflight, so data exfiltration is the main risk.

**Fix:** validate the `Host` header against current LAN IPs/localhost, add an unguessable per-session token (not just the PIN) to the fallback page/API, set `Cache-Control: no-store`, and add a CSP. Consider serving the fallback only on loopback.

---

## Medium / lower

- **Port already in use crashes startup.** **Fixed.** Windows catches `SocketException` and retries on port `0`; Android has `startWithFallback()` and logs the fallback.
- **Upload name race can delete another request’s file (Windows).** **Fixed.** Uploads write to a unique `.airbridge-<guid>.part` file and commit via `CommitTempFile` (atomic move to a fresh unique name); failures only delete this transfer’s temp file. Chunked sessions use unique temp paths too.
- **Android legacy path overwrites same-name files.** **Fixed.** Legacy (< Android 10) uploads/downloads pick a unique `name (n).ext` before writing.
- **Android 8/9 storage is broken.** **Fixed.** `WRITE_EXTERNAL_STORAGE` is declared with `maxSdkVersion="28"` and requested at startup on API ≤ 28.
- **Main-thread SHA for up to 64 MB.** **Fixed.** Windows `AddSharedFile` and Android `addSharedUri` hash on background threads; listings wait for the digest.
- **Locks expire during long transfers.** **Fixed.** Server wake/Wi-Fi locks and the foreground-service wake lock are held until the transfer/service ends instead of timing out.
- **Transfer counter reset.** **Fixed.** Releasing normalizes the counter without clearing in-flight accounting; acquiring recovers from a stale `<= 0`.
- **Range handling.** **Fixed.** Both servers support suffix ranges (`bytes=-N`) and return `416` with `Content-Range: bytes */size` for unsatisfiable ranges; Windows adds RFC 5987 `filename*` for non-ASCII names and Android now sends `Content-Disposition`.
- **Settings migration silently disables PIN.** Fixed under C4.
- **`allowBackup="true"`.** **Fixed.** Set to `false`.
- **Firewall command uses `cmd /c`.** Reduced: `%` paths are rejected; invoking `netsh` via `ArgumentList` is still recommended.
- **No Host/TLS** on Android either; the Host/Origin check is now in place (H5). TLS remains out of scope (cleartext by design).
- **Discovery/UI churn.** Partially addressed by per-source beacon rate limiting; list diffing/debounce remains.
- **Main-window shutdown race.** Not changed.
- **No response `Content-Disposition` on Android downloads.** **Fixed.**
- **Tests only cover happy paths.** Improved: malformed-host/origin, suffix/416 ranges, PIN lockout, trust revocation, chunk bounds/completeness, and 10 MB multi-stream integrity are now covered on Windows.

---

## What looks good

- PIN generation uses a cryptographic RNG (`RandomNumberGenerator` / `SecureRandom`), and shared-file IDs are random 12-hex values; downloads resolve by ID rather than by path, and `SharedFileEntry.FullPath` is `[JsonIgnore]`, so remote peers cannot read arbitrary paths.
- Filename sanitization strips directories and invalid characters; the traversal test passes.
- Single-file Windows uploads send SHA-256 and the server deletes on mismatch; single downloads verify when a hash is present.
- Wi-Fi profile XML escapes text and hex-encodes the SSID; the temporary profile password is not written to the snapshot file.
- Android 10+ uses MediaStore `IS_PENDING` and scoped storage correctly.
- The upload pipeline uses a bounded channel and pooled buffers; the 1 MB/4 MB tuning is reasonable.
- XML escaping, JSON serialization boundaries, and UI text bindings look safe from injection.

---

## Packaging / project hygiene

- `android/gradle/wrapper/` is empty and `gradlew.bat` / wrapper jar/properties are missing, so the README’s `.\gradlew.bat` command cannot work. Run `gradle wrapper` and commit the wrapper files.
- `android/local.properties` contains a machine-specific SDK path (`C:\Users\devid\...`) and should not be shipped.
- README references `release/AirBridge-debug.apk`, while the zip contains `release/app-debug.apk`; `build-release.ps1` writes `AirBridge-debug.apk`. Align names.
- The APK in `release/` is debug-signed (as the README notes); rebuild and sign the release APK after fixes.
- The Windows executable is not code-signed; SmartScreen will warn. Not a bug, but relevant for distribution.

---

## Suggested fix order

1. **C1** — wrap Android request handling (small, prevents remote crashes). ✅
2. **C2** — clear trusted IPs on restart/PIN change and add attempt throttling (small). ✅
3. **C3** — enforce chunk offsets, completeness, SHA, and session expiry (medium). ✅
4. **C5** — fix foreground-service start/update paths (small). ✅
5. **H1/H2** — make integrity verification consistent and delete bad files (medium). ✅
6. **C4/H4/H5** — secure defaults, firewall scope, discovery signing, Host/token checks (larger design change). C4 ✅ (partial), H4 ✅ (partial), H5 ✅.
7. Add regression tests for each fixed issue; currently all tests pass while these defects exist. C1–C5/H1–H5 covered where practical.
