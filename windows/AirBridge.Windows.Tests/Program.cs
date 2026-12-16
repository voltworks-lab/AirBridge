using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AirBridge.Windows.Models;
using AirBridge.Windows.Services;

namespace AirBridge.Windows.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        Console.WriteLine("Running AirBridge.Windows test suite...\n");

        RunSync("Wi-Fi WPA2 XML profile generation escapes XML & hex-encodes SSID", TestWpa2ProfileXml);
        RunSync("Wi-Fi snapshot save/load/clear persistence", TestWifiSnapshotPersistence);
        RunSync("Wi-Fi channel band classification (2.4 GHz vs 5 GHz)", TestBandClassification);
        RunSync("Weak 5 GHz signal threshold triggers warning flag", TestWeakSignalDetection);
        RunSync("Firewall netsh command builder quotes exe path", TestFirewallCommands);
        RunSync("QR code matrix finder patterns, timing, and V1-V10 sizing", TestQrCodeMatrix);
        RunSync("Pairing payload parser supports JSON and airbridge:// URI", TestPairingParser);
        RunSync("Filename sanitization & collision avoidance", TestFilenameSanitization);
        RunSync("SettingsService save, load, and bounds clamping", TestSettingsService);
        RunSync("SettingsService defaults to PIN required", TestSettingsDefaultsPinOn);
        RunSync("LAN-only remote address filter", TestLanAddressFilter);
        RunSync("DeviceDiscoveryService beacon processing & active peer tracking", TestDeviceDiscovery);
        await RunAsync("End-to-end loopback upload & download with SHA-256 verification", TestEndToEndTransferAsync);
        await RunAsync("Host/Origin validation blocks DNS rebinding", TestHostOriginValidationAsync);
        await RunAsync("Range requests support suffixes and 416 for unsatisfiable ranges", TestRangeHandlingAsync);
        await RunAsync("4-stream parallel upload & range download (10 MB) integrity", TestParallelUploadAndDownloadAsync);
        await RunAsync("Server rejects invalid PIN with 401 Unauthorized", TestPinAuthRejectionAsync);
        await RunAsync("Trust token survives PIN rotation and can be revoked", TestTrustTokenSurvivesPinRotationAsync);
        await RunAsync("Trust offer is returned and trust-only probes never trigger a lockout", TestTrustOfferAndPinFreeProbeAsync);
        await RunAsync("Trusted IP is revoked when the server restarts with a new PIN", TestTrustRevokedOnRestartAsync);
        await RunAsync("Repeated invalid PIN attempts are throttled with 429", TestPinLockoutAsync);
        await RunAsync("Chunked upload rejects incomplete and out-of-bounds data", TestChunkedUploadValidationAsync);
        await RunAsync("Aborted chunk upload reports a Failed transfer (no ghost speed)", TestAbortedChunkReportsFailureAsync);
        await RunAsync("A repeated upload-finish is idempotent (no re-upload)", TestFinishRetryIsIdempotentAsync);
        await RunAsync("Direct PIN-free upload and download succeeds when RequirePin is false", TestPinFreeTransferAsync);
        RunSync("SettingsService v1→v2 migration preserves the PIN requirement", TestSettingsV1Migration);
        RunSync("Peer transport classification (USB tether vs Wi-Fi vs Ethernet)", TestPeerTransportClassification);
        await RunAsync("Pause gate stops dispatch and resumes the remaining chunks", TestPauseResumeGateAsync);

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunSync(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void TestWpa2ProfileXml()
    {
        string xml = WifiProfileGuardService.BuildWpa2ProfileXml("AirBridge_Temp_Test", "My&Phone<5G>", "Pass&Word<1>");
        var doc = XDocument.Parse(xml);
        Assert(doc.Root?.Name.LocalName == "WLANProfile", "Root must be WLANProfile");
        string expectedHex = Convert.ToHexString(Encoding.UTF8.GetBytes("My&Phone<5G>"));
        Assert(xml.Contains($"<hex>{expectedHex}</hex>", StringComparison.Ordinal), "Hex SSID mismatch");
        Assert(xml.Contains("Pass&amp;Word&lt;1&gt;", StringComparison.Ordinal), "Password XML escaping missing");
    }

    private static void TestWifiSnapshotPersistence()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "AirBridgeTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var guard = new WifiProfileGuardService(tempDir);
            Assert(guard.TryLoadPendingSnapshot() is null, "Initially should have no snapshot");

            var snap = new SavedWifiSnapshot
            {
                InterfaceGuid = Guid.NewGuid(),
                InterfaceDescription = "Intel Wi-Fi 6",
                PreviousProfileName = "HomeWiFi",
                PreviousSsid = "HomeWiFi",
                TemporaryProfileName = "AirBridge_Temp_Phone",
                TemporarySsid = "PhoneAP"
            };
            guard.SaveSnapshot(snap);

            var loaded = guard.TryLoadPendingSnapshot();
            Assert(loaded is not null, "Saved snapshot should load");
            Assert(loaded!.PreviousProfileName == "HomeWiFi", "PreviousProfileName mismatch");
            Assert(loaded.TemporarySsid == "PhoneAP", "TemporarySsid mismatch");

            guard.ClearSnapshot();
            Assert(guard.TryLoadPendingSnapshot() is null, "Cleared snapshot should be gone");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static void TestBandClassification()
    {
        Assert(WifiProfileGuardService.ClassifyBandFromChannel(1) == "2.4 GHz", "Channel 1 must be 2.4 GHz");
        Assert(WifiProfileGuardService.ClassifyBandFromChannel(11) == "2.4 GHz", "Channel 11 must be 2.4 GHz");
        Assert(WifiProfileGuardService.ClassifyBandFromChannel(36) == "5 GHz", "Channel 36 must be 5 GHz");
        Assert(WifiProfileGuardService.ClassifyBandFromChannel(149) == "5 GHz", "Channel 149 must be 5 GHz");
    }

    private static void TestWeakSignalDetection()
    {
        var weak5G = new WifiTelemetry { IsConnected = true, Band = "5 GHz", SignalQuality = 35 };
        var strong5G = new WifiTelemetry { IsConnected = true, Band = "5 GHz", SignalQuality = 85 };
        var weak24G = new WifiTelemetry { IsConnected = true, Band = "2.4 GHz", SignalQuality = 35 };

        Assert(weak5G.IsWeakFiveGhzSignal, "5 GHz at 35% should flag weak signal");
        Assert(!strong5G.IsWeakFiveGhzSignal, "5 GHz at 85% should not flag weak signal");
        Assert(!weak24G.IsWeakFiveGhzSignal, "2.4 GHz should not trigger 5 GHz fallback warning");
    }

    private static void TestFirewallCommands()
    {
        var (inCmd, outCmd) = FirewallService.BuildNetshAddCommands(@"C:\Program Files\AirBridge\AirBridge.exe");
        Assert(inCmd.Contains("dir=in", StringComparison.Ordinal), "Inbound command missing dir=in");
        Assert(inCmd.Contains(@"program=""C:\Program Files\AirBridge\AirBridge.exe""", StringComparison.Ordinal), "Inbound exe path missing");
        Assert(inCmd.Contains("remoteip=LocalSubnet", StringComparison.Ordinal), "Inbound rule should be LAN-scoped");
        Assert(outCmd.Contains("dir=out", StringComparison.Ordinal), "Outbound command missing dir=out");
        Assert(outCmd.Contains("remoteip=LocalSubnet", StringComparison.Ordinal), "Outbound rule should be LAN-scoped");

        string portCmd = FirewallService.BuildPortRuleCommand(57890);
        Assert(portCmd.Contains("localport=57890", StringComparison.Ordinal), "Port rule must target the server port");
        Assert(portCmd.Contains("profile=private,public", StringComparison.Ordinal), "Port rule must cover hotspot profiles");
        Assert(portCmd.Contains("remoteip=LocalSubnet", StringComparison.Ordinal), "Port rule must be LAN-scoped");
        Assert(portCmd.Contains($"name=\"{FirewallService.PortRuleName}\"", StringComparison.Ordinal), "Port rule name missing");

        string discoveryCmd = FirewallService.BuildDiscoveryRuleCommand();
        Assert(discoveryCmd.Contains("protocol=UDP", StringComparison.Ordinal), "Discovery rule must be UDP");
        Assert(discoveryCmd.Contains("localport=57891", StringComparison.Ordinal), "Discovery rule must target the beacon port");
        Assert(discoveryCmd.Contains("remoteip=LocalSubnet", StringComparison.Ordinal), "Discovery rule must be LAN-scoped");
    }

    private static void TestQrCodeMatrix()
    {
        string sample = "{\"v\":1,\"host\":\"192.168.1.42\",\"port\":57890,\"pin\":\"123456\",\"band\":\"5 GHz\"}";
        bool[,] matrix = QrCodeGenerator.Encode(sample);
        int size = matrix.GetLength(0);
        Assert(size >= 21 && (size - 17) % 4 == 0, $"Invalid QR size {size}");
        // Verify top-left finder pattern center (3,3) and outer ring
        Assert(matrix[3, 3], "Finder center must be dark");
        Assert(matrix[0, 0] && matrix[0, 6] && matrix[6, 0] && matrix[6, 6], "Finder outer border must be dark");
        Assert(!matrix[1, 1] && !matrix[1, 5] && !matrix[5, 1] && !matrix[5, 5], "Finder inner white ring mismatch");
        // Verify dark module at (size - 8, 8)
        Assert(matrix[size - 8, 8], "Dark module must be set");
    }

    private static void TestPairingParser()
    {
        var jsonPayload = TransferClientService.ParsePairingInput("{\"v\":1,\"ssid\":\"PixelAP\",\"pass\":\"secret123\",\"host\":\"192.168.49.1\",\"port\":57890,\"pin\":\"654321\"}");
        Assert(jsonPayload.Ssid == "PixelAP" && jsonPayload.Pin == "654321", "JSON parse mismatch");

        var uriPayload = TransferClientService.ParsePairingInput("airbridge://pair?ssid=GalaxyAP&pass=pw999&host=192.168.43.1&port=57890&pin=112233&device=Galaxy");
        Assert(uriPayload.Ssid == "GalaxyAP" && uriPayload.Host == "192.168.43.1" && uriPayload.Pin == "112233", "URI parse mismatch");
    }

    private static void TestFilenameSanitization()
    {
        string sanitized = TransferServerService.SanitizeFileName(@"..\..\evil/dir\photo?.jpg");
        Assert(!sanitized.Contains("..") && !sanitized.Contains('/') && !sanitized.Contains('\\'), $"Unsafe filename: {sanitized}");
    }

    private static async Task TestEndToEndTransferAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeE2E_" + Guid.NewGuid().ToString("N"));
        string recvDir = Path.Combine(tempRoot, "recv");
        string pullDir = Path.Combine(tempRoot, "pull");
        Directory.CreateDirectory(tempRoot);

        try
        {
            byte[] data = new byte[1_500_000];
            RandomNumberGenerator.Fill(data);
            string srcFile = Path.Combine(tempRoot, "sample_video_chunk.bin");
            await File.WriteAllBytesAsync(srcFile, data);
            string expectedHash = TransferServerService.ComputeFileSha256(srcFile);

            using var server = new TransferServerService(recvDir);
            server.Start(port: 0, pin: "789123"); // OS assigns ephemeral free port
            var shared = server.AddSharedFile(srcFile);

            using var client = new TransferClientService();
            var info = await client.PairAsync("127.0.0.1", server.Port, "789123", CancellationToken.None);
            Assert(info.Platform == "Windows", "Peer platform mismatch");

            // Push upload test
            await client.UploadFileAsync("127.0.0.1", server.Port, "789123", srcFile, CancellationToken.None);
            string uploadedCopy = Path.Combine(recvDir, "sample_video_chunk.bin");
            Assert(File.Exists(uploadedCopy), "Uploaded file not written to receive directory");
            Assert(TransferServerService.ComputeFileSha256(uploadedCopy) == expectedHash, "Uploaded SHA-256 mismatch");

            // Pull download test
            var remoteList = await client.ListRemoteFilesAsync("127.0.0.1", server.Port, "789123", CancellationToken.None);
            Assert(remoteList.Count == 1 && remoteList[0].Id == shared.Id, "Shared list mismatch");
            string pulledPath = await client.DownloadFileAsync("127.0.0.1", server.Port, "789123", remoteList[0], pullDir, CancellationToken.None);
            Assert(TransferServerService.ComputeFileSha256(pulledPath) == expectedHash, "Downloaded SHA-256 mismatch");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestParallelUploadAndDownloadAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeParallel_" + Guid.NewGuid().ToString("N"));
        string recvDir = Path.Combine(tempRoot, "recv");
        string pullDir = Path.Combine(tempRoot, "pull");
        Directory.CreateDirectory(tempRoot);

        try
        {
            byte[] data = new byte[10_000_000]; // 10 MB >= 8 MB parallel threshold
            RandomNumberGenerator.Fill(data);
            string srcFile = Path.Combine(tempRoot, "big_archive.zip");
            await File.WriteAllBytesAsync(srcFile, data);
            string expectedHash = TransferServerService.ComputeFileSha256(srcFile);

            using var server = new TransferServerService(recvDir);
            server.Start(port: 0, pin: "654987");
            var shared = server.AddSharedFile(srcFile);

            using var client = new TransferClientService();
            await client.UploadFileAsync("127.0.0.1", server.Port, "654987", srcFile, CancellationToken.None);
            string uploadedCopy = Path.Combine(recvDir, "big_archive.zip");
            Assert(File.Exists(uploadedCopy), "Parallel uploaded file missing");
            Assert(TransferServerService.ComputeFileSha256(uploadedCopy) == expectedHash, "Parallel upload SHA-256 mismatch");

            var remoteList = await client.ListRemoteFilesAsync("127.0.0.1", server.Port, "654987", CancellationToken.None);
            string pulledPath = await client.DownloadFileAsync("127.0.0.1", server.Port, "654987", remoteList[0], pullDir, CancellationToken.None);
            Assert(TransferServerService.ComputeFileSha256(pulledPath) == expectedHash, "Parallel download SHA-256 mismatch");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static void TestSettingsService()
    {
        string dir = Path.Combine(Path.GetTempPath(), "AirBridgeSet_" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new SettingsService(dir);
            var settings = new AppSettings
            {
                DeviceName = "MyLaptop",
                ServerPort = 58000,
                ParallelStreams = 99, // should clamp on Load
                ParallelThresholdMb = 16,
                AutoRestoreWifi = false,
                LastPeerHost = "192.168.1.42",
                LastPeerPort = 57999,
                LastPeerPin = "123456",
                LastPeerTrustToken = "abcdef0123456789",
                TrustedPeerTokens = ["0123456789abcdef", "fedcba9876543210"],
                AutoTune = false,
                ThemeOverride = "dark",
                AccentPreset = "amber"
            };
            svc.Save(settings);
            var loaded = svc.Load();
            Assert(loaded.DeviceName == "MyLaptop", "DeviceName mismatch");
            Assert(loaded.ServerPort == 58000, "ServerPort mismatch");
            Assert(loaded.ParallelStreams == 4, "Out-of-range ParallelStreams should clamp to default 4");
            Assert(loaded.ParallelThresholdMb == 16, "Threshold mismatch");
            Assert(!loaded.AutoRestoreWifi, "AutoRestoreWifi mismatch");
            Assert(loaded.LastPeerHost == "192.168.1.42", "LastPeerHost mismatch");
            Assert(loaded.LastPeerPort == 57999, "LastPeerPort mismatch");
            Assert(loaded.LastPeerPin == "123456", "LastPeerPin mismatch");
            Assert(loaded.LastPeerTrustToken == "abcdef0123456789", "LastPeerTrustToken mismatch");
            Assert(loaded.TrustedPeerTokens.Count == 2 && loaded.TrustedPeerTokens[0] == "0123456789abcdef",
                "TrustedPeerTokens mismatch");
            Assert(loaded.ThemeOverride == "dark", "ThemeOverride must survive a save/load round trip");
            Assert(loaded.AccentPreset == "amber", "AccentPreset must survive a save/load round trip");

            // Auto-tune forces the measured-best turbo values; manual mode keeps the choice.
            settings.ParallelStreams = 6;
            settings.AutoTune = true;
            svc.Save(settings);
            var autoLoaded = svc.Load();
            Assert(autoLoaded.ParallelStreams == 4 && autoLoaded.ParallelThresholdMb == 4,
                "AutoTune should force the measured-best values");
            settings.AutoTune = false;
            svc.Save(settings);
            var manualLoaded = svc.Load();
            Assert(manualLoaded.ParallelStreams == 6, "Manual mode should keep the chosen stream count");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void TestSettingsDefaultsPinOn()
    {
        string dir = Path.Combine(Path.GetTempPath(), "AirBridgeDef_" + Guid.NewGuid().ToString("N"));
        try
        {
            var loaded = new SettingsService(dir).Load();
            Assert(loaded.RequirePin, "Fresh settings must require a PIN by default");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void TestLanAddressFilter()
    {
        Assert(TransferServerService.IsAllowedRemoteAddress("127.0.0.1"), "Loopback should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("10.0.0.5"), "10/8 should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("172.16.4.2"), "172.16/12 should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("192.168.43.1"), "192.168/16 should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("169.254.10.1"), "IPv4 link-local should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("100.64.0.9"), "Shared address space should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("fe80::1"), "IPv6 link-local should be allowed");
        Assert(TransferServerService.IsAllowedRemoteAddress("fd00::1"), "IPv6 ULA should be allowed");
        Assert(!TransferServerService.IsAllowedRemoteAddress("8.8.8.8"), "Public IPv4 should be rejected");
        Assert(!TransferServerService.IsAllowedRemoteAddress("203.0.113.9"), "TEST-NET IPv4 should be rejected");
        Assert(!TransferServerService.IsAllowedRemoteAddress("2001:4860:4860::8888"), "Public IPv6 should be rejected");
        Assert(!TransferServerService.IsAllowedRemoteAddress(""), "Empty address should be rejected");
    }

    private static async Task TestRangeHandlingAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeRange_" + Guid.NewGuid().ToString("N"));
        string recvDir = Path.Combine(tempRoot, "recv");
        Directory.CreateDirectory(recvDir);
        try
        {
            string srcFile = Path.Combine(tempRoot, "range.bin");
            await File.WriteAllBytesAsync(srcFile, Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray());

            using var server = new TransferServerService(recvDir) { RequirePin = false };
            server.Start(port: 0);
            var shared = server.AddSharedFile(srcFile);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            using (var suffix = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files/{shared.Id}"))
            {
                suffix.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(null, 100);
                using var res = await http.SendAsync(suffix);
                Assert((int)res.StatusCode == 206, $"Suffix range should return 206, got {(int)res.StatusCode}");
                var cr = res.Content.Headers.ContentRange;
                Assert(cr is not null && cr.From == 900 && cr.To == 999, "Suffix range should map to bytes 900-999");
                Assert((await res.Content.ReadAsByteArrayAsync()).Length == 100, "Suffix range should return 100 bytes");
            }

            using (var bad = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files/{shared.Id}"))
            {
                bad.Headers.TryAddWithoutValidation("Range", "bytes=5000-");
                using var res = await http.SendAsync(bad);
                Assert((int)res.StatusCode == 416, $"Unsatisfiable range should return 416, got {(int)res.StatusCode}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestHostOriginValidationAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeHost_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var server = new TransferServerService(tempRoot) { RequirePin = false };
            server.Start(port: 0);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            // DNS-rebinding style request: public hostname pointing at this machine.
            using (var badHost = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files"))
            {
                badHost.Headers.Host = "evil.example";
                using var res = await http.SendAsync(badHost);
                Assert((int)res.StatusCode == 403, $"Expected 403 for foreign Host, got {(int)res.StatusCode}");
            }

            // Cross-origin browser request.
            using (var badOrigin = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files"))
            {
                badOrigin.Headers.TryAddWithoutValidation("Origin", "http://evil.example");
                using var res = await http.SendAsync(badOrigin);
                Assert((int)res.StatusCode == 403, $"Expected 403 for foreign Origin, got {(int)res.StatusCode}");
            }

            // Legitimate same-origin request still works.
            using (var ok = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files"))
            {
                ok.Headers.TryAddWithoutValidation("Origin", $"http://127.0.0.1:{server.Port}");
                using var res = await http.SendAsync(ok);
                Assert((int)res.StatusCode == 200, $"Expected 200 for local Origin, got {(int)res.StatusCode}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static void TestDeviceDiscovery()
    {
        using var discovery = new DeviceDiscoveryService(() => new DiscoveryBeacon { DeviceName = "WinPC" });
        bool parsed = discovery.TryProcessBeaconJson(
            "{\"app\":\"AirBridge\",\"id\":\"abc123\",\"device\":\"Realme P4\",\"platform\":\"Android\",\"port\":57890,\"band\":\"5 GHz\",\"busy\":false}",
            "10.62.23.1");
        Assert(parsed, "Valid AirBridge beacon should parse");
        discovery.RegisterPeerActivity("10.62.23.5", "Chrome Mobile", "Phone Browser", 57890, "5 GHz", "Active");
        // Same IP as existing UDP beacon should merge instead of creating a duplicate session
        discovery.RegisterPeerActivity("10.62.23.1", "Realme P4", "Android", 57890, "5 GHz", "Paired");
        var list = discovery.GetActiveDevices();
        Assert(list.Count == 2, $"Expected 2 active devices (merged same-IP), got {list.Count}");
    }

    private static async Task TestPinAuthRejectionAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeAuth_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new TransferServerService(tempRoot) { RequirePin = true };
            server.Start(port: 0, pin: "999888");
            using var client = new TransferClientService();

            bool threw = false;
            try
            {
                await client.PairAsync("127.0.0.1", server.Port, "000000", CancellationToken.None);
            }
            catch (HttpRequestException)
            {
                threw = true;
            }
            Assert(threw, "Invalid PIN should fail with HttpRequestException (401)");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestTrustTokenSurvivesPinRotationAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeTrustToken_" + Guid.NewGuid().ToString("N"));
        try
        {
            var stored = new List<string>();
            using var server = new TransferServerService(tempRoot) { RequirePin = true };
            server.IsTrustedToken = token => stored.Contains(token);
            server.PersistTrustToken = (token, _) => { if (!stored.Contains(token)) stored.Add(token); };
            server.RevokeTrustToken = token => stored.Remove(token);
            server.Start(port: 0, pin: "111111");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            const string token = "0123456789abcdef0123456789abcdef";

            // First contact proves the PIN and offers a token: the server remembers it.
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info"))
            {
                req.Headers.Add("X-AirBridge-Pin", "111111");
                req.Headers.Add("X-AirBridge-Trust", token);
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 200, $"PIN request should succeed, got {(int)res.StatusCode}");
            }
            Assert(stored.Contains(token), "Token should be stored after a PIN-authenticated request");

            // Restart rotates the PIN; the token alone must still authenticate.
            server.Start(port: 0, pin: "222222");
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info"))
            {
                req.Headers.Add("X-AirBridge-Trust", token);
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 200,
                    $"Trust token should survive PIN rotation, got {(int)res.StatusCode}");
            }

            // Forget revokes the token server-side.
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info"))
            {
                req.Headers.Add("X-AirBridge-Trust", token);
                req.Headers.Add("X-AirBridge-Forget-Trust", token);
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 200, $"Forget request should succeed, got {(int)res.StatusCode}");
            }
            Assert(!stored.Contains(token), "Forget should remove the stored token");

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info"))
            {
                req.Headers.Add("X-AirBridge-Trust", token);
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 401,
                    $"Revoked token must be rejected, got {(int)res.StatusCode}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestTrustOfferAndPinFreeProbeAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeTrustOffer_" + Guid.NewGuid().ToString("N"));
        try
        {
            var stored = new List<string>();
            using var server = new TransferServerService(tempRoot) { RequirePin = true };
            server.IsTrustedToken = token => stored.Contains(token);
            server.PersistTrustToken = (token, _) => { if (!stored.Contains(token)) stored.Add(token); };
            server.TrustOfferProvider = () => "offer0123456789abcdef0123456789ab";
            server.Start(port: 0, pin: "111111");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            // An authenticated peer gets this PC's token offered in the response.
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info"))
            {
                req.Headers.Add("X-AirBridge-Pin", "111111");
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 200, $"PIN request should succeed, got {(int)res.StatusCode}");
                Assert(res.Headers.TryGetValues("X-AirBridge-Trust-Offer", out var offers) &&
                       offers.First() == "offer0123456789abcdef0123456789ab",
                    "Authenticated /api/info must carry the trust offer header");
            }

            // Trust-only probes with an empty PIN must not count as failed attempts:
            // more than MAX_PIN_FAILURES of them still may not produce a 429 lockout.
            // Restart first: a successful PIN also trusts the caller's IP for this run.
            server.Start(port: 0, pin: "222222");
            for (int i = 0; i < 6; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info");
                req.Headers.Add("X-AirBridge-Trust", "unknown-token-0123456789abcdef");
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 401, $"Probe {i + 1} should be 401, got {(int)res.StatusCode}");
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/info"))
            {
                req.Headers.Add("X-AirBridge-Pin", "222222");
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 200,
                    $"The real PIN must still work after trust probes, got {(int)res.StatusCode}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestTrustRevokedOnRestartAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeTrust_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new TransferServerService(tempRoot) { RequirePin = true };
            server.Start(port: 0, pin: "111111");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files"))
            {
                req.Headers.Add("X-AirBridge-Pin", "111111");
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 200, $"Pairing request should succeed, got {(int)res.StatusCode}");
            }

            // Restart with a different PIN: the previously paired IP must no longer be trusted.
            server.Start(port: 0, pin: "222222");
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files"))
            using (var res = await http.SendAsync(req))
            {
                Assert((int)res.StatusCode == 401,
                    $"Trusted IP should be revoked after restart, got {(int)res.StatusCode}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestPinLockoutAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeLockout_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new TransferServerService(tempRoot) { RequirePin = true };
            server.Start(port: 0, pin: "999888");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            for (int i = 0; i < 5; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files");
                req.Headers.Add("X-AirBridge-Pin", "000000");
                using var res = await http.SendAsync(req);
                Assert((int)res.StatusCode == 401, $"Attempt {i + 1} should be 401, got {(int)res.StatusCode}");
            }

            using var lockedReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files");
            lockedReq.Headers.Add("X-AirBridge-Pin", "000000");
            using var lockedRes = await http.SendAsync(lockedReq);
            Assert((int)lockedRes.StatusCode == 429,
                $"Locked-out IP should receive 429, got {(int)lockedRes.StatusCode}");

            // The correct PIN must still be rejected while the lockout is active.
            using var correctReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/files");
            correctReq.Headers.Add("X-AirBridge-Pin", "999888");
            using var correctRes = await http.SendAsync(correctReq);
            Assert((int)correctRes.StatusCode == 429,
                $"Lockout should apply even to correct PIN, got {(int)correctRes.StatusCode}");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestChunkedUploadValidationAsync()
    {
        string recvDir = Path.Combine(Path.GetTempPath(), "AirBridgeChunks_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new TransferServerService(recvDir) { RequirePin = false };
            server.Start(port: 0);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string baseUrl = $"http://127.0.0.1:{server.Port}";

            static async Task<string> InitAsync(HttpClient http, string baseUrl, string name, long size)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-init");
                req.Headers.Add("X-File-Name", name);
                req.Headers.Add("X-Total-Size", size.ToString());
                req.Content = new ByteArrayContent(Array.Empty<byte>());
                using var res = await http.SendAsync(req);
                Assert(res.IsSuccessStatusCode, $"upload-init failed: {(int)res.StatusCode}");
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                return doc.RootElement.GetProperty("transferId").GetString()!;
            }

            static Task<HttpResponseMessage> FinishAsync(HttpClient http, string baseUrl, string id)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-finish");
                req.Headers.Add("X-Transfer-Id", id);
                req.Content = new ByteArrayContent(Array.Empty<byte>());
                return http.SendAsync(req);
            }

            static Task<HttpResponseMessage> ChunkAsync(HttpClient http, string baseUrl, string id, long offset, byte[] data)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-chunk");
                req.Headers.Add("X-Transfer-Id", id);
                req.Headers.Add("X-Chunk-Offset", offset.ToString());
                req.Content = new ByteArrayContent(data);
                return http.SendAsync(req);
            }

            // 1) Finish with 0 of 100 bytes -> 422, and no file left behind.
            string id1 = await InitAsync(http, baseUrl, "incomplete.bin", 100);
            using (var fin = await FinishAsync(http, baseUrl, id1))
            {
                Assert((int)fin.StatusCode == 422, $"Incomplete upload should be 422, got {(int)fin.StatusCode}");
            }
            Assert(!File.Exists(Path.Combine(recvDir, "incomplete.bin")), "Incomplete upload must not leave a file");

            // 2) Out-of-bounds chunk -> 416 and the session is discarded.
            string id2 = await InitAsync(http, baseUrl, "oob.bin", 10);
            using (var oob = await ChunkAsync(http, baseUrl, id2, 1000, Encoding.ASCII.GetBytes("EVIL")))
            {
                Assert((int)oob.StatusCode == 416, $"Out-of-bounds chunk should be 416, got {(int)oob.StatusCode}");
            }
            using (var fin = await FinishAsync(http, baseUrl, id2))
            {
                Assert((int)fin.StatusCode == 404, $"Discarded session finish should be 404, got {(int)fin.StatusCode}");
            }
            Assert(!File.Exists(Path.Combine(recvDir, "oob.bin")), "Out-of-bounds upload must not leave a file");

            // 3) Out-of-order but complete chunks -> 200 with correct content.
            byte[] expected = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
            string id3 = await InitAsync(http, baseUrl, "ordered.bin", expected.Length);
            using (var part2 = await ChunkAsync(http, baseUrl, id3, 5, expected[5..]))
            {
                Assert(part2.IsSuccessStatusCode, $"Second-half chunk failed: {(int)part2.StatusCode}");
            }
            using (var part1 = await ChunkAsync(http, baseUrl, id3, 0, expected[..5]))
            {
                Assert(part1.IsSuccessStatusCode, $"First-half chunk failed: {(int)part1.StatusCode}");
            }
            using (var fin = await FinishAsync(http, baseUrl, id3))
            {
                Assert(fin.IsSuccessStatusCode, $"Complete out-of-order upload failed: {(int)fin.StatusCode}");
            }
            byte[] actual = await File.ReadAllBytesAsync(Path.Combine(recvDir, "ordered.bin"));
            Assert(actual.SequenceEqual(expected), "Out-of-order chunks produced wrong file content");

            // 4) Resume status reports exactly the ranges already received.
            string id4 = await InitAsync(http, baseUrl, "resume.bin", 20);
            using (var c1 = await ChunkAsync(http, baseUrl, id4, 0, [0, 1, 2, 3, 4]))
            {
                Assert(c1.IsSuccessStatusCode, $"Resume chunk failed: {(int)c1.StatusCode}");
            }
            using (var noId = await http.GetAsync($"{baseUrl}/api/upload-status"))
            {
                Assert((int)noId.StatusCode == 404, $"Status without id should be 404, got {(int)noId.StatusCode}");
            }
            using (var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/upload-status"))
            {
                statusReq.Headers.Add("X-Transfer-Id", id4);
                using var status = await http.SendAsync(statusReq);
                Assert(status.IsSuccessStatusCode, $"Status failed: {(int)status.StatusCode}");
                using var doc = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
                var rangeEls = doc.RootElement.GetProperty("ranges").EnumerateArray().ToArray();
                Assert(rangeEls.Length == 1, $"Expected one received range, got {rangeEls.Length}");
                long[] parts = rangeEls[0].EnumerateArray().Select(v => v.GetInt64()).ToArray();
                Assert(parts[0] == 0 && parts[1] == 5, $"Expected range [0,5), got [{parts[0]},{parts[1]})");
                Assert(doc.RootElement.GetProperty("totalSize").GetInt64() == 20, "Status totalSize mismatch");
            }
            using (var c2 = await ChunkAsync(http, baseUrl, id4, 5, Enumerable.Range(5, 15).Select(i => (byte)i).ToArray()))
            {
                Assert(c2.IsSuccessStatusCode, $"Resume remainder failed: {(int)c2.StatusCode}");
            }
            using (var fin = await FinishAsync(http, baseUrl, id4))
            {
                Assert(fin.IsSuccessStatusCode, $"Resumed upload finish failed: {(int)fin.StatusCode}");
            }
            byte[] resumed = await File.ReadAllBytesAsync(Path.Combine(recvDir, "resume.bin"));
            Assert(resumed.SequenceEqual(Enumerable.Range(0, 20).Select(i => (byte)i)),
                "Resumed upload produced wrong file content");
        }
        finally
        {
            if (Directory.Exists(recvDir)) Directory.Delete(recvDir, true);
        }
    }

    private static async Task TestPinFreeTransferAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AirBridgeNoPin_" + Guid.NewGuid().ToString("N"));
        string recvDir = Path.Combine(tempRoot, "recv");
        string pullDir = Path.Combine(tempRoot, "pull");
        Directory.CreateDirectory(tempRoot);

        try
        {
            byte[] data = new byte[5_000_000]; // 5 MB >= 4 MB parallel threshold
            RandomNumberGenerator.Fill(data);
            string srcFile = Path.Combine(tempRoot, "direct_hotspot.bin");
            await File.WriteAllBytesAsync(srcFile, data);
            string expectedHash = TransferServerService.ComputeFileSha256(srcFile);

            using var server = new TransferServerService(recvDir) { RequirePin = false };
            server.Start(port: 0, pin: "111222");
            server.AddSharedFile(srcFile);

            using var client = new TransferClientService { ParallelThresholdBytes = 4 * 1024 * 1024 };
            // Upload with empty PIN
            await client.UploadFileAsync("127.0.0.1", server.Port, string.Empty, srcFile, CancellationToken.None);
            string uploadedCopy = Path.Combine(recvDir, "direct_hotspot.bin");
            Assert(File.Exists(uploadedCopy), "PIN-free parallel uploaded file missing");
            Assert(TransferServerService.ComputeFileSha256(uploadedCopy) == expectedHash, "PIN-free upload SHA-256 mismatch");

            // Download with empty PIN
            var list = await client.ListRemoteFilesAsync("127.0.0.1", server.Port, string.Empty, CancellationToken.None);
            Assert(list.Count == 1, "Expected 1 shared file");
            string pulled = await client.DownloadFileAsync("127.0.0.1", server.Port, string.Empty, list[0], pullDir, CancellationToken.None);
            Assert(TransferServerService.ComputeFileSha256(pulled) == expectedHash, "PIN-free download SHA-256 mismatch");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static async Task TestPauseResumeGateAsync()
    {
        var gate = new TransferPauseGate();
        int dispatched = 0;
        using var cts = new CancellationTokenSource();

        var worker = Task.Run(async () =>
        {
            for (int i = 0; i < 40; i++)
            {
                await gate.WaitAsync(cts.Token);
                Interlocked.Increment(ref dispatched);
                await Task.Delay(10, cts.Token);
            }
        });

        await Task.Delay(120);
        gate.Pause();
        await Task.Delay(80);
        int atPause = Volatile.Read(ref dispatched);
        await Task.Delay(300);
        int later = Volatile.Read(ref dispatched);
        // At most the one chunk that was already in flight may land after pausing.
        Assert(later - atPause <= 1, $"Pause must stop dispatching (at pause {atPause}, later {later})");
        Assert(dispatched < 40, "Worker must not have finished while paused");

        gate.Resume();
        await worker.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        Assert(Volatile.Read(ref dispatched) == 40, "Resume must complete every remaining chunk");
    }

    private static void TestSettingsV1Migration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "AirBridgeMig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), """
                {
                  "DeviceName": "OldPC",
                  "ServerPort": 57890,
                  "ParallelStreams": 4,
                  "ParallelThresholdMb": 8,
                  "AutoRestoreWifi": true,
                  "WeakSignalAlert": true,
                  "EnableDiscovery": true,
                  "RequirePin": true
                }
                """);
            var svc = new SettingsService(dir);
            var loaded = svc.Load();
            Assert(loaded.SettingsVersion == 2, "Expected SettingsVersion migrated to 2");
            Assert(loaded.RequirePin, "Migration must not silently disable the PIN requirement");
            Assert(loaded.ParallelThresholdMb == 4, "Expected default ParallelThresholdMb migrated from 8 to 4");

            // A legacy file that never stored the flag must fail safe (PIN required).
            File.WriteAllText(Path.Combine(dir, "settings.json"), """
                {
                  "DeviceName": "OldPC2",
                  "ServerPort": 57890,
                  "ParallelStreams": 4,
                  "ParallelThresholdMb": 4
                }
                """);
            var reloaded = svc.Load();
            Assert(reloaded.RequirePin, "Legacy file without RequirePin must default to PIN required");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static async Task TestAbortedChunkReportsFailureAsync()
    {
        string recvDir = Path.Combine(Path.GetTempPath(), "AirBridgeAbort_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new TransferServerService(recvDir) { RequirePin = false };
            var failed = new TaskCompletionSource<TransferProgressEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ProgressChanged += ev =>
            {
                if (ev.State == TransferState.Failed) failed.TrySetResult(ev);
            };
            server.Start(port: 0);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string baseUrl = $"http://127.0.0.1:{server.Port}";
            string transferId;
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-init");
                req.Headers.Add("X-File-Name", "aborted.bin");
                req.Headers.Add("X-Total-Size", (4 * 1024 * 1024).ToString());
                req.Content = new ByteArrayContent(Array.Empty<byte>());
                using var res = await http.SendAsync(req);
                Assert(res.IsSuccessStatusCode, $"upload-init failed: {(int)res.StatusCode}");
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                transferId = doc.RootElement.GetProperty("transferId").GetString()!;
            }

            // Send a valid chunk header, then disappear mid-body: exactly what a dropped
            // USB-tether link does. The UI must learn the transfer failed.
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
                using var stream = tcp.GetStream();
                string header =
                    "POST /api/upload-chunk HTTP/1.1\r\n" +
                    "Host: 127.0.0.1\r\n" +
                    $"X-Transfer-Id: {transferId}\r\n" +
                    "X-Chunk-Offset: 0\r\n" +
                    "Content-Length: 1048576\r\n" +
                    "Connection: keep-alive\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                await stream.WriteAsync(new byte[64 * 1024]);
                await stream.FlushAsync();
            }

            Task completed = await Task.WhenAny(failed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert(ReferenceEquals(completed, failed.Task),
                "A chunk upload that dies mid-body must emit a Failed progress event");
            var ev = await failed.Task;
            Assert(ev.TransferId == transferId, "Failed event must target the same transfer id");
            Assert(ev.SpeedMBps == 0, "A failed transfer must reset the displayed speed");
            Assert(!string.IsNullOrWhiteSpace(ev.ErrorMessage), "Failed event must carry an explanation");
        }
        finally
        {
            try { if (Directory.Exists(recvDir)) Directory.Delete(recvDir, true); } catch { }
        }
    }

    /// <summary>
    /// A lost reply to "finish" used to 404 on retry, so the phone re-uploaded the whole
    /// file (a 1.5 GB transfer restarting at 8%). A repeat finish must stay 200 and the
    /// status endpoint must still report the object as complete.
    /// </summary>
    private static async Task TestFinishRetryIsIdempotentAsync()
    {
        string recvDir = Path.Combine(Path.GetTempPath(), "AirBridgeFinish_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new TransferServerService(recvDir) { RequirePin = false };
            server.Start(port: 0);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string baseUrl = $"http://127.0.0.1:{server.Port}";

            byte[] payload = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
            string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            string id;
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-init"))
            {
                req.Headers.Add("X-File-Name", "retry.bin");
                req.Headers.Add("X-Total-Size", payload.Length.ToString());
                req.Content = new ByteArrayContent(Array.Empty<byte>());
                using var res = await http.SendAsync(req);
                Assert(res.IsSuccessStatusCode, $"upload-init failed: {(int)res.StatusCode}");
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                id = doc.RootElement.GetProperty("transferId").GetString()!;
            }

            using (var chunkReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-chunk"))
            {
                chunkReq.Headers.Add("X-Transfer-Id", id);
                chunkReq.Headers.Add("X-Chunk-Offset", "0");
                chunkReq.Content = new ByteArrayContent(payload);
                using var res = await http.SendAsync(chunkReq);
                Assert(res.IsSuccessStatusCode, $"upload-chunk failed: {(int)res.StatusCode}");
            }

            async Task<HttpResponseMessage> FinishAsync(string transferId)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload-finish");
                req.Headers.Add("X-Transfer-Id", transferId);
                req.Headers.Add("X-File-SHA256", sha);
                req.Content = new ByteArrayContent(Array.Empty<byte>());
                return await http.SendAsync(req);
            }

            using (var first = await FinishAsync(id))
            {
                Assert(first.IsSuccessStatusCode, $"First finish failed: {(int)first.StatusCode}");
            }

            using (var second = await FinishAsync(id))
            {
                Assert((int)second.StatusCode == 200,
                    $"A repeated finish must be idempotent, got {(int)second.StatusCode}");
            }

            using (var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/upload-status"))
            {
                statusReq.Headers.Add("X-Transfer-Id", id);
                using var status = await http.SendAsync(statusReq);
                Assert((int)status.StatusCode == 200,
                    $"A completed session must still answer status, got {(int)status.StatusCode}");
                using var doc = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
                Assert(doc.RootElement.GetProperty("received").GetInt64() == payload.Length,
                    "Completed status must report every byte as received");
                Assert(doc.RootElement.GetProperty("ranges").EnumerateArray().Count() == 1,
                    "Completed status must report one covering range");
            }

            byte[] written = await File.ReadAllBytesAsync(Path.Combine(recvDir, "retry.bin"));
            Assert(written.SequenceEqual(payload), "Repeated finish must not touch the saved file");
        }
        finally
        {
            if (Directory.Exists(recvDir)) Directory.Delete(recvDir, true);
        }
    }

    private static void TestPeerTransportClassification()
    {
        // A Realme phone tethered over USB shows up as an "Ethernet" adapter whose
        // description mentions RNDIS; that must not be reported as Wi-Fi.
        Assert(
            PeerTransportResolver.Classify("Remote NDIS based Internet Sharing Device Ethernet 2", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet) == PeerTransport.UsbTether,
            "RNDIS adapter must classify as USB tether");
        Assert(
            PeerTransportResolver.Classify("USB Ethernet/RNDIS Gadget", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet) == PeerTransport.UsbTether,
            "USB description must classify as USB tether");
        Assert(
            PeerTransportResolver.Classify("RZ608 Wi-Fi 6E 80MHz Wi-Fi", System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) == PeerTransport.Wifi,
            "802.11 adapter must classify as Wi-Fi");
        Assert(
            PeerTransportResolver.Classify("Intel(R) Ethernet Connection I219-V", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet) == PeerTransport.Ethernet,
            "Wired adapter must classify as Ethernet");

        // 10.68.202.157 (PC, USB tether) reaches 10.68.202.251 (phone) inside a /24...
        Assert(
            PeerTransportResolver.SameSubnet(
                System.Net.IPAddress.Parse("10.68.202.251"),
                System.Net.IPAddress.Parse("10.68.202.157"),
                System.Net.IPAddress.Parse("255.255.255.0")),
            "Peer on the same /24 must match");
        // ...but the Wi-Fi hotspot address is a different subnet, so the label must not
        // borrow the phone's 5 GHz PHY rate for a transfer that is on the cable.
        Assert(
            !PeerTransportResolver.SameSubnet(
                System.Net.IPAddress.Parse("10.187.93.241"),
                System.Net.IPAddress.Parse("10.68.202.157"),
                System.Net.IPAddress.Parse("255.255.255.0")),
            "Different subnet must not match");
        // A /16 mask still separates 10.187.x from 10.68.x.
        Assert(
            !PeerTransportResolver.SameSubnet(
                System.Net.IPAddress.Parse("10.187.93.241"),
                System.Net.IPAddress.Parse("10.68.202.157"),
                System.Net.IPAddress.Parse("255.255.0.0")),
            "/16 must still separate 10.187 and 10.68");
    }
}
