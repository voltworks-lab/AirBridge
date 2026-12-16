using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AirBridge.Windows.Models;
using Microsoft.Win32.SafeHandles;

namespace AirBridge.Windows.Services;

public sealed class TransferServerService : IDisposable
{
    private const int IoBufferSize = 2 * 1024 * 1024; // 2 MB I/O chunks (increased from 1 MB)
    private const int SocketBufferSize = 8 * 1024 * 1024; // 8 MB TCP window for high-BDP Wi-Fi (increased from 4 MB)
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private const int MaxPinFailuresBeforeLockout = 5;
    private const int ChunkSessionIdleTimeoutSeconds = 30 * 60;
    private const int MaxConcurrentChunkSessions = 8;
    private const long MaxChunkedUploadBytes = 32L * 1024 * 1024 * 1024; // 32 GB per file
    private const long MaxInFlightChunkedBytes = 64L * 1024 * 1024 * 1024; // 64 GB across sessions
    private const int HeaderReadTimeoutMs = 15000;
    private const int BodyIdleTimeoutMs = 60000;
    private const int MaxConcurrentClients = 32;

    private readonly ConcurrentDictionary<string, SharedFileEntry> _sharedFiles = new();
    private readonly ConcurrentDictionary<string, ChunkedUploadSession> _chunkSessions = new();

    // A client that sent the last byte but lost the reply would otherwise re-upload the
    // entire file on retry. Remember recent completions so "finish" and "status" can be
    // answered again without moving another byte.
    private readonly ConcurrentDictionary<string, CompletedChunkUpload> _completedChunkUploads = new();

    private sealed record CompletedChunkUpload(
        string FileName, long TotalSize, string Sha256, bool Verified, DateTimeOffset CompletedAtUtc);

    private const int CompletedUploadRetentionSeconds = 10 * 60;
    private readonly ConcurrentDictionary<string, byte> _trustedIps = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();
    private readonly ConcurrentDictionary<string, PinAttemptState> _pinAttempts = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly object _pinAttemptLock = new();
    private readonly Func<WifiTelemetry> _telemetryProvider;

    public int Port { get; private set; }
    public string Pin { get; private set; } = string.Empty;
    public string DeviceName { get; set; } = Environment.MachineName;

    private bool _requirePin = true;
    public bool RequirePin
    {
        get => _requirePin;
        set
        {
            if (_requirePin == value) return;
            _requirePin = value;
            // Changing the auth mode must not leave previously paired IPs with a permanent bypass.
            _trustedIps.Clear();
        }
    }
    public string ReceiveDirectory { get; set; }
    public bool IsRunning => _listener is not null;

    /// <summary>Returns true when a trust token belongs to a remembered phone.</summary>
    public Func<string, bool>? IsTrustedToken { get; set; }

    /// <summary>Persists a token offered together with a valid PIN.</summary>
    public Action<string, string>? PersistTrustToken { get; set; }

    /// <summary>Removes a token when the user forgets the peer.</summary>
    public Action<string>? RevokeTrustToken { get; set; }

    /// <summary>
    /// This PC's own token, offered to peers that authenticated successfully. A phone that
    /// stores it can let this PC reconnect without the phone's rotating PIN.
    /// </summary>
    public Func<string>? TrustOfferProvider { get; set; }

    /// <summary>Reports the token a peer presented, so Forget can remove it from our list.</summary>
    public Action<string>? PeerTokenSeen { get; set; }

    public event Action<TransferProgressEvent>? ProgressChanged;
    public event Action<string>? LogMessage;
    public event Action<string, string, string, string>? PeerActivityDetected;

    private sealed class PinAttemptState
    {
        public int Failures;
        public DateTimeOffset LockedUntilUtc;
    }

    private sealed class ChunkedUploadSession : IDisposable
    {
        public required string TransferId { get; init; }
        public required string DestPath { get; init; }
        public required string FileName { get; init; }
        public required long TotalSize { get; init; }
        public required SafeFileHandle FileHandle { get; init; }
        public long BytesReceived;
        public readonly Stopwatch Stopwatch = Stopwatch.StartNew();
        public long LastReportMs;
        public readonly object ReportLock = new();
        public long LastActivityTicks = DateTimeOffset.UtcNow.UtcTicks;

        private readonly object _rangeLock = new();
        // Sorted, merged [start, end) intervals that have actually been written.
        private readonly List<(long Start, long End)> _completedRanges = new();

        // Frontier SHA-256 over contiguous written ranges: removes the full re-read at finish.
        // Hashing runs on a single background pump so socket threads never wait on disk.
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] _hashBuffer = new byte[1024 * 1024];
        private long _hashedUpTo;
        private bool _hashValid = true;
        private int _hashPumpRunning;
        private volatile bool _hashFinal;

        public readonly SpeedMeter Speed = new();

        public DateTimeOffset LastActivityUtc => new(Interlocked.Read(ref LastActivityTicks), TimeSpan.Zero);

        public void Touch() => Interlocked.Exchange(ref LastActivityTicks, DateTimeOffset.UtcNow.UtcTicks);

        public void MarkRange(long start, long length)
        {
            if (length <= 0) return;
            long end = start + length;
            lock (_rangeLock)
            {
                int i = 0;
                while (i < _completedRanges.Count && _completedRanges[i].Start < start) i++;
                _completedRanges.Insert(i, (start, end));

                int j = Math.Max(0, i - 1);
                while (j + 1 < _completedRanges.Count)
                {
                    if (_completedRanges[j].End >= _completedRanges[j + 1].Start)
                    {
                        long mergedEnd = Math.Max(_completedRanges[j].End, _completedRanges[j + 1].End);
                        _completedRanges[j] = (_completedRanges[j].Start, mergedEnd);
                        _completedRanges.RemoveAt(j + 1);
                    }
                    else
                    {
                        j++;
                    }
                }
            }

            // Hash outside the lock, on one background worker.
            PumpHash();
        }

        private void PumpHash()
        {
            if (_hashFinal) return;
            if (Interlocked.CompareExchange(ref _hashPumpRunning, 1, 0) != 0) return;
            _ = Task.Run(() =>
            {
                try
                {
                    while (!_hashFinal)
                    {
                        long from;
                        long to;
                        lock (_rangeLock)
                        {
                            if (!_hashValid) return;
                            from = _hashedUpTo;
                            int index = _completedRanges.FindIndex(r => r.Start <= from && r.End > from);
                            if (index < 0) return;
                            to = Math.Min(_completedRanges[index].End, TotalSize);
                        }

                        if (!HashRange(from, to)) return;
                        lock (_rangeLock)
                        {
                            _hashedUpTo = to;
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _hashPumpRunning, 0);
                }

                // Ranges may have arrived while the pump was exiting.
                PumpHash();
            });
        }

        private bool HashRange(long from, long to)
        {
            long pos = from;
            while (pos < to)
            {
                int toRead = (int)Math.Min(_hashBuffer.Length, to - pos);
                int read;
                try
                {
                    read = RandomAccess.Read(FileHandle, _hashBuffer.AsSpan(0, toRead), pos);
                }
                catch
                {
                    _hashValid = false;
                    return false;
                }
                if (read <= 0)
                {
                    _hashValid = false;
                    return false;
                }
                _sha.AppendData(_hashBuffer, 0, read);
                pos += read;
            }
            return true;
        }

        /// <summary>Final digest; null when the incremental hash could not complete.</summary>
        public string? FinalSha()
        {
            // Stop the pump, let it drain, then cover any out-of-order remainder inline.
            _hashFinal = true;
            SpinWait.SpinUntil(() => Volatile.Read(ref _hashPumpRunning) == 0, TimeSpan.FromSeconds(30));
            lock (_rangeLock)
            {
                if (!_hashValid) return null;
                if (_hashedUpTo < TotalSize && !HashRange(_hashedUpTo, TotalSize)) return null;
                _hashedUpTo = TotalSize;
                return Convert.ToHexString(_sha.GetHashAndReset()).ToLowerInvariant();
            }
        }

        /// <summary>True only when the written ranges fully cover [0, TotalSize).</summary>
        public bool IsComplete()
        {
            lock (_rangeLock)
            {
                return TotalSize == 0 ||
                       (_completedRanges.Count == 1 &&
                        _completedRanges[0].Start == 0 &&
                        _completedRanges[0].End >= TotalSize);
            }
        }

        /// <summary>Snapshot of written intervals, for resuming an interrupted upload.</summary>
        public List<(long Start, long End)> CompletedRangesSnapshot()
        {
            lock (_rangeLock)
            {
                return _completedRanges.ToList();
            }
        }

        /// <summary>Total bytes actually written (merged ranges, so retries never double-count).</summary>
        public long CompletedBytes()
        {
            lock (_rangeLock)
            {
                long sum = 0;
                foreach (var r in _completedRanges) sum += r.End - r.Start;
                return sum;
            }
        }

        public void Dispose()
        {
            _sha.Dispose();
            FileHandle.Dispose();
        }
    }

    public TransferServerService(string receiveDirectory, Func<WifiTelemetry>? telemetryProvider = null)
    {
        ReceiveDirectory = receiveDirectory;
        Directory.CreateDirectory(ReceiveDirectory);
        _telemetryProvider = telemetryProvider ?? (() => new WifiTelemetry { Band = "Unknown" });
    }

    public static string GeneratePin()
    {
        return RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    }

    /// <summary>
    /// AirBridge is a LAN tool. Allow loopback, RFC1918, link-local, CGNAT and IPv6 ULA/link-local;
    /// reject everything else so an accidentally forwarded port is not reachable from the internet.
    /// </summary>
    public static bool IsAllowedRemoteAddress(string remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp)) return false;
        string ipText = remoteIp;
        if (ipText.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) ipText = ipText["::ffff:".Length..];
        if (ipText.StartsWith('[') && ipText.Contains(']')) ipText = ipText[1..ipText.IndexOf(']')];
        if (!IPAddress.TryParse(ipText, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;

        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // fe80::/10 link-local and fc00::/7 unique-local.
            return (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) || ((b[0] & 0xfe) == 0xfc);
        }

        return false;
    }

    /// <summary>
    /// DNS-rebinding guard. Browsers send the URL hostname in <c>Host</c>/<c>Origin</c>;
    /// accepting only localhost or a literal LAN/loopback address prevents a public
    /// hostname that resolves to this machine from being treated as same-origin.
    /// </summary>
    internal static bool IsAllowedHostHeader(string hostValue, int expectedPort)
    {
        string host = hostValue.Trim();
        if (host.Length == 0) return false;

        int port = 0;
        string hostPart;
        if (host[0] == '[')
        {
            int end = host.IndexOf(']');
            if (end < 0) return false;
            hostPart = host[1..end];
            if (end + 1 < host.Length &&
                (host[end + 1] != ':' || !int.TryParse(host[(end + 2)..], out port)))
            {
                return false;
            }
        }
        else
        {
            int firstColon = host.IndexOf(':');
            int lastColon = host.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
            {
                if (!int.TryParse(host[(lastColon + 1)..], out port)) return false;
                hostPart = host[..lastColon];
            }
            else
            {
                hostPart = host;
            }
        }

        if (port != 0 && expectedPort != 0 && port != expectedPort) return false;
        if (hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(hostPart, out var ip)) return false;
        return IsAllowedRemoteAddress(ip.ToString());
    }

    internal static bool IsAllowedOriginHeader(string originValue, int expectedPort)
    {
        string origin = originValue.Trim();
        if (origin.Equals("null", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (uri.Port != 0 && expectedPort != 0 && uri.Port != expectedPort) return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(uri.Host, out var ip)) return false;
        return IsAllowedRemoteAddress(ip.ToString());
    }

    public static List<string> GetLocalLanIPv4Addresses()
    {
        var results = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

            var props = ni.GetIPProperties();
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                {
                    results.Add(ua.Address.ToString());
                }
            }
        }
        return results;
    }

    public void Start(int port = 57890, string? pin = null)
    {
        Stop();
        Pin = string.IsNullOrWhiteSpace(pin) ? GeneratePin() : pin.Trim();
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, port);
        // Set large TCP buffers BEFORE Start() so listening socket advertises large RWIN scale
        _listener.Server.ReceiveBufferSize = SocketBufferSize;
        _listener.Server.SendBufferSize = SocketBufferSize;
        _listener.Server.NoDelay = true;
        _listener.Start(backlog: 64);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        LogMessage?.Invoke($"Transfer server listening on port {Port} (PIN: {Pin})");
        _ = AcceptLoopAsync(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        foreach (var kv in _chunkSessions)
        {
            if (_chunkSessions.TryRemove(kv.Key, out var session))
            {
                session.Dispose();
                try { File.Delete(session.DestPath); } catch { }
            }
        }
        _trustedIps.Clear();
        lock (_pinAttemptLock)
        {
            _pinAttempts.Clear();
        }
        _cts?.Dispose();
        _cts = null;
    }

    public IReadOnlyCollection<SharedFileEntry> GetSharedFiles() => _sharedFiles.Values.ToArray();

    /// <summary>Drops a forgotten peer's in-session IP trust and lockout state.</summary>
    public void ForgetPeer(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return;
        _trustedIps.TryRemove(ip, out _);
        ClearPinFailures(ip);
    }

    public SharedFileEntry AddSharedFile(string filePath)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists) throw new FileNotFoundException("File not found.", filePath);

        var entry = new SharedFileEntry
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = fi.Name,
            Size = fi.Length,
            Sha256 = string.Empty,
            FullPath = fi.FullName
        };

        // Hash off the UI thread; listings/downloads await the task (10 s cap) before responding.
        string path = fi.FullName;
        entry.Sha256Task = Task.Run(() =>
        {
            try { return ComputeFileSha256(path); }
            catch { return string.Empty; }
        });

        _sharedFiles[entry.Id] = entry;
        return entry;
    }

    /// <summary>Populates lazily computed hashes before a listing is returned to a peer.</summary>
    private async Task<SharedFileEntry[]> GetSharedFilesForResponseAsync(CancellationToken ct)
    {
        var entries = _sharedFiles.Values.ToArray();
        var pending = entries
            .Where(e => string.IsNullOrEmpty(e.Sha256) && e.Sha256Task is not null)
            .Select(e => e.Sha256Task!)
            .ToArray();

        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException)
            {
                // Listing proceeds without the hash; clients validate length and ranges instead.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        foreach (var e in entries)
        {
            if (string.IsNullOrEmpty(e.Sha256) && e.Sha256Task is { IsCompletedSuccessfully: true })
            {
                e.Sha256 = e.Sha256Task.Result ?? string.Empty;
            }
            e.Sha256Task = null;
        }

        return entries;
    }

    public void ClearSharedFiles() => _sharedFiles.Clear();

    /// <summary>Aborts in-flight transfers: closes clients and deletes partial uploads.</summary>
    public void CancelActiveTransfers()
    {
        foreach (string id in _chunkSessions.Keys.ToList())
        {
            if (_chunkSessions.TryRemove(id, out var session))
            {
                string partial = session.DestPath;
                try
                {
                    session.Dispose();
                }
                catch
                {
                }
                try
                {
                    if (File.Exists(partial)) File.Delete(partial);
                }
                catch
                {
                }
            }
        }

        foreach (var client in _activeClients.Keys)
        {
            try
            {
                client.Close();
            }
            catch
            {
            }
        }
        _activeClients.Clear();
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferSize, FileOptions.SequentialScan);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                if (!_clientSlots.Wait(0))
                {
                    LogMessage?.Invoke("Rejected client: too many concurrent connections");
                    client.Dispose();
                    continue;
                }

                client.NoDelay = true;
                client.ReceiveBufferSize = SocketBufferSize;
                client.SendBufferSize = SocketBufferSize;
                client.ReceiveTimeout = BodyIdleTimeoutMs;
                client.SendTimeout = BodyIdleTimeoutMs;
                _activeClients[client] = 0;
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, ct); }
                    finally
                    {
                        _activeClients.TryRemove(client, out _);
                        _clientSlots.Release();
                    }
                }, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke($"Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            NetworkStream stream = client.GetStream();
            ReadOnlyMemory<byte> pending = ReadOnlyMemory<byte>.Empty;
            string rawRemoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? string.Empty;
            string remoteIp = rawRemoteIp.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)
                ? rawRemoteIp["::ffff:".Length..]
                : rawRemoteIp;

            if (!IsAllowedRemoteAddress(remoteIp))
            {
                // AirBridge is LAN-only by design; refuse non-private peers (e.g. port forwarding).
                LogMessage?.Invoke($"Rejected non-LAN client {rawRemoteIp}");
                return;
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    (string HeaderText, ReadOnlyMemory<byte> LeftoverBody) header;
                    try
                    {
                        header = await ReadHttpHeaderAsync(stream, pending, ct);
                    }
                    catch (TimeoutException)
                    {
                        // Idle keep-alive connection: close quietly instead of logging an error.
                        break;
                    }

                    var (headerText, leftoverBody) = header;
                    if (string.IsNullOrEmpty(headerText)) break;
                    pending = ReadOnlyMemory<byte>.Empty;

                    string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) break;

                    string[] reqParts = lines[0].Split(' ');
                    if (reqParts.Length < 2) break;

                    string method = reqParts[0].ToUpperInvariant();
                    string rawTarget = reqParts[1];
                    (string path, Dictionary<string, string> query) = ParseTarget(rawTarget);

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            string key = lines[i][..colon].Trim();
                            string val = lines[i][(colon + 1)..].Trim();
                            headers[key] = val;
                        }
                    }

                    // DNS-rebinding guard: a page on a public domain that resolves to this LAN IP
                    // would send its own hostname in Host/Origin. Only accept this machine.
                    if (headers.TryGetValue("Host", out var hostHdr) && !IsAllowedHostHeader(hostHdr, Port))
                    {
                        await WriteJsonAsync(stream, 403, "Forbidden", new { error = "Unexpected Host header" }, ct, keepAlive: false);
                        break;
                    }
                    if (headers.TryGetValue("Origin", out var originHdr) && !IsAllowedOriginHeader(originHdr, Port))
                    {
                        await WriteJsonAsync(stream, 403, "Forbidden", new { error = "Cross-origin request rejected" }, ct, keepAlive: false);
                        break;
                    }

                    bool closeAfter = headers.TryGetValue("Connection", out var connHdr) &&
                                      connHdr.Contains("close", StringComparison.OrdinalIgnoreCase);

                    if (method == "GET" && path == "/")
                    {
                        await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(EmbeddedWebFallback.Html), ct, keepAlive: false);
                        break;
                    }

                    string suppliedPin = headers.TryGetValue("X-AirBridge-Pin", out var hp)
                        ? hp
                        : (query.TryGetValue("pin", out var qp) ? qp : string.Empty);

                    bool pinOk = string.Equals(suppliedPin, Pin, StringComparison.Ordinal);
                    bool isTrusted = !string.IsNullOrEmpty(remoteIp) && _trustedIps.ContainsKey(remoteIp);
                    string suppliedTrust = headers.TryGetValue("X-AirBridge-Trust", out var st) ? st : string.Empty;
                    bool trustOk = !string.IsNullOrWhiteSpace(suppliedTrust) &&
                                   (IsTrustedToken?.Invoke(suppliedTrust) ?? false);

                    // A phone that proved itself once reconnects with its token after
                    // this PC restarts (the PIN rotates, the token does not).
                    if (RequirePin && !isTrusted && !trustOk)
                    {
                        // The lockout is authoritative: while it is active, the PIN is not evaluated at all.
                        int retryAfter = GetPinLockoutSeconds(remoteIp);
                        if (retryAfter > 0)
                        {
                            await WriteJsonAsync(stream, 429, "Too Many Requests",
                                new { error = "Too many invalid PIN attempts", retryAfter }, ct, keepAlive: false);
                            break;
                        }

                        if (!pinOk)
                        {
                            // Only an actual PIN guess counts toward the lockout. Trust-only
                            // probes (empty PIN) must never lock a peer out.
                            if (suppliedPin.Length > 0)
                            {
                                RegisterPinFailure(remoteIp);
                            }
                            await WriteJsonAsync(stream, 401, "Unauthorized", new { error = "Invalid PIN" }, ct, keepAlive: !closeAfter);
                            if (closeAfter) break;
                            continue;
                        }

                        if (!string.IsNullOrEmpty(remoteIp))
                        {
                            _trustedIps[remoteIp] = 1;
                        }
                        ClearPinFailures(remoteIp);
                    }
                    else if (pinOk || trustOk)
                    {
                        ClearPinFailures(remoteIp);
                    }

                    // Exchange tokens only after the PIN proved the peer's identity.
                    if (pinOk && suppliedTrust.Length >= 16)
                    {
                        PersistTrustToken?.Invoke(suppliedTrust, headers.TryGetValue("X-Device-Name", out var tn) ? tn : string.Empty);
                    }
                    if (headers.TryGetValue("X-AirBridge-Forget-Trust", out var forgetTrust) &&
                        !string.IsNullOrWhiteSpace(forgetTrust) && (pinOk || trustOk || isTrusted))
                    {
                        RevokeTrustToken?.Invoke(forgetTrust);
                    }

                    string peerName = headers.TryGetValue("X-Device-Name", out var dn) ? dn : string.Empty;
                    string peerPlatform = headers.TryGetValue("X-Device-Platform", out var dp) ? dp : (headers.ContainsKey("User-Agent") ? "Phone Browser" : "Mobile");
                    // Remember which token this peer uses so "Forget" can drop it from our list.
                    if (suppliedTrust.Length >= 16 && (pinOk || trustOk || isTrusted))
                    {
                        PeerTokenSeen?.Invoke(suppliedTrust);
                    }
                    PeerActivityDetected?.Invoke(remoteIp, peerName, peerPlatform, path.Contains("upload") || path.Contains("files/") ? "Active" : "Paired");

                    if (method == "GET" && path == "/api/info")
                    {
                        pending = leftoverBody;
                        var t = _telemetryProvider();
                        var info = new PeerInfoResponse
                        {
                            DeviceName = DeviceName,
                            Platform = "Windows",
                            Version = 1,
                            Band = t.Band,
                            SignalQuality = t.SignalQuality
                        };
                        // The peer just proved it can reach this PC; offer our token so it can
                        // trust us back and let this PC connect to it without its PIN.
                        string offer = TrustOfferProvider?.Invoke() ?? string.Empty;
                        string offerHeader = string.IsNullOrWhiteSpace(offer)
                            ? string.Empty
                            : $"X-AirBridge-Trust-Offer: {offer}\r\n";
                        await WriteJsonAsync(stream, 200, "OK", info, ct, keepAlive: !closeAfter, extraHeaders: offerHeader);
                    }
                    else if (method == "POST" && path == "/api/pair")
                    {
                        pending = leftoverBody;
                        var t = _telemetryProvider();
                        await WriteJsonAsync(stream, 200, "OK", new
                        {
                            paired = true,
                            device = DeviceName,
                            platform = "Windows",
                            band = t.Band
                        }, ct, keepAlive: !closeAfter);
                        LogMessage?.Invoke($"Peer paired from {client.Client.RemoteEndPoint}");
                    }
                    else if (method == "GET" && path == "/api/files")
                    {
                        pending = leftoverBody;
                        await WriteJsonAsync(stream, 200, "OK", await GetSharedFilesForResponseAsync(ct), ct, keepAlive: !closeAfter);
                    }
                    else if (method == "GET" && path.StartsWith("/api/files/", StringComparison.Ordinal))
                    {
                        string id = Uri.UnescapeDataString(path["/api/files/".Length..]);
                        await HandleDownloadAsync(stream, id, headers, ct);
                        break;
                    }
                    else if (method == "POST" && path == "/api/upload")
                    {
                        pending = await HandleUploadAsync(stream, headers, leftoverBody, ct, keepAlive: !closeAfter);
                    }
                    else if (method == "POST" && path == "/api/upload-init")
                    {
                        pending = leftoverBody;
                        await HandleUploadInitAsync(stream, headers, ct, keepAlive: !closeAfter);
                    }
                    else if (method == "POST" && path == "/api/upload-chunk")
                    {
                        string chunkSessionId = headers.TryGetValue("X-Transfer-Id", out var cs) ? cs : string.Empty;
                        try
                        {
                            pending = await HandleUploadChunkAsync(stream, headers, leftoverBody, ct, keepAlive: !closeAfter);
                        }
                        catch
                        {
                            // A broken chunk upload must reach the UI as "Failed", not as a
                            // card that keeps counting down an ETA forever.
                            if (chunkSessionId.Length > 0 && !ct.IsCancellationRequested)
                            {
                                ReportChunkSessionFailure(chunkSessionId);
                            }
                            throw;
                        }
                    }
                    else if (method == "POST" && path == "/api/upload-finish")
                    {
                        pending = leftoverBody;
                        await HandleUploadFinishAsync(stream, headers, ct, keepAlive: !closeAfter);
                    }
                    else if (method == "GET" && path == "/api/upload-status")
                    {
                        pending = leftoverBody;
                        await HandleUploadStatusAsync(stream, headers, ct, keepAlive: !closeAfter);
                    }
                    else
                    {
                        pending = leftoverBody;
                        await WriteJsonAsync(stream, 404, "Not Found", new { error = "Endpoint not found" }, ct, keepAlive: !closeAfter);
                    }

                    if (closeAfter) break;
                }
            }
            catch (TimeoutException)
            {
                // Stalled body / idle peer: close without spamming the log.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogMessage?.Invoke($"Client session error: {ex.Message}");
            }
        }
    }

    private async Task HandleDownloadAsync(NetworkStream stream, string id, Dictionary<string, string> headers, CancellationToken ct)
    {
        if (!_sharedFiles.TryGetValue(id, out var entry) || !File.Exists(entry.FullPath))
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "File not found" }, ct);
            return;
        }

        if (string.IsNullOrEmpty(entry.Sha256) && entry.Sha256Task is not null)
        {
            try
            {
                entry.Sha256 = await entry.Sha256Task.WaitAsync(TimeSpan.FromSeconds(10), ct) ?? string.Empty;
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Proceed without a hash; the client still checks length and range boundaries.
            }
        }

        long total = entry.Size;
        long start = 0;
        long end = total - 1;
        bool isRange = false;
        bool rangeUnsatisfiable = false;

        if (total > 0 && headers.TryGetValue("Range", out var rangeVal) && rangeVal.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeVal["bytes=".Length..].Split('-');
            if (spec.Length >= 2 && string.IsNullOrWhiteSpace(spec[0]) &&
                long.TryParse(spec[1], out long suffixLen) && suffixLen > 0)
            {
                // Suffix range: bytes=-N → the last N bytes.
                start = Math.Max(0, total - suffixLen);
                end = total - 1;
                isRange = true;
            }
            else if (long.TryParse(spec[0], out long parsedStart) && parsedStart >= 0 && parsedStart < total)
            {
                start = parsedStart;
                isRange = true;
                if (spec.Length > 1 && long.TryParse(spec[1], out long parsedEnd))
                {
                    if (parsedEnd < parsedStart)
                    {
                        rangeUnsatisfiable = true;
                    }
                    else
                    {
                        end = Math.Min(parsedEnd, total - 1);
                    }
                }
            }
            else
            {
                rangeUnsatisfiable = true;
            }
        }

        if (rangeUnsatisfiable)
        {
            string badRange = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{total}\r\nContent-Length: 0\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(badRange), ct);
            return;
        }

        long lengthToSend = total == 0 ? 0 : (end - start + 1);
        string statusLine = isRange ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK";
        string asciiName = new(entry.Name.Select(c => c <= 0x7F && c != '"' ? c : '_').ToArray());
        string encodedName = Uri.EscapeDataString(entry.Name);
        var headerSb = new StringBuilder();
        headerSb.Append(statusLine).Append("\r\n");
        headerSb.Append("Content-Type: application/octet-stream\r\n");
        headerSb.Append("Accept-Ranges: bytes\r\n");
        headerSb.Append("Cache-Control: no-store\r\n");
        headerSb.Append($"Content-Disposition: attachment; filename=\"{asciiName}\"; filename*=UTF-8''{encodedName}\r\n");
        headerSb.Append($"Content-Length: {lengthToSend}\r\n");
        if (!string.IsNullOrEmpty(entry.Sha256))
        {
            headerSb.Append($"X-File-SHA256: {entry.Sha256}\r\n");
        }
        if (isRange)
        {
            headerSb.Append($"Content-Range: bytes {start}-{end}/{total}\r\n");
        }
        headerSb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(headerSb.ToString());
        await stream.WriteAsync(headerBytes, ct);

        bool trackProgress = !isRange || start == 0;
        string transferId = isRange ? $"dl_{entry.Id}" : Guid.NewGuid().ToString("N")[..8];
        var sw = Stopwatch.StartNew();
        long sent = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(IoBufferSize);

        try
        {
            await using var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (start > 0) fs.Seek(start, SeekOrigin.Begin);

            long lastReportMs = 0;
            while (sent < lengthToSend)
            {
                int toRead = (int)Math.Min(IoBufferSize, lengthToSend - sent);
                int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct);
                if (read == 0) break;

                await stream.WriteAsync(buffer.AsMemory(0, read), ct);
                sent += read;

                if (trackProgress && sw.ElapsedMilliseconds - lastReportMs >= 200)
                {
                    lastReportMs = sw.ElapsedMilliseconds;
                    double speed = sw.Elapsed.TotalSeconds > 0 ? (sent / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
                    ProgressChanged?.Invoke(new TransferProgressEvent
                    {
                        TransferId = transferId,
                        FileName = entry.Name,
                        Direction = TransferDirection.Send,
                        State = TransferState.Transferring,
                        BytesTransferred = start + sent,
                        TotalBytes = total,
                        SpeedMBps = speed
                    });
                }
            }

            await stream.FlushAsync(ct);
            if (trackProgress)
            {
                double finalSpeed = sw.Elapsed.TotalSeconds > 0 ? (sent / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
                ProgressChanged?.Invoke(new TransferProgressEvent
                {
                    TransferId = transferId,
                    FileName = entry.Name,
                    Direction = TransferDirection.Send,
                    State = TransferState.Completed,
                    BytesTransferred = total,
                    TotalBytes = total,
                    SpeedMBps = finalSpeed,
                    Sha256Verified = !string.IsNullOrEmpty(entry.Sha256)
                });
            }
        }
        catch (Exception ex)
        {
            if (trackProgress)
            {
                ProgressChanged?.Invoke(new TransferProgressEvent
                {
                    TransferId = transferId,
                    FileName = entry.Name,
                    Direction = TransferDirection.Send,
                    State = TransferState.Failed,
                    BytesTransferred = start + sent,
                    TotalBytes = total,
                    ErrorMessage = ex.Message
                });
            }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<ReadOnlyMemory<byte>> HandleUploadAsync(NetworkStream stream, Dictionary<string, string> headers, ReadOnlyMemory<byte> leftoverBody, CancellationToken ct, bool keepAlive = true)
    {
        if (!headers.TryGetValue("Content-Length", out var lenStr) || !long.TryParse(lenStr, out long contentLength) || contentLength < 0)
        {
            await WriteJsonAsync(stream, 411, "Length Required", new { error = "Content-Length header is required" }, ct, keepAlive);
            return ReadOnlyMemory<byte>.Empty;
        }

        string rawName = headers.TryGetValue("X-File-Name", out var fn) ? Uri.UnescapeDataString(fn) : $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        string safeName = SanitizeFileName(rawName);
        string expectedSha = headers.TryGetValue("X-File-SHA256", out var sha) ? sha.Trim().ToLowerInvariant() : string.Empty;
        bool computeHash = !string.IsNullOrEmpty(expectedSha);

        Directory.CreateDirectory(ReceiveDirectory);
        // Write to a per-transfer temp file; the final unique name is chosen only at commit time
        // so a concurrent upload with the same name can never be deleted/overwritten by this one.
        string tempPath = Path.Combine(ReceiveDirectory, $".airbridge-{Guid.NewGuid():N}.part");
        string transferId = Guid.NewGuid().ToString("N")[..8];

        var sw = Stopwatch.StartNew();
        long received = 0;
        ReadOnlyMemory<byte> nextPending = ReadOnlyMemory<byte>.Empty;

        try
        {
            using var sha256 = computeHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, IoBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (contentLength > 0)
                {
                    fs.SetLength(contentLength);
                }

                // Double-buffered producer-consumer pipeline so socket reads never block on disk I/O
                var channel = Channel.CreateBounded<(byte[] Buf, int Len)>(new BoundedChannelOptions(8)
                {
                    SingleWriter = true,
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.Wait
                });

                // Linked so a disk-side failure unblocks the producer instead of deadlocking.
                using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var writerTask = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var (buf, len) in channel.Reader.ReadAllAsync(CancellationToken.None))
                        {
                            try
                            {
                                await fs.WriteAsync(buf.AsMemory(0, len), pipelineCts.Token);
                                sha256?.AppendData(buf, 0, len);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(buf);
                            }
                        }
                    }
                    catch
                    {
                        pipelineCts.Cancel();
                        throw;
                    }
                }, CancellationToken.None);

                Exception? pipelineError = null;
                try
                {
                    if (!leftoverBody.IsEmpty)
                    {
                        int initialLen = (int)Math.Min(leftoverBody.Length, contentLength);
                        if (initialLen > 0)
                        {
                            byte[] initBuf = ArrayPool<byte>.Shared.Rent(initialLen);
                            leftoverBody.Span[..initialLen].CopyTo(initBuf);
                            try
                            {
                                await channel.Writer.WriteAsync((initBuf, initialLen), pipelineCts.Token);
                            }
                            catch
                            {
                                ArrayPool<byte>.Shared.Return(initBuf);
                                throw;
                            }
                            received += initialLen;
                        }
                        if (leftoverBody.Length > initialLen)
                        {
                            nextPending = leftoverBody[initialLen..];
                        }
                    }

                    long lastReportMs = 0;
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    while (received < contentLength)
                    {
                        byte[] buf = ArrayPool<byte>.Shared.Rent(IoBufferSize);
                        int toRead = (int)Math.Min(IoBufferSize, contentLength - received);
                        int read;
                        try
                        {
                            read = await ReadWithIdleTimeoutAsync(stream, buf.AsMemory(0, toRead), ct, BodyIdleTimeoutMs, readTimeout);
                        }
                        catch
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                            throw;
                        }
                        if (read == 0)
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                            throw new EndOfStreamException("Client disconnected before full file was received.");
                        }

                        try
                        {
                            await channel.Writer.WriteAsync((buf, read), pipelineCts.Token);
                        }
                        catch
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                            throw;
                        }
                        received += read;

                        if (sw.ElapsedMilliseconds - lastReportMs >= 200)
                        {
                            lastReportMs = sw.ElapsedMilliseconds;
                            double speed = sw.Elapsed.TotalSeconds > 0 ? (received / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
                            ProgressChanged?.Invoke(new TransferProgressEvent
                            {
                                TransferId = transferId,
                                FileName = safeName,
                                Direction = TransferDirection.Receive,
                                State = TransferState.Transferring,
                                BytesTransferred = received,
                                TotalBytes = contentLength,
                                SpeedMBps = speed
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    pipelineError = ex;
                }
                finally
                {
                    channel.Writer.TryComplete(pipelineError);
                }

                try
                {
                    await writerTask;
                }
                catch (Exception writerEx)
                {
                    pipelineError ??= writerEx;
                }
                if (pipelineError != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pipelineError).Throw();
                }
                await fs.FlushAsync(ct);
            }

            string actualSha = sha256 is not null ? Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant() : string.Empty;
            bool shaMatch = string.IsNullOrEmpty(expectedSha) || string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase);
            if (!shaMatch)
            {
                try { File.Delete(tempPath); } catch { }
                ProgressChanged?.Invoke(new TransferProgressEvent
                {
                    TransferId = transferId,
                    FileName = safeName,
                    Direction = TransferDirection.Receive,
                    State = TransferState.Failed,
                    BytesTransferred = received,
                    TotalBytes = contentLength,
                    ErrorMessage = "SHA-256 checksum mismatch"
                });
                await WriteJsonAsync(stream, 422, "Unprocessable Entity", new { error = "SHA-256 checksum mismatch", actualSha }, ct, keepAlive);
                return nextPending;
            }

            string destPath = CommitTempFile(tempPath, ReceiveDirectory, safeName);

            double finalSpeed = sw.Elapsed.TotalSeconds > 0 ? (received / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = Path.GetFileName(destPath),
                Direction = TransferDirection.Receive,
                State = TransferState.Completed,
                BytesTransferred = received,
                TotalBytes = contentLength,
                SpeedMBps = finalSpeed,
                Sha256Verified = computeHash
            });

            LogMessage?.Invoke($"Received '{Path.GetFileName(destPath)}' ({received:N0} bytes) at {finalSpeed:F1} MB/s");
            await WriteJsonAsync(stream, 200, "OK", new
            {
                savedAs = Path.GetFileName(destPath),
                bytes = received,
                sha256 = actualSha,
                verified = computeHash
            }, ct, keepAlive);
            return nextPending;
        }
        catch (Exception ex)
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = safeName,
                Direction = TransferDirection.Receive,
                State = TransferState.Failed,
                BytesTransferred = received,
                TotalBytes = contentLength,
                ErrorMessage = ex.Message
            });
            throw;
        }
    }

    /// <summary>Reports which byte ranges a resumable upload already received.</summary>
    private async Task HandleUploadStatusAsync(NetworkStream stream, Dictionary<string, string> headers, CancellationToken ct, bool keepAlive = true)
    {
        PruneExpiredChunkSessions();
        if (!headers.TryGetValue("X-Transfer-Id", out var transferId) ||
            !_chunkSessions.TryGetValue(transferId, out var session))
        {
            // A finished upload still answers "everything is here", so an interrupted
            // retry can complete instantly instead of re-sending the whole file.
            if (transferId is { Length: > 0 } && _completedChunkUploads.TryGetValue(transferId, out var done))
            {
                await WriteJsonAsync(stream, 200, "OK", new
                {
                    transferId,
                    totalSize = done.TotalSize,
                    received = done.TotalSize,
                    ranges = new[] { new[] { 0L, done.TotalSize } },
                    completed = true
                }, ct, keepAlive: keepAlive);
                return;
            }

            await WriteJsonAsync(stream, 404, "Not Found", new { error = "Unknown session" }, ct, keepAlive: keepAlive);
            return;
        }

        session.Touch();
        var ranges = session.CompletedRangesSnapshot();
        long received = Interlocked.Read(ref session.BytesReceived);
        await WriteJsonAsync(stream, 200, "OK", new
        {
            transferId,
            totalSize = session.TotalSize,
            received,
            ranges = ranges.Select(r => new[] { r.Start, r.End }).ToArray()
        }, ct, keepAlive: keepAlive);
    }

    private async Task HandleUploadInitAsync(NetworkStream stream, Dictionary<string, string> headers, CancellationToken ct, bool keepAlive = true)    {
        PruneExpiredChunkSessions();

        if (!headers.TryGetValue("X-Total-Size", out var lenStr) || !long.TryParse(lenStr, out long totalSize) || totalSize < 0)
        {
            await WriteJsonAsync(stream, 400, "Bad Request", new { error = "X-Total-Size header is required" }, ct, keepAlive);
            return;
        }

        if (totalSize > MaxChunkedUploadBytes)
        {
            await WriteJsonAsync(stream, 413, "Payload Too Large", new { error = "File exceeds maximum allowed size" }, ct, keepAlive: false);
            return;
        }

        if (_chunkSessions.Count >= MaxConcurrentChunkSessions)
        {
            await WriteJsonAsync(stream, 429, "Too Many Requests", new { error = "Too many concurrent uploads" }, ct, keepAlive: false);
            return;
        }

        long inFlightBytes = 0;
        foreach (var s in _chunkSessions.Values) inFlightBytes += s.TotalSize;
        if (inFlightBytes + totalSize > MaxInFlightChunkedBytes)
        {
            await WriteJsonAsync(stream, 429, "Too Many Requests", new { error = "Too many bytes in flight" }, ct, keepAlive: false);
            return;
        }

        string rawName = headers.TryGetValue("X-File-Name", out var fn) ? Uri.UnescapeDataString(fn) : $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        string safeName = SanitizeFileName(rawName);
        Directory.CreateDirectory(ReceiveDirectory);
        // Unique temp file per session; the human-friendly name is assigned at finish.
        string tempPath = Path.Combine(ReceiveDirectory, $".airbridge-{Guid.NewGuid():N}.part");
        string transferId = Guid.NewGuid().ToString("N")[..12];

        // Do not pass preallocationSize: it eagerly allocates the full declared size on disk.
        // SetLength is enough to shape the final file; unreceived regions are detected at finish.
        var handle = File.OpenHandle(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous);
        if (totalSize > 0)
        {
            // Sparse: out-of-order chunk writes must not make NTFS zero-fill the gaps
            // between them synchronously (valid data length stays 0 otherwise).
            MarkSparse(handle);
            RandomAccess.SetLength(handle, totalSize);
        }

        var session = new ChunkedUploadSession
        {
            TransferId = transferId,
            DestPath = tempPath,
            FileName = safeName,
            TotalSize = totalSize,
            FileHandle = handle
        };
        _chunkSessions[transferId] = session;

        await WriteJsonAsync(stream, 200, "OK", new { transferId, savedAs = session.FileName }, ct, keepAlive);
    }

    private async Task<ReadOnlyMemory<byte>> HandleUploadChunkAsync(NetworkStream stream, Dictionary<string, string> headers, ReadOnlyMemory<byte> leftoverBody, CancellationToken ct, bool keepAlive = true)
    {
        if (!headers.TryGetValue("X-Transfer-Id", out var transferId) || !_chunkSessions.TryGetValue(transferId, out var session))
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "Unknown transfer session" }, ct, keepAlive);
            return ReadOnlyMemory<byte>.Empty;
        }

        if (!headers.TryGetValue("Content-Length", out var lenStr) || !long.TryParse(lenStr, out long chunkLen) || chunkLen < 0 ||
            !headers.TryGetValue("X-Chunk-Offset", out var offStr) || !long.TryParse(offStr, out long offset) || offset < 0)
        {
            await WriteJsonAsync(stream, 400, "Bad Request", new { error = "Content-Length and X-Chunk-Offset are required" }, ct, keepAlive);
            return ReadOnlyMemory<byte>.Empty;
        }

        if (chunkLen > 0 && (offset > session.TotalSize || chunkLen > session.TotalSize - offset))
        {
            // Reject out-of-bounds writes instead of extending the file past its declared size.
            // Close the connection because the request body is left unread.
            await WriteJsonAsync(stream, 416, "Range Not Satisfiable",
                new { error = "Chunk exceeds declared file size", totalSize = session.TotalSize }, ct, keepAlive: false);
            _chunkSessions.TryRemove(transferId, out _);
            session.Dispose();
            try { File.Delete(session.DestPath); } catch { }
            return ReadOnlyMemory<byte>.Empty;
        }

        session.Touch();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(IoBufferSize);
        long chunkReceived = 0;
        int buffered = 0;
        ReadOnlyMemory<byte> nextPending = ReadOnlyMemory<byte>.Empty;

        try
        {
            if (!leftoverBody.IsEmpty)
            {
                int initLen = (int)Math.Min(leftoverBody.Length, chunkLen);
                if (initLen > 0)
                {
                    if (initLen <= IoBufferSize)
                    {
                        leftoverBody.Span[..initLen].CopyTo(buffer);
                        buffered = initLen;
                    }
                    else
                    {
                        await RandomAccess.WriteAsync(session.FileHandle, leftoverBody[..initLen], offset, ct);
                        session.MarkRange(offset, initLen);
                        UpdateChunkSessionProgress(session, initLen);
                    }
                    chunkReceived += initLen;
                }
                if (leftoverBody.Length > initLen)
                {
                    nextPending = leftoverBody[initLen..];
                }
            }

            if (buffered > 0 && chunkReceived == chunkLen)
            {
                await RandomAccess.WriteAsync(session.FileHandle, buffer.AsMemory(0, buffered), offset, ct);
                session.MarkRange(offset, buffered);
                UpdateChunkSessionProgress(session, buffered);
                buffered = 0;
            }

            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (chunkReceived < chunkLen)
            {
                int toRead = (int)Math.Min(IoBufferSize - buffered, chunkLen - chunkReceived);
                int read = await ReadWithIdleTimeoutAsync(stream, buffer.AsMemory(buffered, toRead), ct, BodyIdleTimeoutMs, readTimeout);
                if (read == 0) throw new EndOfStreamException("Client disconnected mid-chunk.");

                buffered += read;
                chunkReceived += read;

                if (buffered == IoBufferSize || chunkReceived == chunkLen)
                {
                    long writePos = offset + chunkReceived - buffered;
                    await RandomAccess.WriteAsync(session.FileHandle, buffer.AsMemory(0, buffered), writePos, ct);
                    session.MarkRange(writePos, buffered);
                    UpdateChunkSessionProgress(session, buffered);
                    buffered = 0;
                }
            }

            await WriteJsonAsync(stream, 200, "OK", new { ok = true, bytes = chunkReceived }, ct, keepAlive);
            return nextPending;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void UpdateChunkSessionProgress(ChunkedUploadSession session, int delta)
    {
        // Derived from merged ranges: a retried chunk must not push the bar past 100%.
        long totalRec = session.CompletedBytes();
        Interlocked.Exchange(ref session.BytesReceived, totalRec);
        // Feed the meter with every byte, not only the bytes of a reporting interval.
        double speed = session.Speed.Add(delta);
        long nowMs = session.Stopwatch.ElapsedMilliseconds;
        bool shouldReport = false;
        lock (session.ReportLock)
        {
            if (nowMs - session.LastReportMs >= 200)
            {
                session.LastReportMs = nowMs;
                shouldReport = true;
            }
        }

        if (shouldReport)
        {
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = session.TransferId,
                FileName = session.FileName,
                Direction = TransferDirection.Receive,
                State = TransferState.Transferring,
                BytesTransferred = totalRec,
                TotalBytes = session.TotalSize,
                SpeedMBps = speed
            });
        }
    }

    private async Task HandleUploadFinishAsync(NetworkStream stream, Dictionary<string, string> headers, CancellationToken ct, bool keepAlive = true)
    {
        string finishId = headers.TryGetValue("X-Transfer-Id", out var finishTransferId) ? finishTransferId : string.Empty;

        // The peer may repeat "finish" if our reply was lost on a flaky link. Answer the
        // same way instead of 404-ing into a full re-upload of the file.
        if (finishId.Length > 0 && _completedChunkUploads.TryGetValue(finishId, out var done))
        {
            await WriteJsonAsync(stream, 200, "OK", new
            {
                savedAs = done.FileName,
                bytes = done.TotalSize,
                sha256 = done.Sha256,
                verified = done.Verified,
                repeated = true
            }, ct, keepAlive);
            return;
        }

        if (!headers.TryGetValue("X-Transfer-Id", out var transferId) || !_chunkSessions.TryRemove(transferId, out var session))
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "Unknown transfer session" }, ct, keepAlive);
            return;
        }

        string expectedSha = headers.TryGetValue("X-File-SHA256", out var sha) ? sha.Trim().ToLowerInvariant() : string.Empty;
        string actualSha = string.Empty;
        double speed = session.Stopwatch.Elapsed.TotalSeconds > 0 ? (session.TotalSize / 1_048_576.0) / session.Stopwatch.Elapsed.TotalSeconds : 0;

        string destPath = session.DestPath;
        long totalSize = session.TotalSize;
        long received = Interlocked.Read(ref session.BytesReceived);
        bool complete = session.IsComplete();
        // The digest was computed while chunks arrived; fall back to a full read only if it failed.
        string? finalSha = complete && !string.IsNullOrEmpty(expectedSha) ? session.FinalSha() : null;
        session.Dispose();

        if (!complete)
        {
            // Do not report success (or keep a zero-filled/truncated file) unless every byte arrived.
            try { File.Delete(destPath); } catch { }
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = session.TransferId,
                FileName = session.FileName,
                Direction = TransferDirection.Receive,
                State = TransferState.Failed,
                BytesTransferred = received,
                TotalBytes = totalSize,
                ErrorMessage = $"Incomplete upload: {received:N0} of {totalSize:N0} bytes"
            });
            LogMessage?.Invoke($"Rejected incomplete upload '{session.FileName}' ({received:N0}/{totalSize:N0} bytes)");
            await WriteJsonAsync(stream, 422, "Unprocessable Entity",
                new { error = "Incomplete upload", receivedBytes = received, expectedBytes = totalSize }, ct, keepAlive);
            return;
        }

        if (!string.IsNullOrEmpty(expectedSha))
        {
            // Tell the UI verification started, so a slow final hash never looks like a stall.
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = session.TransferId,
                FileName = session.FileName,
                Direction = TransferDirection.Receive,
                State = TransferState.Transferring,
                BytesTransferred = totalSize,
                TotalBytes = totalSize,
                SpeedMBps = 0
            });
            actualSha = finalSha ?? await Task.Run(() => ComputeFileSha256(destPath), ct);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(destPath);
                ProgressChanged?.Invoke(new TransferProgressEvent
                {
                    TransferId = session.TransferId,
                    FileName = session.FileName,
                    Direction = TransferDirection.Receive,
                    State = TransferState.Failed,
                    BytesTransferred = session.BytesReceived,
                    TotalBytes = session.TotalSize,
                    ErrorMessage = "SHA-256 checksum mismatch"
                });
                await WriteJsonAsync(stream, 422, "Unprocessable Entity", new { error = "SHA-256 mismatch" }, ct, keepAlive);
                return;
            }
        }

        string finalPath;
        try
        {
            finalPath = CommitTempFile(destPath, ReceiveDirectory, session.FileName);
        }
        catch (Exception ex)
        {
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = session.TransferId,
                FileName = session.FileName,
                Direction = TransferDirection.Receive,
                State = TransferState.Failed,
                BytesTransferred = session.TotalSize,
                TotalBytes = session.TotalSize,
                ErrorMessage = $"Could not finalize file: {ex.Message}"
            });
            await WriteJsonAsync(stream, 500, "Server Error", new { error = "Could not finalize file" }, ct, keepAlive);
            return;
        }

        ProgressChanged?.Invoke(new TransferProgressEvent
        {
            TransferId = session.TransferId,
            FileName = session.FileName,
            Direction = TransferDirection.Receive,
            State = TransferState.Completed,
            BytesTransferred = session.TotalSize,
            TotalBytes = session.TotalSize,
            SpeedMBps = speed,
            Sha256Verified = !string.IsNullOrEmpty(expectedSha)
        });

        LogMessage?.Invoke($"Received '{Path.GetFileName(finalPath)}' ({session.TotalSize:N0} bytes) at {speed:F1} MB/s (4-stream)");

        // Keep the result addressable for a while so a lost reply cannot restart the upload.
        _completedChunkUploads[transferId] = new CompletedChunkUpload(
            Path.GetFileName(finalPath), session.TotalSize, actualSha,
            !string.IsNullOrEmpty(expectedSha), DateTimeOffset.UtcNow);

        await WriteJsonAsync(stream, 200, "OK", new
        {
            savedAs = Path.GetFileName(finalPath),
            bytes = session.TotalSize,
            sha256 = actualSha,
            verified = !string.IsNullOrEmpty(expectedSha)
        }, ct, keepAlive);
    }

    private void PruneExpiredChunkSessions()
    {
        if (!_completedChunkUploads.IsEmpty)
        {
            var doneCutoff = DateTimeOffset.UtcNow.AddSeconds(-CompletedUploadRetentionSeconds);
            foreach (var kv in _completedChunkUploads)
            {
                if (kv.Value.CompletedAtUtc < doneCutoff)
                    _completedChunkUploads.TryRemove(kv.Key, out _);
            }
        }

        if (_chunkSessions.IsEmpty) return;
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-ChunkSessionIdleTimeoutSeconds);
        foreach (var kv in _chunkSessions)
        {
            if (kv.Value.LastActivityUtc < cutoff && _chunkSessions.TryRemove(kv.Key, out var expired))
            {
                expired.Dispose();
                try { File.Delete(expired.DestPath); } catch { }
                LogMessage?.Invoke($"Discarded idle upload session '{expired.FileName}'");
            }
        }
    }

    private int GetPinLockoutSeconds(string remoteIp)
    {
        if (string.IsNullOrEmpty(remoteIp)) return 0;
        lock (_pinAttemptLock)
        {
            if (!_pinAttempts.TryGetValue(remoteIp, out var state)) return 0;
            double remaining = (state.LockedUntilUtc - DateTimeOffset.UtcNow).TotalSeconds;
            return remaining > 0 ? (int)Math.Ceiling(remaining) : 0;
        }
    }

    private void RegisterPinFailure(string remoteIp)
    {
        if (string.IsNullOrEmpty(remoteIp)) return;
        lock (_pinAttemptLock)
        {
            var state = _pinAttempts.GetOrAdd(remoteIp, _ => new PinAttemptState());
            state.Failures++;
            if (state.Failures >= MaxPinFailuresBeforeLockout)
            {
                int exponent = Math.Min(state.Failures - MaxPinFailuresBeforeLockout, 4);
                int delaySeconds = Math.Min(300, 30 * (1 << exponent));
                state.LockedUntilUtc = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
            }

            // Bound the table if a large number of source addresses fail authentication.
            if (_pinAttempts.Count > 1024)
            {
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
                foreach (var kv in _pinAttempts)
                {
                    if (kv.Value.LockedUntilUtc < cutoff)
                    {
                        _pinAttempts.TryRemove(kv.Key, out _);
                    }
                }
            }
        }
    }

    private void ClearPinFailures(string remoteIp)
    {
        if (string.IsNullOrEmpty(remoteIp)) return;
        lock (_pinAttemptLock)
        {
            _pinAttempts.TryRemove(remoteIp, out _);
        }
    }

    public static string SanitizeFileName(string name)
    {
        string baseName = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            return $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        }
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            baseName = baseName.Replace(c, '_');
        }
        return baseName;
    }

    /// <summary>Atomically moves a completed temp file to a fresh unique name.</summary>
    private static string CommitTempFile(string tempPath, string directory, string safeName)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            string dest = GetUniqueDestinationPath(directory, safeName);
            try
            {
                File.Move(tempPath, dest, overwrite: false);
                return dest;
            }
            catch (IOException) when (attempt < 9)
            {
                // Another upload grabbed the name between check and move; try the next one.
            }
        }
        throw new IOException("Could not allocate a unique destination file name.");
    }

    public static string GetUniqueDestinationPath(string directory, string fileName)
    {        string candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int counter = 1;
        while (true)
        {
            string next = Path.Combine(directory, $"{stem} ({counter}){ext}");
            if (!File.Exists(next)) return next;
            counter++;
        }
    }

    private static async Task<(string HeaderText, ReadOnlyMemory<byte> LeftoverBody)> ReadHttpHeaderAsync(NetworkStream stream, ReadOnlyMemory<byte> pending, CancellationToken ct)
    {
        byte[] buf = new byte[Math.Max(16384, pending.Length + 4096)];
        int totalRead = 0;

        if (!pending.IsEmpty)
        {
            pending.Span.CopyTo(buf);
            totalRead = pending.Length;
            int endIdx = FindHeaderTerminator(buf.AsSpan(0, totalRead));
            if (endIdx >= 0)
            {
                string headerText = Encoding.ASCII.GetString(buf, 0, endIdx);
                int bodyStart = endIdx + 4;
                int leftoverLen = totalRead - bodyStart;
                var leftover = leftoverLen > 0 ? buf.AsMemory(bodyStart, leftoverLen).ToArray().AsMemory() : ReadOnlyMemory<byte>.Empty;
                return (headerText, leftover);
            }
        }

        while (totalRead < buf.Length)
        {
            int read = await ReadWithIdleTimeoutAsync(stream, buf.AsMemory(totalRead), ct, HeaderReadTimeoutMs);
            if (read == 0) return (string.Empty, ReadOnlyMemory<byte>.Empty);
            totalRead += read;

            int endIdx = FindHeaderTerminator(buf.AsSpan(0, totalRead));
            if (endIdx >= 0)
            {
                string headerText = Encoding.ASCII.GetString(buf, 0, endIdx);
                int bodyStart = endIdx + 4;
                int leftoverLen = totalRead - bodyStart;
                var leftover = leftoverLen > 0 ? buf.AsMemory(bodyStart, leftoverLen).ToArray().AsMemory() : ReadOnlyMemory<byte>.Empty;
                return (headerText, leftover);
            }
        }
        throw new InvalidDataException("HTTP header exceeded 16 KB.");
    }

    private static async ValueTask<int> ReadWithIdleTimeoutAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct, int timeoutMs, CancellationTokenSource? sharedTimeout = null)
    {
        // A linked CTS per read is tens of thousands of allocations for a large file;
        // callers pass one per request and the idle timer is simply reset per read.
        bool owned = sharedTimeout is null;
        CancellationTokenSource timeoutCts = sharedTimeout ?? CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            return await stream.ReadAsync(buffer, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Connection idle timeout exceeded.");
        }
        finally
        {
            if (owned) timeoutCts.Dispose();
        }
    }

    private const uint FsctlSetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    /// <summary>Marks the transfer temp file sparse so NTFS stops zero-filling gaps.</summary>
    private static void MarkSparse(SafeFileHandle handle)
    {
        try
        {
            DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch
        {
            // Non-NTFS targets simply keep their previous behavior.
        }
    }

    private void ReportChunkSessionFailure(string transferId)
    {
        if (!_chunkSessions.TryGetValue(transferId, out var session)) return;
        ProgressChanged?.Invoke(new TransferProgressEvent
        {
            TransferId = session.TransferId,
            FileName = session.FileName,
            Direction = TransferDirection.Receive,
            State = TransferState.Failed,
            BytesTransferred = session.CompletedBytes(),
            TotalBytes = session.TotalSize,
            SpeedMBps = 0,
            ErrorMessage = "Connection lost mid-transfer. Retry to resume from the last received chunk."
        });
    }

    /// <summary>Deletes .part files left behind by transfers that will never resume.</summary>
    public int PurgeStalePartFiles(TimeSpan olderThan)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(ReceiveDirectory)) return 0;
            foreach (string path in Directory.EnumerateFiles(ReceiveDirectory, ".airbridge-*.part"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < olderThan) continue;
                    File.Delete(path);
                    removed++;
                }
                catch
                {
                    // Still open elsewhere; it stays put.
                }
            }
        }
        catch
        {
            // Cleanup is opportunistic.
        }
        return removed;
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == (byte)'\r' && span[i + 1] == (byte)'\n' && span[i + 2] == (byte)'\r' && span[i + 3] == (byte)'\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static (string Path, Dictionary<string, string> Query) ParseTarget(string rawTarget)
    {
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (qIdx >= 0 && qIdx + 1 < rawTarget.Length)
        {
            string qs = rawTarget[(qIdx + 1)..];
            foreach (string pair in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    string k = Uri.UnescapeDataString(pair[..eq]);
                    string v = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    query[k] = v;
                }
            }
        }
        return (path, query);
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int code, string reason, object payload, CancellationToken ct, bool keepAlive = true, string extraHeaders = "")
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        await WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8", json, ct, keepAlive, extraHeaders);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string reason, string contentType, byte[] body, CancellationToken ct, bool keepAlive = false, string extraHeaders = "")
    {
        string conn = keepAlive ? "keep-alive" : "close";
        string header = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n{extraHeaders}Connection: {conn}\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    public void Dispose() => Stop();}
