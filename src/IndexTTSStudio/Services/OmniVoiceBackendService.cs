using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IndexTTSStudio.Helpers;
using IndexTTSStudio.Models;
using NAudio.Wave;

namespace IndexTTSStudio.Services;

/// <summary>OmniVoice sampling settings; unlike Echo-TTS they go with each request, so changing them costs no reload.</summary>
public record OmniVoiceSettings(int Steps, float Guidance, float Speed, int? Seed);

/// <summary>
/// OmniVoice (k2-fsa) as a speech engine: clones a voice sample like Echo-TTS and IndexTTS-2. It runs
/// python/voicedesign_server.py (<c>/api/speak</c>) from the OmniVoice voice designer's venv and model, so
/// installing that designer on the Setup page installs this engine too. Its own process and port, so the
/// designer and the engine never share state. Loads on the first generation (~10 s) and stays loaded.
/// OmniVoice needs to know what a sample says: library voices made with the designer carry their
/// transcript; for any other sample the server transcribes it once with Whisper, and the transcript is
/// saved with the voice so that only happens the first time.
/// </summary>
public class OmniVoiceBackendService : IDisposable
{
    private const int MaxLogChars = 2_000_000;

    private readonly int _port;
    private readonly SettingsService _settingsService;
    private readonly VoiceLibraryService _voiceLibrary;
    private readonly HttpClient _probe = new() { Timeout = TimeSpan.FromSeconds(5) };
    // Long texts are generated in chunks; a first sample without a transcript also downloads Whisper
    private readonly HttpClient _http = new() { Timeout = GpuInfo.GenerationTimeout };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StringBuilder _fullLog = new();
    private readonly object _logLock = new();

    private Process? _process;

    /// <summary>Raised (on a worker thread) when the server finishes loading or stops.</summary>
    public event Action? StateChanged;

    public bool IsRunning => _process is { HasExited: false };
    public bool IsReady { get; private set; }
    public string FullLog { get { lock (_logLock) return _fullLog.ToString(); } }

    public static bool IsInstalled => VoiceDesigners.OmniVoice.IsInstalled;

    private string BaseUrl => $"http://127.0.0.1:{_port}";

    public OmniVoiceBackendService(SettingsService settingsService, VoiceLibraryService voiceLibrary)
    {
        _settingsService = settingsService;
        _voiceLibrary = voiceLibrary;
        _port = settingsService.Settings.OmniVoiceApiPort;
    }

    private void AppendLog(string prefix, string line)
    {
        lock (_logLock)
        {
            if (_fullLog.Length > MaxLogChars)
                _fullLog.Remove(0, _fullLog.Length - MaxLogChars / 2);
            _fullLog.Append(prefix).AppendLine(line);
        }
    }

    /// <summary>Says <paramref name="text"/> in the voice of <paramref name="voicePath"/> and saves the WAV like the other engines.</summary>
    public async Task<TTSResponse> GenerateAsync(string text, string voicePath, OmniVoiceSettings settings,
        Action<string>? onStatus = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsReady || !IsRunning)
            {
                onStatus?.Invoke("Loading OmniVoice...");
                await StartAsync(ct).ConfigureAwait(false);
            }

            var voice = FindLibraryVoice(voicePath);
            var transcript = string.IsNullOrWhiteSpace(voice?.Transcript) ? null : voice!.Transcript;
            onStatus?.Invoke(transcript == null
                ? "Transcribing the voice sample (first time only), then generating..."
                : "Generating speech...");

            using var response = await _http.PostAsJsonAsync($"{BaseUrl}/api/speak", new
            {
                text,
                ref_audio = PrepareSample(voicePath),
                ref_text = transcript,
                seed = settings.Seed,
                num_step = settings.Steps,
                guidance_scale = settings.Guidance,
                speed = settings.Speed,
            }, ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new TTSResponse { Success = false, ErrorMessage = ExtractDetail(error) };
            }

            // A Whisper transcript: keep it with the library voice so the next line skips transcribing
            if (voice != null && transcript == null && response.Headers.TryGetValues("X-Ref-Text", out var refTexts))
            {
                var heard = Uri.UnescapeDataString(refTexts.First()).Trim();
                if (heard.Length > 0)
                {
                    try { _voiceLibrary.SetTranscript(voice.FilePath, heard); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
                }
            }

            var jobId = OutputHelper.NewJobId();
            var audioData = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var outputPath = await OutputHelper.SaveAsync(audioData, jobId,
                _settingsService.Settings.OutputDirectory, ct).ConfigureAwait(false);
            return new TTSResponse { Success = true, AudioFilePath = outputPath, JobId = jobId };
        }
        finally
        {
            _gate.Release();
        }
    }

    private VoiceProfile? FindLibraryVoice(string voicePath)
    {
        var full = Path.GetFullPath(voicePath);
        return _voiceLibrary.GetVoices().FirstOrDefault(v =>
            string.Equals(Path.GetFullPath(v.FilePath), full, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>OmniVoice reads WAV without ffmpeg; MP3/FLAC samples are converted once (by path and date).</summary>
    private static string PrepareSample(string voicePath)
    {
        var fullPath = Path.GetFullPath(voicePath);
        if (Path.GetExtension(fullPath).Equals(".wav", StringComparison.OrdinalIgnoreCase)) return fullPath;

        var key = $"{fullPath.ToLowerInvariant()}|{File.GetLastWriteTimeUtc(fullPath).Ticks}";
        var name = "v" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        var dir = Path.Combine(PathHelper.OmniVoiceDesignDir, "voice-cache");
        Directory.CreateDirectory(dir);
        var wavPath = Path.Combine(dir, name + ".wav");
        if (!File.Exists(wavPath))
        {
            var tmp = wavPath + ".tmp";
            using (var reader = new MediaFoundationReader(fullPath))
                WaveFileWriter.CreateWaveFile(tmp, reader);
            File.Move(tmp, wavPath, overwrite: true);
        }
        return wavPath;
    }

    private static string ExtractDetail(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
                return d.GetString() ?? body;
        }
        catch (JsonException) { }
        return string.IsNullOrWhiteSpace(body) ? "OmniVoice failed" : body;
    }

    private async Task StartAsync(CancellationToken ct)
    {
        if (!IsInstalled)
            throw new InvalidOperationException("OmniVoice isn't installed. Install the OmniVoice voice designer from the Setup page.");

        await StopAsync().ConfigureAwait(false);
        await ShutdownStaleServerAsync(ct).ConfigureAwait(false);

        var info = VoiceDesigners.OmniVoice;
        var psi = new ProcessStartInfo
        {
            FileName = info.Python,
            WorkingDirectory = info.WorkDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { PathHelper.VoiceDesignServerScript, "--engine", info.EngineArg,
                     "--port", _port.ToString(), "--model-dir", info.ModelDir })
            psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUTF8"] = "1";
        // Not HF_HUB_OFFLINE (unlike the designer): a sample without a transcript needs Whisper, which
        // downloads once into the Hugging Face cache. The OmniVoice model itself loads from its local folder.
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) AppendLog("[STDOUT] ", e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendLog("[STDERR] ", e.Data); };
        process.Exited += (_, _) =>
        {
            if (!ReferenceEquals(_process, process)) return;
            IsReady = false;
            StateChanged?.Invoke();
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;

        try
        {
            await WaitUntilReadyAsync(process, ct).ConfigureAwait(false);
            IsReady = true;
            StateChanged?.Invoke();
        }
        catch
        {
            // Don't leave a half-loaded server holding the port and GPU memory
            _process = null;
            try { process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
            throw;
        }
    }

    private async Task WaitUntilReadyAsync(Process process, CancellationToken ct)
    {
        var maxWait = TimeSpan.FromMinutes(6);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < maxWait)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"OmniVoice exited while loading (exit code: {process.ExitCode}). Full log: {SaveErrorLog()}");
            }

            try
            {
                using var resp = await _probe.GetAsync($"{BaseUrl}/api/health", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                    if (doc.RootElement.TryGetProperty("status", out var s) && s.GetString() == "ready") return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // not listening yet
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"OmniVoice failed to load within {maxWait.TotalMinutes:F0} minutes. Full log: {SaveErrorLog()}");
    }

    public string SaveErrorLog()
    {
        var path = Path.Combine(PathHelper.AppDataDir, "omnivoice_error.log");
        try { File.WriteAllText(path, FullLog); } catch { }
        return path;
    }

    /// <summary>A server left over from a crash would hold the port: ask it to exit.</summary>
    private async Task ShutdownStaleServerAsync(CancellationToken ct)
    {
        try
        {
            using var health = await _probe.GetAsync($"{BaseUrl}/api/health", ct).ConfigureAwait(false);
            if (!health.IsSuccessStatusCode) return;
            using var _ = await _probe.PostAsync($"{BaseUrl}/api/shutdown", null, ct).ConfigureAwait(false);
            await Task.Delay(1500, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException) { /* nothing listening: the normal case */ }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { /* timed out */ }
    }

    /// <summary>Stops the server to free its GPU memory; it loads again on the next generation.</summary>
    public async Task StopAsync()
    {
        var process = _process;
        _process = null;
        var wasReady = IsReady;
        IsReady = false;
        if (wasReady) StateChanged?.Invoke();
        if (process == null) return;

        try
        {
            if (!process.HasExited)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { using var _ = await _probe.PostAsync($"{BaseUrl}/api/shutdown", null, cts.Token).ConfigureAwait(false); }
                catch { /* fall through to kill */ }
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) { /* exited in the meantime */ }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        try { Task.Run(StopAsync).Wait(TimeSpan.FromSeconds(8)); }
        catch (AggregateException) { /* best effort on exit */ }
        _probe.Dispose();
        _http.Dispose();
        GC.SuppressFinalize(this);
    }
}
