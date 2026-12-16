using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AirBridge.Windows.Models;

namespace AirBridge.Windows.Services;

public sealed class TransferClientService : IDisposable
{
    private const int IoBufferSize = 1024 * 1024;
    private const int SocketBufferSize = 4 * 1024 * 1024;
    private const long MaxTransferBytes = 64L * 1024 * 1024 * 1024;

    public int ParallelStreams { get; set; } = 4;
    public long ParallelThresholdBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Long-lived token that lets reconnects skip the rotating PIN.</summary>
    public string TrustToken { get; set; } = string.Empty;

    /// <summary>Token the peer offered after authenticating us, so we can trust it back.</summary>
    public string LastTrustOffer { get; private set; } = string.Empty;

    private readonly TransferPauseGate _pauseGate = new();

    public bool IsPaused => _pauseGate.IsPaused;

    /// <summary>Stops dispatching new chunks; running ones finish and the session is kept.</summary>
    public void Pause() => _pauseGate.Pause();

    /// <summary>Continues from the next unsent chunk.</summary>
    public void Resume() => _pauseGate.Resume();

    private void AddAuth(HttpRequestMessage req, string pin)    {
        req.Headers.Add("X-AirBridge-Pin", pin);
        if (!string.IsNullOrWhiteSpace(TrustToken))
        {
            req.Headers.Add("X-AirBridge-Trust", TrustToken);
        }
    }

    /// <summary>Best-effort removal of a token on the peer before forgetting it locally.</summary>
    public async Task RevokeTrustAsync(string host, int port, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/api/info");
            req.Headers.Add("X-AirBridge-Trust", token);
            req.Headers.Add("X-AirBridge-Forget-Trust", token);
            using var res = await _http.SendAsync(req, ct);
        }
        catch
        {
            // The peer may be offline; forgetting locally is still valid.
        }
    }

    private sealed class ResumeState
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public string Name { get; set; } = string.Empty;
        public long Size { get; set; }
        public string TransferId { get; set; } = string.Empty;
    }

    private static string ResumeFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirBridge", "resume.json");

    private static ResumeState? LoadResume()
    {
        try
        {
            return File.Exists(ResumeFilePath)
                ? JsonSerializer.Deserialize<ResumeState>(File.ReadAllText(ResumeFilePath))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveResume(ResumeState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResumeFilePath)!);
            File.WriteAllText(ResumeFilePath, JsonSerializer.Serialize(state));
        }
        catch
        {
        }
    }

    private static void ClearResume()
    {
        try
        {
            File.Delete(ResumeFilePath);
        }
        catch
        {
        }
    }

    private async Task<List<(long Start, long End)>?> QueryUploadStatusAsync(
        string host, int port, string pin, string transferId, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/api/upload-status");
            AddAuth(req, pin);
            req.Headers.Add("X-Transfer-Id", transferId);
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("ranges", out var rangesEl)) return null;
            var ranges = new List<(long Start, long End)>();
            foreach (var range in rangesEl.EnumerateArray())
            {
                long[] parts = range.EnumerateArray().Select(v => v.GetInt64()).ToArray();
                if (parts.Length >= 2) ranges.Add((parts[0], parts[1]));
            }
            return ranges;
        }
        catch
        {
            return null;
        }
    }

    private static List<long> BuildMissingOffsets(long totalSize, long chunkSize, List<(long Start, long End)> ranges)
    {
        var offsets = new List<long>();
        for (long offset = 0; offset < totalSize; offset += chunkSize)
        {
            long len = Math.Min(chunkSize, totalSize - offset);
            bool covered = ranges.Any(r => r.Start <= offset && r.End >= offset + len);
            if (!covered) offsets.Add(offset);
        }
        return offsets;
    }

    private readonly HttpClient _http;

    public event Action<TransferProgressEvent>? ProgressChanged;

    public TransferClientService()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 12,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                    ReceiveBufferSize = SocketBufferSize,
                    SendBufferSize = SocketBufferSize
                };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static PairingPayload ParsePairingInput(string input)
    {
        string trimmed = input.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            return JsonSerializer.Deserialize<PairingPayload>(trimmed)
                ?? throw new FormatException("Invalid JSON pairing payload.");
        }

        if (trimmed.StartsWith("airbridge://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(trimmed);
            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    query[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
                }
            }

            return new PairingPayload
            {
                Ssid = query.GetValueOrDefault("ssid"),
                Password = query.GetValueOrDefault("pass"),
                Host = query.GetValueOrDefault("host") ?? string.Empty,
                Port = int.TryParse(query.GetValueOrDefault("port"), out int p) ? p : 57890,
                Pin = query.GetValueOrDefault("pin") ?? string.Empty,
                Band = query.GetValueOrDefault("band") ?? "Auto",
                DeviceName = query.GetValueOrDefault("device") ?? "Android"
            };
        }

        throw new FormatException("Expected JSON or airbridge:// pairing payload.");
    }

    public async Task<PeerInfoResponse> PairAsync(string host, int port, string pin, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/api/info");
        AddAuth(req, pin);

        try
        {
            using var res = await _http.SendAsync(req, ct);
            if ((int)res.StatusCode == 429)
            {
                throw await CreatePinLockoutAsync(res, ct);
            }
            res.EnsureSuccessStatusCode();
            if (res.Headers.TryGetValues("X-AirBridge-Trust-Offer", out var offers))
            {
                string? offer = offers.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(offer)) LastTrustOffer = offer;
            }
            string json = await res.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<PeerInfoResponse>(json) ?? new PeerInfoResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out connecting to {host}:{port}. Check that AirBridge is open on your phone and Phone IP / PIN match.");
        }
    }

    /// <summary>
    /// A locked-out peer answers 429 with {"error": "...", "retryAfter": seconds}. Surface the
    /// wait so callers can stop retrying instead of hammering the phone with more PIN attempts.
    /// </summary>
    private static async Task<PeerPinLockedOutException> CreatePinLockoutAsync(HttpResponseMessage res, CancellationToken ct)
    {
        int retryAfter = 30;
        try
        {
            string body = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("retryAfter", out var el) &&
                el.TryGetInt32(out int seconds) && seconds > 0)
            {
                retryAfter = seconds;
            }
        }
        catch
        {
            // Best effort: keep the shortest lockout if the body is not the expected JSON.
        }
        return new PeerPinLockedOutException(retryAfter);
    }

    public async Task<List<SharedFileEntry>> ListRemoteFilesAsync(string host, int port, string pin, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/api/files");
        AddAuth(req, pin);

        try
        {
            using var res = await _http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            string json = await res.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<List<SharedFileEntry>>(json) ?? [];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out listing files from {host}:{port}. Verify Phone IP and PIN.");
        }
    }

    public async Task UploadFileAsync(string host, int port, string pin, string filePath, CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists) throw new FileNotFoundException("File not found.", filePath);

        if (fi.Length >= ParallelThresholdBytes)
        {
            await UploadParallelAsync(host, port, pin, fi, ct);
            return;
        }

        string sha256 = await Task.Run(() => TransferServerService.ComputeFileSha256(filePath), ct);
        string transferId = Guid.NewGuid().ToString("N")[..8];

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var content = new ProgressStreamContent(fs, fi.Length, IoBufferSize, _pauseGate, (sent, speed) =>
        {
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = fi.Name,
                Direction = TransferDirection.Send,
                State = TransferState.Transferring,
                BytesTransferred = sent,
                TotalBytes = fi.Length,
                SpeedMBps = speed
            });
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{port}/api/upload")
        {
            Content = content
        };
        AddAuth(req, pin);
        req.Headers.Add("X-File-Name", Uri.EscapeDataString(fi.Name));
        req.Headers.Add("X-File-Size", fi.Length.ToString());
        req.Headers.Add("X-File-SHA256", sha256);

        try
        {
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                string err = await res.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException($"Upload failed ({(int)res.StatusCode}): {err}");
            }

            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = fi.Name,
                Direction = TransferDirection.Send,
                State = TransferState.Completed,
                BytesTransferred = fi.Length,
                TotalBytes = fi.Length,
                SpeedMBps = content.LastSpeedMBps,
                Sha256Verified = true
            });
        }
        catch (Exception ex)
        {
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = fi.Name,
                Direction = TransferDirection.Send,
                State = ex is OperationCanceledException && ct.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed,
                BytesTransferred = content.BytesSent,
                TotalBytes = fi.Length,
                ErrorMessage = ex.Message
            });
            throw;
        }
    }

    private async Task UploadParallelAsync(string host, int port, string pin, FileInfo fi, CancellationToken ct)
    {
        long chunkSize = fi.Length >= 64L * 1024 * 1024 ? 16L * 1024 * 1024 : 8L * 1024 * 1024;

        // Resume an interrupted upload to the same peer when its session survives.
        List<(long Start, long End)>? ranges = null;
        string remoteTransferId = string.Empty;
        var saved = LoadResume();
        if (saved is not null && saved.Host == host && saved.Port == port &&
            saved.Name == fi.Name && saved.Size == fi.Length)
        {
            ranges = await QueryUploadStatusAsync(host, port, pin, saved.TransferId, ct);
            if (ranges is not null) remoteTransferId = saved.TransferId;
        }
        if (ranges is null)
        {
            using var initReq = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{port}/api/upload-init");
            AddAuth(initReq, pin);
            initReq.Headers.Add("X-File-Name", Uri.EscapeDataString(fi.Name));
            initReq.Headers.Add("X-Total-Size", fi.Length.ToString());

            using var initRes = await _http.SendAsync(initReq, ct);
            initRes.EnsureSuccessStatusCode();
            using var initDoc = JsonDocument.Parse(await initRes.Content.ReadAsStringAsync(ct));
            remoteTransferId = initDoc.RootElement.GetProperty("transferId").GetString()!;
            ranges = [];
        }

        // Skip chunks the peer already has; partially covered chunks are re-sent intact.
        var offsets = BuildMissingOffsets(fi.Length, chunkSize, ranges);
        string uiId = remoteTransferId;
        var sw = Stopwatch.StartNew();
        // Seed with the resumed bytes so the progress bar starts where the peer is.
        long totalSent = ranges.Sum(r => r.End - r.Start);
        long lastReportMs = 0;
        object reportLock = new();
        var speedMeter = new SpeedMeter();
        long nextIndex = 0;
        using var handle = File.OpenHandle(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // Hash concurrently with the transfer so finish can be verified without an extra stall.
        Task<string> shaTask = Task.Run(() => TransferServerService.ComputeFileSha256(fi.FullName));

        try
        {
            var workers = Enumerable.Range(0, ParallelStreams).Select(_ => Task.Run(async () =>
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent((int)chunkSize);
                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        await _pauseGate.WaitAsync(ct);
                        long index = Interlocked.Increment(ref nextIndex) - 1;
                        if (index >= offsets.Count) break;
                        long offset = offsets[(int)index];

                        int len = (int)Math.Min(chunkSize, fi.Length - offset);
                        int readTotal = 0;
                        while (readTotal < len)
                        {
                            int r = await RandomAccess.ReadAsync(handle, buf.AsMemory(readTotal, len - readTotal), offset + readTotal, ct);
                            if (r == 0) break;
                            readTotal += r;
                        }

                        // Brief Wi-Fi dropouts should retry the same chunk, not restart.
                        int attempts = 0;
                        while (true)
                        {
                            try
                            {
                                var chunkContent = new ByteArrayContent(buf, 0, readTotal);
                                chunkContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                                using var chunkReq = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{port}/api/upload-chunk")
                                {
                                    Content = chunkContent
                                };
                                AddAuth(chunkReq, pin);
                                chunkReq.Headers.Add("X-Transfer-Id", remoteTransferId);
                                chunkReq.Headers.Add("X-Chunk-Offset", offset.ToString());

                                using var chunkRes = await _http.SendAsync(chunkReq, ct);
                                chunkRes.EnsureSuccessStatusCode();
                                break;
                            }
                            catch (Exception) when (!ct.IsCancellationRequested && ++attempts < 3)
                            {
                                await Task.Delay(500 * attempts, ct);
                            }
                        }

                        long cur = Interlocked.Add(ref totalSent, readTotal);
                        double speedNow = speedMeter.Add(readTotal);
                        long ms = sw.ElapsedMilliseconds;
                        bool report = false;
                        lock (reportLock)
                        {
                            if (ms - lastReportMs >= 200)
                            {
                                lastReportMs = ms;
                                report = true;
                            }
                        }
                        if (report)
                        {
                            double speed = speedNow;
                            ProgressChanged?.Invoke(new TransferProgressEvent
                            {
                                TransferId = uiId,
                                FileName = fi.Name,
                                Direction = TransferDirection.Send,
                                State = TransferState.Transferring,
                                BytesTransferred = cur,
                                TotalBytes = fi.Length,
                                SpeedMBps = speed
                            });
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }, ct)).ToArray();

            try
            {
                await Task.WhenAll(workers);
            }
            catch
            {
                // Keep the session so the next attempt resumes from the last received chunk.
                SaveResume(new ResumeState
                {
                    Host = host,
                    Port = port,
                    Name = fi.Name,
                    Size = fi.Length,
                    TransferId = remoteTransferId
                });
                throw;
            }

            string finalSha = await shaTask;
            using var finReq = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{port}/api/upload-finish");
            AddAuth(finReq, pin);
            finReq.Headers.Add("X-Transfer-Id", remoteTransferId);
            finReq.Headers.Add("X-File-SHA256", finalSha);
            using var finRes = await _http.SendAsync(finReq, ct);
            finRes.EnsureSuccessStatusCode();
            ClearResume();

            double finalSpeed = ranges.Count > 0
                ? speedMeter.Add(0)
                : sw.Elapsed.TotalSeconds > 0 ? (fi.Length / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = uiId,
                FileName = fi.Name,
                Direction = TransferDirection.Send,
                State = TransferState.Completed,
                BytesTransferred = fi.Length,
                TotalBytes = fi.Length,
                SpeedMBps = finalSpeed,
                Sha256Verified = true
            });
        }
        catch (Exception ex)
        {
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = uiId,
                FileName = fi.Name,
                Direction = TransferDirection.Send,
                State = ex is OperationCanceledException && ct.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed,
                BytesTransferred = totalSent,
                TotalBytes = fi.Length,
                ErrorMessage = ex.Message
            });
            throw;
        }
    }

    public async Task<string> DownloadFileAsync(string host, int port, string pin, SharedFileEntry remoteFile, string destinationDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(destinationDirectory);
        string safeName = TransferServerService.SanitizeFileName(remoteFile.Name);
        string destPath = TransferServerService.GetUniqueDestinationPath(destinationDirectory, safeName);

        if (remoteFile.Size >= ParallelThresholdBytes)
        {
            return await DownloadParallelAsync(host, port, pin, remoteFile, destPath, ct);
        }

        string transferId = Guid.NewGuid().ToString("N")[..8];
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/api/files/{Uri.EscapeDataString(remoteFile.Id)}");
        AddAuth(req, pin);

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        long total = res.Content.Headers.ContentLength ?? remoteFile.Size;
        if (total < 0 || total > MaxTransferBytes)
        {
            throw new InvalidDataException($"Refusing suspicious download size: {total} bytes");
        }
        string expectedSha = res.Headers.TryGetValues("X-File-SHA256", out var vals)
            ? vals.FirstOrDefault() ?? remoteFile.Sha256
            : remoteFile.Sha256;

        long received = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(IoBufferSize);

        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var netStream = await res.Content.ReadAsStreamAsync(ct);
            await using (var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, IoBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (total > 0) fs.SetLength(total);

                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    if (_pauseGate.IsPaused) await _pauseGate.WaitAsync(ct);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);
                    received += read;

                    if (sw.ElapsedMilliseconds - lastReportMs >= 200)
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        double speed = sw.Elapsed.TotalSeconds > 0 ? (received / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
                        ProgressChanged?.Invoke(new TransferProgressEvent
                        {
                            TransferId = transferId,
                            FileName = Path.GetFileName(destPath),
                            Direction = TransferDirection.Receive,
                            State = TransferState.Transferring,
                            BytesTransferred = received,
                            TotalBytes = total,
                            SpeedMBps = speed
                        });
                    }
                }
                await fs.FlushAsync(ct);
            }

            if (total > 0 && received != total)
            {
                File.Delete(destPath);
                throw new InvalidDataException($"Downloaded {received} of {total} bytes.");
            }

            string actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(destPath);
                throw new InvalidDataException("SHA-256 verification failed on downloaded file.");
            }

            double finalSpeed = sw.Elapsed.TotalSeconds > 0 ? (received / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = Path.GetFileName(destPath),
                Direction = TransferDirection.Receive,
                State = TransferState.Completed,
                BytesTransferred = received,
                TotalBytes = total,
                SpeedMBps = finalSpeed,
                Sha256Verified = !string.IsNullOrEmpty(expectedSha)
            });

            return destPath;
        }
        catch (Exception ex)
        {
            if (File.Exists(destPath))
            {
                try { File.Delete(destPath); } catch { }
            }
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = Path.GetFileName(destPath),
                Direction = TransferDirection.Receive,
                State = ex is OperationCanceledException && ct.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed,
                BytesTransferred = received,
                TotalBytes = total,
                ErrorMessage = ex.Message
            });
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<string> DownloadParallelAsync(string host, int port, string pin, SharedFileEntry remoteFile, string destPath, CancellationToken ct)
    {
        long total = remoteFile.Size;
        if (total < 0 || total > MaxTransferBytes)
        {
            throw new InvalidDataException($"Refusing suspicious download size: {total} bytes");
        }

        string transferId = Guid.NewGuid().ToString("N")[..8];
        int streamCount = Math.Clamp(ParallelStreams, 1, 8);
        long chunkSize = (total + streamCount - 1) / streamCount;
        long totalReceived = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = 0;
        object reportLock = new();

        try
        {
            using (var fileHandle = File.OpenHandle(destPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous))
            {
                RandomAccess.SetLength(fileHandle, total);

                async Task DownloadSliceAsync(long start, long end)
                {
                    long expectedLength = end - start + 1;

                    using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/api/files/{Uri.EscapeDataString(remoteFile.Id)}");
                    AddAuth(req, pin);
                    req.Headers.Range = new RangeHeaderValue(start, end);

                    using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if ((int)res.StatusCode != 206)
                    {
                        throw new InvalidDataException($"Range download expected 206, got {(int)res.StatusCode}.");
                    }

                    var contentRange = res.Content.Headers.ContentRange;
                    if (contentRange is null || contentRange.From != start || contentRange.To != end ||
                        (contentRange.Length.HasValue && contentRange.Length.Value != total))
                    {
                        throw new InvalidDataException("Server returned a mismatched Content-Range for a range request.");
                    }

                    await using var net = await res.Content.ReadAsStreamAsync(ct);
                    byte[] buf = ArrayPool<byte>.Shared.Rent(IoBufferSize);
                    try
                    {
                        long offset = start;
                        long remaining = expectedLength;
                        int buffered = 0;
                        while (remaining > 0)
                        {
                            if (_pauseGate.IsPaused) await _pauseGate.WaitAsync(ct);
                            int toRead = (int)Math.Min(IoBufferSize - buffered, remaining);
                            int read = await net.ReadAsync(buf.AsMemory(buffered, toRead), ct);
                            if (read == 0) break;

                            buffered += read;
                            remaining -= read;

                            // TCP hands us 16-64 KB at a time; write in 1 MB batches.
                            if (buffered == IoBufferSize || remaining == 0)
                            {
                                await RandomAccess.WriteAsync(fileHandle, buf.AsMemory(0, buffered), offset, ct);
                                offset += buffered;
                                buffered = 0;
                            }

                            long cur = Interlocked.Add(ref totalReceived, read);
                            long ms = sw.ElapsedMilliseconds;
                            bool report = false;
                            lock (reportLock)
                            {
                                if (ms - lastReportMs >= 200)
                                {
                                    lastReportMs = ms;
                                    report = true;
                                }
                            }
                            if (report)
                            {
                                double speed = sw.Elapsed.TotalSeconds > 0 ? (cur / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
                                ProgressChanged?.Invoke(new TransferProgressEvent
                                {
                                    TransferId = transferId,
                                    FileName = Path.GetFileName(destPath),
                                    Direction = TransferDirection.Receive,
                                    State = TransferState.Transferring,
                                    BytesTransferred = cur,
                                    TotalBytes = total,
                                    SpeedMBps = speed
                                });
                            }
                        }

                        if (remaining != 0)
                        {
                            throw new EndOfStreamException($"Range slice ended {remaining} bytes early.");
                        }

                        // The response must not exceed the requested slice.
                        byte[] extra = new byte[1];
                        if (await net.ReadAsync(extra, ct) > 0)
                        {
                            throw new InvalidDataException("Server sent more data than the requested range.");
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }

                var pending = Enumerable.Range(0, streamCount).Select(idx => idx * chunkSize).Where(s => s < total).ToList();
                for (int round = 0; round < 3 && pending.Count > 0; round++)
                {
                    var results = await Task.WhenAll(pending.Select(s => Task.Run(async () =>
                    {
                        await _pauseGate.WaitAsync(ct);
                        try
                        {
                            await DownloadSliceAsync(s, Math.Min(total - 1, s + chunkSize - 1));
                            return (offset: s, ok: true);
                        }
                        catch (Exception) when (!ct.IsCancellationRequested)
                        {
                            return (offset: s, ok: false);
                        }
                    }, ct)));
                    pending = results.Where(r => !r.ok).Select(r => r.offset).ToList();
                    if (pending.Count > 0)
                    {
                        await Task.Delay(500, ct);
                    }
                }
                if (pending.Count > 0)
                {
                    throw new IOException("Range download failed after 3 attempts.");
                }
            }

            // All slices succeeded (the retry loop throws otherwise). totalReceived can
            // over-count retried slices, so it is only used for progress, never as a gate.

            if (!string.IsNullOrEmpty(remoteFile.Sha256))
            {
                string actualSha = await Task.Run(() => TransferServerService.ComputeFileSha256(destPath), ct);
                if (!string.Equals(actualSha, remoteFile.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(destPath);
                    throw new InvalidDataException("SHA-256 verification failed on downloaded file.");
                }
            }

            double finalSpeed = sw.Elapsed.TotalSeconds > 0 ? (total / 1_048_576.0) / sw.Elapsed.TotalSeconds : 0;
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = Path.GetFileName(destPath),
                Direction = TransferDirection.Receive,
                State = TransferState.Completed,
                BytesTransferred = total,
                TotalBytes = total,
                SpeedMBps = finalSpeed,
                Sha256Verified = !string.IsNullOrEmpty(remoteFile.Sha256)
            });

            return destPath;
        }
        catch (Exception ex)
        {
            if (File.Exists(destPath))
            {
                try { File.Delete(destPath); } catch { }
            }
            ProgressChanged?.Invoke(new TransferProgressEvent
            {
                TransferId = transferId,
                FileName = Path.GetFileName(destPath),
                Direction = TransferDirection.Receive,
                State = ex is OperationCanceledException && ct.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed,
                BytesTransferred = totalReceived,
                TotalBytes = total,
                ErrorMessage = ex.Message
            });
            throw;
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class ProgressStreamContent(
        Stream source,
        long length,
        int bufferSize,
        TransferPauseGate pauseGate,
        Action<long, double> onProgress) : HttpContent
    {
        public long BytesSent { get; private set; }
        public double LastSpeedMBps { get; private set; }

        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
        {
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            var sw = Stopwatch.StartNew();
            var speedMeter = new SpeedMeter();
            long lastReportMs = 0;

            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    // The request token makes Cancel work even while paused.
                    await pauseGate.WaitAsync(cancellationToken);
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    BytesSent += read;
                    LastSpeedMBps = speedMeter.Add(read);

                    if (sw.ElapsedMilliseconds - lastReportMs >= 200)
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        onProgress(BytesSent, LastSpeedMBps);
                    }
                }
                await stream.FlushAsync();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}

/// <summary>
/// The peer temporarily refused requests because this IP failed the PIN too many times.
/// <see cref="RetryAfterSeconds"/> is the wait the phone reported.
/// </summary>
public sealed class PeerPinLockedOutException(int retryAfterSeconds)
    : Exception($"Too many invalid PIN attempts; the phone is locked for {retryAfterSeconds} s.")
{
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}
