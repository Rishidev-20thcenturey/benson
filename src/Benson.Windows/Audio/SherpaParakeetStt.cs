using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.Networking;
using SherpaOnnx;

namespace Benson.Windows.Audio;

/// <summary>
/// Offline Sherpa-ONNX Parakeet TDT 0.6B v3 (int8) speech-to-text engine:
/// - Deduplicated lazy load so concurrent warm-loads and transcriptions share one model allocation.
/// - Deferred unload while <c>_activeTranscriptions &gt; 0</c> so inference never tears down mid-decode.
/// - 99.5th-percentile AGC + soft clipping, minimum padding (18,400 samples), 1,600 trailing silence, and 240,000-sample cap.
/// - Explicit download via <see cref="DownloadModelAsync"/> (never downloads silently).
/// </summary>
public sealed class SherpaParakeetStt : IParakeetStt
{
    // Pinned lowercase hex SHA-256 of ArchiveUrl (k2-fsa/sherpa-onnx asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2).
    private const bool RequireVerifiedSha256 = true;
    public const string ExpectedArchiveSha256 = "a2bc508667e1016024d4a335627c1f3d866a0b9e70a2279fed299b18e756e3d1";

    private const string ArchiveUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2";
    private const string ExpectedArchiveDir = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8";
    private const string ExpectedArchiveDirSlash = ExpectedArchiveDir + "/";
    private const long MaxArchiveBytes = 1_610_612_736L; // 1.5 GiB
    private const int MaxRedirects = 5;
    private const int MaxTarOutputBytes = 2 * 1024 * 1024; // 2 MiB
    private const int MinInputSamples = 3_200;
    private const int MinPaddedSamples = 18_400;
    private const int TrailingSilenceSamples = 1_600;
    private const int MaxSamples = 240_000;

    private static readonly TimeSpan TarListTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TarExtractTimeout = TimeSpan.FromMinutes(5);

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    private static readonly string[] RequiredFiles =
    [
        "encoder.int8.onnx",
        "decoder.int8.onnx",
        "joiner.int8.onnx",
        "tokens.txt"
    ];

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly Action<string>? _log;

    private OfflineRecognizer? _recognizer;
    private Task<OfflineRecognizer?>? _activeLoadTask;
    private ulong _loadGeneration;
    private int _activeTranscriptions;
    private bool _pendingUnload;
    private bool? _downloadedCache;
    private string? _lastLoggedError;
    private bool _disposed;

    public SherpaParakeetStt(Action<string>? log = null)
    {
        _log = log;
    }

    public bool IsModelDownloaded
    {
        get
        {
            lock (_stateLock)
            {
                if (_downloadedCache.HasValue) return _downloadedCache.Value;
            }
            bool exists = CheckModelsExistOnDisk();
            lock (_stateLock)
            {
                _downloadedCache = exists;
            }
            return exists;
        }
    }

    public bool IsLoadedInRam
    {
        get
        {
            lock (_stateLock) return _recognizer is not null && !_pendingUnload && !_disposed;
        }
    }

    public async Task<bool> WarmLoadIfInstalledAsync(CancellationToken ct = default)
    {
        if (!IsModelDownloaded) return false;
        var rec = await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return rec is not null;
    }

    public async Task<bool> DownloadModelAsync(IProgress<string>? status = null, CancellationToken ct = default)
    {
        try
        {
            await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            status?.Report("Parakeet download cancelled.");
            return false;
        }

        string modelsDir = BensonPaths.ModelsDirectory;
        string tempArchive = Path.Combine(modelsDir, $"parakeet-tdt-{Guid.NewGuid():N}.tar.bz2.tmp");
        string stagingDir = Path.Combine(modelsDir, $".staging-{Guid.NewGuid():N}");
        try
        {
            if (_disposed) return false;
            if (CheckModelsExistOnDisk())
            {
                lock (_stateLock) _downloadedCache = true;
                status?.Report("Parakeet model already installed.");
                return true;
            }

            string systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string tarExe = string.IsNullOrEmpty(systemDir) ? string.Empty : Path.Combine(systemDir, "tar.exe");
            if (string.IsNullOrEmpty(tarExe) || !File.Exists(tarExe))
            {
                status?.Report("Windows tar.exe was not found in the system directory.");
                return false;
            }

            Directory.CreateDirectory(modelsDir);
            status?.Report("Downloading Parakeet TDT int8 (~640 MB)...");

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(20) };
            using var resp = await GetWithAllowlistedRedirectsAsync(http, ArchiveUrl, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes is > MaxArchiveBytes)
            {
                status?.Report("Parakeet archive exceeds the 1.5 GB size limit.");
                return false;
            }

            long downloaded = 0;
            long lastReportTick = Environment.TickCount64;
            byte[] buffer = new byte[131_072];
            string computedSha256;

            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dst = new FileStream(tempArchive, FileMode.Create, FileAccess.Write, FileShare.None, 131_072, useAsync: true))
                {
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        downloaded += read;
                        if (downloaded > MaxArchiveBytes)
                        {
                            status?.Report("Parakeet download exceeded the 1.5 GB size limit.");
                            return false;
                        }
                        hasher.AppendData(buffer, 0, read);
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                        long now = Environment.TickCount64;
                        if (now - lastReportTick >= 350)
                        {
                            lastReportTick = now;
                            double mb = downloaded / (1024.0 * 1024.0);
                            if (totalBytes is > 0)
                            {
                                double totalMb = totalBytes.Value / (1024.0 * 1024.0);
                                int pct = (int)Math.Clamp((downloaded * 100.0) / totalBytes.Value, 0, 100);
                                status?.Report(string.Format(CultureInfo.InvariantCulture, "Downloading Parakeet... {0}% ({1:F0}/{2:F0} MB)", pct, mb, totalMb));
                            }
                            else
                            {
                                status?.Report(string.Format(CultureInfo.InvariantCulture, "Downloading Parakeet... {0:F0} MB", mb));
                            }
                        }
                    }
                }
                computedSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            if (downloaded == 0)
            {
                status?.Report("Parakeet download was empty.");
                return false;
            }

            string expectedSha256 = ExpectedArchiveSha256.Trim();
            if (expectedSha256.Length > 0)
            {
                if (!string.Equals(computedSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    status?.Report($"Parakeet archive SHA-256 mismatch (got {computedSha256}).");
                    return false;
                }
            }
#pragma warning disable CS0162
            else if (RequireVerifiedSha256)
            {
                status?.Report($"Parakeet archive SHA-256 is not pinned (got {computedSha256}); refusing unverified download.");
                return false;
            }
            else
            {
                Trace.TraceWarning($"SherpaParakeetStt: ExpectedArchiveSha256 is empty; skipping SHA-256 verification for downloaded archive (SHA-256: {computedSha256}).");
                status?.Report($"Warning: Parakeet SHA-256 verification skipped (unpinned; got {computedSha256}).");
            }
#pragma warning restore CS0162

            status?.Report("Verifying Parakeet archive contents...");
            var listResult = await RunProcessCappedAsync(
                tarExe,
                ["-tvjf", tempArchive],
                TarListTimeout,
                MaxTarOutputBytes,
                ct).ConfigureAwait(false);

            if (!listResult.Started)
            {
                status?.Report("Failed to launch tar.exe to inspect Parakeet archive.");
                return false;
            }
            if (listResult.TimedOut)
            {
                status?.Report("Timed out inspecting Parakeet archive.");
                return false;
            }
            if (listResult.OutputTruncated)
            {
                status?.Report("Parakeet archive listing exceeded the 2 MB safety limit.");
                return false;
            }
            if (listResult.ExitCode != 0)
            {
                status?.Report($"Parakeet archive inspection failed (exit {listResult.ExitCode}): {listResult.Stderr.Trim()}");
                return false;
            }
            if (!ValidateTarListing(listResult.Stdout, out string validationError))
            {
                status?.Report($"Parakeet archive rejected: {validationError}");
                return false;
            }

            status?.Report("Extracting Parakeet model files...");
            Directory.CreateDirectory(stagingDir);
            var extractArgs = new List<string> { "--no-same-owner", "--no-same-permissions", "-xjf", tempArchive, "-C", stagingDir };
            foreach (string req in RequiredFiles)
            {
                extractArgs.Add(ExpectedArchiveDirSlash + req);
            }
            var extractResult = await RunProcessCappedAsync(
                tarExe,
                extractArgs,
                TarExtractTimeout,
                MaxTarOutputBytes,
                ct).ConfigureAwait(false);

            if (!extractResult.Started)
            {
                status?.Report("Failed to launch tar.exe to extract Parakeet archive.");
                return false;
            }
            if (extractResult.TimedOut)
            {
                status?.Report("Timed out extracting Parakeet archive.");
                return false;
            }
            if (extractResult.OutputTruncated)
            {
                status?.Report("Parakeet extraction output exceeded the 2 MB safety limit.");
                return false;
            }
            if (extractResult.ExitCode != 0)
            {
                status?.Report($"Parakeet extraction failed (exit {extractResult.ExitCode}): {extractResult.Stderr.Trim()}");
                return false;
            }

            string stagedModelDir = Path.Combine(stagingDir, ExpectedArchiveDir);
            if (!Directory.Exists(stagedModelDir) ||
                (File.GetAttributes(stagedModelDir) & FileAttributes.ReparsePoint) != 0)
            {
                status?.Report("Parakeet archive did not extract the expected model directory.");
                return false;
            }

            foreach (string file in RequiredFiles)
            {
                var fi = new FileInfo(Path.Combine(stagedModelDir, file));
                if (!fi.Exists || fi.Length == 0 || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    status?.Report($"Parakeet extracted file missing or invalid: {file}");
                    return false;
                }
            }

            string targetDir = BensonPaths.ParakeetModelDirectory;
            string? backupDir = null;
            if (Directory.Exists(targetDir))
            {
                backupDir = Path.Combine(modelsDir, $".backup-{Guid.NewGuid():N}");
                Directory.Move(targetDir, backupDir);
            }
            try
            {
                Directory.Move(stagedModelDir, targetDir);
            }
            catch
            {
                if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                {
                    try { Directory.Move(backupDir, targetDir); } catch { }
                }
                throw;
            }
            finally
            {
                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    try { Directory.Delete(backupDir, recursive: true); } catch { }
                }
            }

            bool ok = CheckModelsExistOnDisk();
            lock (_stateLock) _downloadedCache = ok;
            status?.Report(ok
                ? $"Parakeet ready (SHA-256: {computedSha256})."
                : "Parakeet extracted files failed verification.");
            return ok;
        }
        catch (OperationCanceledException)
        {
            status?.Report("Parakeet download cancelled.");
            return false;
        }
        catch (Exception ex)
        {
            bool exists = CheckModelsExistOnDisk();
            lock (_stateLock) _downloadedCache = exists;
            status?.Report($"Parakeet download failed: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(tempArchive)) File.Delete(tempArchive); } catch { }
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            try { _downloadGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private readonly record struct ProcessRunResult(
        bool Started,
        int ExitCode,
        string Stdout,
        string Stderr,
        bool TimedOut,
        bool OutputTruncated);

    private static bool IsAllowedDownloadUri(Uri uri) =>
        uri.IsAbsoluteUri &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        uri.IsDefaultPort &&
        AllowedDownloadHosts.Contains(uri.Host);

    private static async Task<HttpResponseMessage> GetWithAllowlistedRedirectsAsync(
        HttpClient http,
        string initialUrl,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri) || !IsAllowedDownloadUri(currentUri))
        {
            throw new InvalidOperationException("Download URL is not permitted.");
        }

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308)
            {
                var location = resp.Headers.Location;
                resp.Dispose();
                if (location is null)
                {
                    throw new InvalidOperationException("Redirect response missing Location header.");
                }
                if (hop == MaxRedirects)
                {
                    throw new InvalidOperationException("Too many HTTP redirects while downloading model.");
                }
                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!IsAllowedDownloadUri(nextUri))
                {
                    throw new InvalidOperationException($"Blocked redirect to disallowed host: {nextUri.Host}");
                }
                currentUri = nextUri;
                continue;
            }
            return resp;
        }

        throw new InvalidOperationException("Too many HTTP redirects while downloading model.");
    }

    private static async Task<ProcessRunResult> RunProcessCappedAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        int maxOutputBytes,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return new ProcessRunResult(false, -1, string.Empty, string.Empty, false, false);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        Task<(string Text, bool Truncated)> stdoutTask = ReadStreamCappedAsync(proc.StandardOutput.BaseStream, maxOutputBytes, proc, linkedCts.Token);
        Task<(string Text, bool Truncated)> stderrTask = ReadStreamCappedAsync(proc.StandardError.BaseStream, maxOutputBytes, proc, linkedCts.Token);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            timedOut = true;
        }

        string stdout = string.Empty;
        string stderr = string.Empty;
        bool outTrunc = false;
        bool errTrunc = false;
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            (stdout, outTrunc) = stdoutTask.Result;
            (stderr, errTrunc) = stderrTask.Result;
        }
        catch
        {
            if (stdoutTask.IsCompletedSuccessfully) (stdout, outTrunc) = stdoutTask.Result;
            if (stderrTask.IsCompletedSuccessfully) (stderr, errTrunc) = stderrTask.Result;
        }

        int exitCode = -1;
        try { if (proc.HasExited) exitCode = proc.ExitCode; } catch { }
        return new ProcessRunResult(true, exitCode, stdout, stderr, timedOut, outTrunc || errTrunc);
    }

    private static async Task<(string Text, bool Truncated)> ReadStreamCappedAsync(
        Stream stream,
        int maxBytes,
        Process proc,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[16_384];
        bool truncated = false;
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes)
                {
                    int remaining = maxBytes - (int)ms.Length;
                    if (remaining > 0) ms.Write(buf, 0, remaining);
                    truncated = true;
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    break;
                }
                ms.Write(buf, 0, read);
            }
        }
        catch
        {
        }
        return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), truncated);
    }

    private static bool ValidateTarListing(string listing, out string error)
    {
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        bool sawAnyEntry = false;

        using var reader = new StringReader(listing);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            sawAnyEntry = true;

            char modeChar = rawLine[0];
            if (modeChar is 'l' or 'h')
            {
                error = $"disallowed link entry ({modeChar})";
                return false;
            }
            if (modeChar is not ('-' or 'd'))
            {
                error = $"disallowed entry type '{modeChar}'";
                return false;
            }

            if (!TryExtractTarEntryPath(rawLine, out string entryPath))
            {
                error = "unrecognized tar listing entry";
                return false;
            }

            if (entryPath.StartsWith("./", StringComparison.Ordinal))
                entryPath = entryPath[2..];

            if (entryPath.Length == 0 ||
                entryPath.StartsWith('/') ||
                entryPath.StartsWith('\\') ||
                entryPath.Contains("..", StringComparison.Ordinal) ||
                entryPath.Contains(':') ||
                entryPath.Contains('\\') ||
                entryPath.Contains('\0'))
            {
                error = $"unsafe entry path '{entryPath}'";
                return false;
            }

            if (modeChar == 'd')
            {
                if (!string.Equals(entryPath, ExpectedArchiveDirSlash, StringComparison.Ordinal) &&
                    !string.Equals(entryPath, ExpectedArchiveDir, StringComparison.Ordinal) &&
                    !entryPath.StartsWith(ExpectedArchiveDirSlash, StringComparison.Ordinal))
                {
                    error = $"unexpected directory '{entryPath}'";
                    return false;
                }
                continue;
            }

            if (!entryPath.StartsWith(ExpectedArchiveDirSlash, StringComparison.Ordinal))
            {
                error = $"unexpected file path '{entryPath}'";
                return false;
            }

            string fileName = entryPath[ExpectedArchiveDirSlash.Length..];
            if (RequiredFiles.Contains(fileName, StringComparer.Ordinal))
            {
                seenFiles.Add(fileName);
            }
        }

        if (!sawAnyEntry || seenFiles.Count != RequiredFiles.Length)
        {
            error = "missing one or more required model files";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryExtractTarEntryPath(string line, out string entryPath)
    {
        entryPath = string.Empty;
        var spans = new List<(int Start, int Length)>(10);
        int i = 0;
        int len = line.Length;
        while (i < len && spans.Count < 10)
        {
            while (i < len && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i >= len) break;
            int start = i;
            while (i < len && line[i] != ' ' && line[i] != '\t') i++;
            spans.Add((start, i - start));
        }

        if (spans.Count >= 6)
        {
            string tok1 = line.Substring(spans[1].Start, spans[1].Length);
            string tok2 = line.Substring(spans[2].Start, spans[2].Length);
            if (tok1.Contains('/') && long.TryParse(tok2, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                entryPath = line[spans[5].Start..];
                return entryPath.Length > 0;
            }
        }

        if (spans.Count >= 9)
        {
            string tok1 = line.Substring(spans[1].Start, spans[1].Length);
            string tok4 = line.Substring(spans[4].Start, spans[4].Length);
            if (long.TryParse(tok1, NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                long.TryParse(tok4, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                entryPath = line[spans[8].Start..];
                return entryPath.Length > 0;
            }
        }

        return false;
    }

    public Task UnloadFromMemoryAsync()
    {
        OfflineRecognizer? toDispose = null;
        lock (_stateLock)
        {
            _loadGeneration++;
            _activeLoadTask = null;
            if (_activeTranscriptions > 0)
            {
                _pendingUnload = true;
                return Task.CompletedTask;
            }
            _pendingUnload = false;
            toDispose = _recognizer;
            _recognizer = null;
        }

        if (toDispose is not null)
        {
            try { toDispose.Dispose(); } catch { }
        }
        return Task.CompletedTask;
    }

    public void RemoveDownloadedModel()
    {
        _ = UnloadFromMemoryAsync();
        try
        {
            string dir = BensonPaths.ParakeetModelDirectory;
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
        lock (_stateLock)
        {
            _downloadedCache = CheckModelsExistOnDisk();
        }
    }

    public async Task<string> TranscribePcm16Async(short[] pcm16k, string wakeWord = "benson", CancellationToken ct = default)
    {
        if (pcm16k is null || pcm16k.Length < MinInputSamples || !IsModelDownloaded)
        {
            return string.Empty;
        }

        var recognizer = await AcquireForTranscriptionAsync(ct).ConfigureAwait(false);
        if (recognizer is null)
        {
            return string.Empty;
        }

        try
        {
            float[] prepared = PrepareAudioForParakeet(pcm16k);
            if (prepared.Length == 0) return string.Empty;

            string raw = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var stream = recognizer.CreateStream();
                stream.AcceptWaveform(16000, prepared);
                recognizer.Decode(stream);
                return stream.Result.Text ?? string.Empty;
            }, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(raw))
            {
                lock (_stateLock) _lastLoggedError = null;
            }
            return CloudSttClient.CleanCloudTranscript(raw, wakeWord);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            LogErrorOnce("Parakeet decode failed (falling back)", ex);
            return string.Empty;
        }
        finally
        {
            ReleaseAfterTranscription();
        }
    }

    private async Task<OfflineRecognizer?> AcquireForTranscriptionAsync(CancellationToken ct)
    {
        while (true)
        {
            lock (_stateLock)
            {
                if (_disposed) return null;
                if (_recognizer is not null)
                {
                    _pendingUnload = false;
                    _activeTranscriptions++;
                    return _recognizer;
                }
            }

            var loaded = await EnsureLoadedAsync(ct).ConfigureAwait(false);
            if (loaded is null) return null;
        }
    }

    private void ReleaseAfterTranscription()
    {
        OfflineRecognizer? toDispose = null;
        lock (_stateLock)
        {
            _activeTranscriptions = Math.Max(0, _activeTranscriptions - 1);
            if ((_pendingUnload || _disposed) && _activeTranscriptions == 0)
            {
                _pendingUnload = false;
                toDispose = _recognizer;
                _recognizer = null;
            }
        }
        if (toDispose is not null)
        {
            try { toDispose.Dispose(); } catch { }
        }
    }

    private async Task<OfflineRecognizer?> EnsureLoadedAsync(CancellationToken ct)
    {
        Task<OfflineRecognizer?> loadTask;
        lock (_stateLock)
        {
            if (_disposed) return null;
            _pendingUnload = false;
            if (_recognizer is not null) return _recognizer;
            if (_activeLoadTask is not null)
            {
                loadTask = _activeLoadTask;
            }
            else
            {
                ulong gen = _loadGeneration;
                loadTask = Task.Run(() => CreateRecognizer(gen));
                _activeLoadTask = loadTask;
            }
        }

        try
        {
            return await loadTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private OfflineRecognizer? CreateRecognizer(ulong expectedGeneration)
    {
        OfflineRecognizer? created = null;
        try
        {
            string dir = BensonPaths.ParakeetModelDirectory;
            if (!CheckModelsExistOnDisk())
            {
                lock (_stateLock)
                {
                    _downloadedCache = false;
                    if (_loadGeneration == expectedGeneration) _activeLoadTask = null;
                }
                return null;
            }

            var cfg = new OfflineRecognizerConfig();
            cfg.FeatConfig.SampleRate = 16000;
            // nvidia/parakeet-tdt-0.6b-v3 FastConformer expects 128 log-mel filterbank bins.
            cfg.FeatConfig.FeatureDim = 128;
            cfg.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
            cfg.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
            cfg.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
            cfg.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
            cfg.ModelConfig.ModelType = "nemo_transducer";
            cfg.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            cfg.ModelConfig.Provider = "cpu";
            cfg.ModelConfig.Debug = 0;
            cfg.DecodingMethod = "greedy_search";

            created = new OfflineRecognizer(cfg);
            bool keep;
            lock (_stateLock)
            {
                keep = !_disposed && _loadGeneration == expectedGeneration;
                if (keep)
                {
                    _recognizer = created;
                    _activeLoadTask = null;
                    _lastLoggedError = null;
                }
            }

            if (!keep)
            {
                created.Dispose();
                return null;
            }
            return created;
        }
        catch (Exception ex)
        {
            LogErrorOnce("Parakeet load failed (falling back)", ex);
            try { created?.Dispose(); } catch { }
            lock (_stateLock)
            {
                if (_loadGeneration == expectedGeneration) _activeLoadTask = null;
            }
            return null;
        }
    }

    private void LogErrorOnce(string prefix, Exception ex)
    {
        if (_log is null) return;
        string msg = $"{prefix}: {ex.Message}";
        bool shouldEmit;
        lock (_stateLock)
        {
            shouldEmit = !string.Equals(_lastLoggedError, msg, StringComparison.Ordinal);
            if (shouldEmit) _lastLoggedError = msg;
        }
        if (shouldEmit)
        {
            try { _log(msg); } catch { }
        }
    }

    private static float[] PrepareAudioForParakeet(short[] pcm16k) =>
        SttAudioHelpers.PrepareParakeetAudio(pcm16k, MinPaddedSamples, TrailingSilenceSamples, MaxSamples);

    private static bool CheckModelsExistOnDisk()
    {
        try
        {
            string dir = BensonPaths.ParakeetModelDirectory;
            if (!Directory.Exists(dir)) return false;
            foreach (string file in RequiredFiles)
            {
                var fi = new FileInfo(Path.Combine(dir, file));
                if (!fi.Exists || fi.Length == 0) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        OfflineRecognizer? toDispose = null;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _loadGeneration++;
            _activeLoadTask = null;
            if (_activeTranscriptions == 0)
            {
                toDispose = _recognizer;
                _recognizer = null;
            }
            else
            {
                _pendingUnload = true;
            }
        }
        try { toDispose?.Dispose(); } catch { }
        _downloadGate.Dispose();
    }
}
