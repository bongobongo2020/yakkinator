using System.IO;
using System.Net.Http;
using System.Text.Json;
using IndexTTSStudio.Models;
using IndexTTSStudio.Helpers;

namespace IndexTTSStudio.Services;

public class SetupService
{
    public event Action<string>? OnStatusChanged;
    public event Action<double>? OnProgressChanged;
    /// <summary>Raised when setup or a model re-download finishes successfully.</summary>
    public event Action? OnSetupCompleted;

    private SetupState _state = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly string[] CriticalModelFiles = ["gpt.pth", "config.yaml", "wav2vec2bert_stats.pt"];

    public SetupState State => _state;

    public SetupService()
    {
        LoadState();
    }

    public bool IsSetupComplete =>
        _state.GitInstalled && _state.UvInstalled && _state.RepoCloned &&
        _state.DependenciesInstalled && _state.ModelsDownloaded;

    private void LoadState()
    {
        if (!File.Exists(PathHelper.SetupStateFile)) return;
        try
        {
            var json = File.ReadAllText(PathHelper.SetupStateFile);
            _state = JsonSerializer.Deserialize<SetupState>(json) ?? new SetupState();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // A corrupt state file just means setup re-checks each step
            _state = new SetupState();
        }
    }

    private void SaveState()
    {
        PathHelper.EnsureDirectories();
        File.WriteAllText(PathHelper.SetupStateFile, JsonSerializer.Serialize(_state, JsonOpts));
    }

    private void Status(string msg)
    {
        OnStatusChanged?.Invoke(msg);
    }

    private void Progress(double pct)
    {
        OnProgressChanged?.Invoke(pct);
    }

    private InvalidOperationException Fail(string message)
    {
        _state.ErrorMessage = message;
        SaveState();
        return new InvalidOperationException(message);
    }

    /// <summary>Drops warning/traceback noise from hf CLI stderr, leaving actual error lines.</summary>
    private static string FilterDownloadErrors(string stderr) =>
        string.Join("\n", stderr.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.Contains("FutureWarning") &&
                           !line.Contains("DeprecationWarning") &&
                           !line.Contains("Xet Storage") &&
                           !line.Contains("PyDevTerminal") &&
                           !line.Contains("site-packages") &&
                           !line.TrimStart().StartsWith("at ") &&
                           !string.IsNullOrWhiteSpace(line)));

    /// <summary>Echo-TTS's exe is linked against nvcuda.dll, so it can't even start without an NVIDIA driver.</summary>
    public bool IsEchoSetupComplete =>
        GpuInfo.HasNvidia && _state.EchoRuntimeInstalled && _state.EchoModelsDownloaded && EchoBackendService.IsInstalled;

    /// <summary>Raised when the Echo-TTS install finishes successfully.</summary>
    public event Action? OnEchoSetupCompleted;

    private const string EchoRuntimeUrl =
        "https://github.com/Cirius0310/echo-tts-cpp/releases/download/v1.0.1/echo-tts-portable-20260430-193225.zip";
    private const string EchoModelRepo = "tmdarkbr/echo-tts-gguf";
    private static readonly string[] EchoModelFiles =
    [
        "echo-dit-q8.gguf",
        "onnx/dac_encoder.onnx", "onnx/dac_encoder.onnx.data",
        "onnx/dac_decoder.onnx", "onnx/dac_decoder.onnx.data",
    ];

    /// <summary>Downloads the portable Echo-TTS runtime (with its CUDA DLLs) and the Q8 model weights.</summary>
    public async Task InstallEchoAsync(bool force = false, CancellationToken ct = default)
    {
        if (!GpuInfo.HasNvidia)
            throw Fail(EchoBackendService.NeedsNvidiaMessage);

        PathHelper.EnsureDirectories();
        Directory.CreateDirectory(PathHelper.EchoDir);

        if (force || !_state.EchoRuntimeInstalled || !File.Exists(PathHelper.EchoExe))
        {
            Progress(0.02);
            var zipPath = Path.Combine(PathHelper.EchoDir, "echo-tts-portable.zip");
            try
            {
                await DownloadFileAsync(EchoRuntimeUrl, zipPath, "Echo-TTS runtime", 0.02, 0.35, ct);

                Status("Extracting Echo-TTS runtime...");
                if (Directory.Exists(PathHelper.EchoBinDir))
                    Directory.Delete(PathHelper.EchoBinDir, true);
                await Task.Run(() => System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, PathHelper.EchoBinDir), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                throw Fail($"Failed to install the Echo-TTS runtime: {ex.Message}");
            }
            finally
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }

            if (!File.Exists(PathHelper.EchoExe))
                throw Fail("The Echo-TTS download didn't contain echo-tts.exe.");
            _state.EchoRuntimeInstalled = true;
            SaveState();
        }
        Progress(0.40);

        if (force || !_state.EchoModelsDownloaded || !EchoBackendService.IsInstalled)
        {
            string uv;
            try { uv = await ProcessHelper.EnsureUvAsync(s => Status($"Installing uv: {s}"), ct); }
            catch (InvalidOperationException ex) { throw Fail(ex.Message); }

            Status("Ensuring huggingface-hub CLI with Xet support is installed...");
            await ProcessHelper.RunAsync(uv, "tool install \"huggingface-hub[hf_xet]\" --force",
                workingDirectory: PathHelper.EchoDir, ct: ct,
                onOutput: s => Status($"CLI: {s}"));

            Status("Downloading Echo-TTS models from HuggingFace (~5 GB, this may take a while)...");
            var (exitCode, _, error) = await ProcessHelper.RunAsync(
                uv, $"tool run hf download {EchoModelRepo} {string.Join(" ", EchoModelFiles)} --local-dir models",
                workingDirectory: PathHelper.EchoDir, ct: ct,
                onOutput: s => Status($"Download: {s}"));

            var missing = EchoModelFiles
                .Where(f => !File.Exists(Path.Combine(PathHelper.EchoModelsDir, f.Replace('/', Path.DirectorySeparatorChar))))
                .ToList();
            if (missing.Count > 0)
            {
                var details = FilterDownloadErrors(error);
                throw Fail($"Echo-TTS model download failed (exit {exitCode}); missing {string.Join(", ", missing)}." +
                           (string.IsNullOrEmpty(details) ? "" : $"\n{details}"));
            }

            _state.EchoModelsDownloaded = true;
            SaveState();
        }

        Progress(1.0);
        _state.ErrorMessage = null;
        SaveState();
        Status("Echo-TTS is installed! Pick it from the engine menu on the Generate page.");
        OnEchoSetupCompleted?.Invoke();
    }

    public bool IsIndicSetupComplete =>
        _state.IndicEnvInstalled && _state.IndicModelDownloaded && IndicBackendService.IsInstalled;

    /// <summary>Raised when the Indic-Speak install finishes successfully.</summary>
    public event Action? OnIndicSetupCompleted;

    public const string IndicModelRepo = "bodhan-ai/indic-speak";
    public const string IndicModelUrl = "https://huggingface.co/bodhan-ai/indic-speak";
    public const string HfTokenUrl = "https://huggingface.co/settings/tokens";

    /// <summary>
    /// Arguments that install PyTorch for this PC's hardware. A reinstall replaces the build already there:
    /// uv would otherwise count a CPU build as satisfying "torch" after an NVIDIA card is added (or the reverse).
    /// </summary>
    private static string TorchInstallArgs(string packages, bool force) =>
        $"{packages} --index-url {GpuInfo.TorchIndexUrl}" +
        (force ? " --reinstall-package torch --reinstall-package torchaudio" : "");

    private const string IndicPackages =
        "\"transformers>=5\" snac soundfile numpy safetensors accelerate fastapi uvicorn \"huggingface_hub[hf_xet]\"";

    // Runs inside Indic-Speak's venv. The token comes from the environment (never the command
    // line or a file); without one, huggingface_hub falls back to an existing `hf auth login`.
    private const string IndicDownloadScript = """
        import os, sys
        from huggingface_hub import snapshot_download
        from huggingface_hub.errors import GatedRepoError, RepositoryNotFoundError, HfHubHTTPError
        token = os.environ.get("YAK_HF_TOKEN") or None
        try:
            snapshot_download(repo_id=sys.argv[1], local_dir=sys.argv[2], token=token)
            # inference.py builds its SNAC quantizer from this public repo; cache it now
            snapshot_download(repo_id="hubertsiuzdak/snac_24khz")
        except GatedRepoError:
            print("YAK_GATED", flush=True); sys.exit(3)
        except RepositoryNotFoundError:
            print("YAK_GATED", flush=True); sys.exit(3)
        except HfHubHTTPError as e:
            code = getattr(getattr(e, "response", None), "status_code", None)
            if code in (401, 403):
                print("YAK_GATED", flush=True); sys.exit(3)
            raise
        print("YAK_DONE", flush=True)
        """;

    /// <summary>
    /// Creates Indic-Speak's own Python environment (it needs transformers v5, which IndexTTS can't
    /// share) and downloads the gated model. <paramref name="hfToken"/> is used for this download only
    /// and is not stored.
    /// </summary>
    public async Task InstallIndicAsync(string? hfToken, bool force = false, CancellationToken ct = default)
    {
        PathHelper.EnsureDirectories();
        Directory.CreateDirectory(PathHelper.IndicDir);

        string uv;
        try { uv = await ProcessHelper.EnsureUvAsync(s => Status($"Installing uv: {s}"), ct); }
        catch (InvalidOperationException ex) { throw Fail(ex.Message); }

        if (force || !_state.IndicEnvInstalled || !File.Exists(PathHelper.IndicPython))
        {
            Progress(0.05);
            Status("Creating the Indic-Speak Python environment...");
            var (venvExit, _, venvErr) = await ProcessHelper.RunAsync(uv, "venv .venv --python 3.11 --seed --allow-existing",
                workingDirectory: PathHelper.IndicDir, ct: ct, onOutput: s => Status($"venv: {s}"));
            if (venvExit != 0 || !File.Exists(PathHelper.IndicPython))
                throw Fail($"Couldn't create the Indic-Speak environment: {venvErr}");

            Progress(0.10);
            Status(GpuInfo.TorchInstallStatus);
            var py = $"--python \"{PathHelper.IndicPython}\"";
            var (torchExit, _, torchErr) = await ProcessHelper.RunAsync(uv,
                $"pip install {py} {TorchInstallArgs("torch", force)}",
                workingDirectory: PathHelper.IndicDir, ct: ct, onOutput: s => Status($"PyTorch: {s}"));
            if (torchExit != 0)
                throw Fail($"Failed to install PyTorch: {FilterDownloadErrors(torchErr)}");

            Progress(0.35);
            Status("Installing Transformers v5, SNAC and the API server...");
            var (pkgExit, _, pkgErr) = await ProcessHelper.RunAsync(uv, $"pip install {py} {IndicPackages}",
                workingDirectory: PathHelper.IndicDir, ct: ct, onOutput: s => Status($"Packages: {s}"));
            if (pkgExit != 0)
                throw Fail($"Failed to install Indic-Speak dependencies: {FilterDownloadErrors(pkgErr)}");

            _state.IndicEnvInstalled = true;
            SaveState();
        }
        Progress(0.45);

        if (force || !_state.IndicModelDownloaded || !IndicBackendService.IsInstalled)
        {
            Status("Downloading Indic-Speak from Hugging Face (~6.6 GB, this may take a while)...");
            var scriptPath = Path.Combine(PathHelper.IndicDir, "_download.py");
            File.WriteAllText(scriptPath, IndicDownloadScript);
            var env = new Dictionary<string, string>
            {
                ["PYTHONUTF8"] = "1",
                ["YAK_HF_TOKEN"] = hfToken?.Trim() ?? "",
            };
            int exitCode;
            string output, error;
            try
            {
                (exitCode, output, error) = await ProcessHelper.RunAsync(PathHelper.IndicPython,
                    $"\"{scriptPath}\" {IndicModelRepo} model",
                    workingDirectory: PathHelper.IndicDir, ct: ct, environment: env,
                    onOutput: s => { if (!s.StartsWith("YAK_")) Status($"Download: {s}"); });
            }
            finally
            {
                if (File.Exists(scriptPath)) File.Delete(scriptPath);
            }

            if (output.Contains("YAK_GATED"))
                throw Fail("Hugging Face refused the download. Indic-Speak is a gated model:\n" +
                           $"1. Sign in at {IndicModelUrl} and accept its license.\n" +
                           $"2. Create a Read token at {HfTokenUrl} and paste it into the token box.");
            if (exitCode != 0 || !IndicBackendService.IsInstalled)
                throw Fail($"Indic-Speak download failed (exit {exitCode}).\n{FilterDownloadErrors(error)}");

            _state.IndicModelDownloaded = true;
            SaveState();
        }

        Progress(1.0);
        _state.ErrorMessage = null;
        SaveState();
        Status("Indic-Speak is installed! Pick it from the engine menu on the Generate page.");
        OnIndicSetupCompleted?.Invoke();
    }

    /// <summary>Raised when a voice designer install finishes successfully.</summary>
    public event Action? OnVoiceDesignSetupCompleted;

    /// <summary>Qwen3-TTS, the first designer (kept for the Setup page's existing card).</summary>
    public bool IsVoiceDesignSetupComplete => IsDesignerSetupComplete(VoiceDesigner.Qwen);

    /// <summary>The OmniVoice speech engine runs from the OmniVoice designer's install.</summary>
    public bool IsOmniVoiceSetupComplete => IsDesignerSetupComplete(VoiceDesigner.OmniVoice);

    public bool IsAnyDesignerInstalled => VoiceDesigners.All.Any(d => IsDesignerSetupComplete(d.Id));

    public bool IsDesignerSetupComplete(VoiceDesigner id)
    {
        var (env, model) = DesignerState(id);
        return env && model && VoiceDesigners.Get(id).IsInstalled;
    }

    private (bool Env, bool Model) DesignerState(VoiceDesigner id) => id switch
    {
        VoiceDesigner.Moss => (_state.MossDesignEnvInstalled, _state.MossDesignModelDownloaded),
        VoiceDesigner.OmniVoice => (_state.OmniVoiceDesignEnvInstalled, _state.OmniVoiceDesignModelDownloaded),
        VoiceDesigner.Breeze => (_state.BreezeDesignEnvInstalled, _state.BreezeDesignModelDownloaded),
        _ => (_state.VoiceDesignEnvInstalled, _state.VoiceDesignModelDownloaded),
    };

    private void SetDesignerState(VoiceDesigner id, bool? env = null, bool? model = null)
    {
        switch (id)
        {
            case VoiceDesigner.Moss:
                if (env is { } me) _state.MossDesignEnvInstalled = me;
                if (model is { } mm) _state.MossDesignModelDownloaded = mm;
                break;
            case VoiceDesigner.OmniVoice:
                if (env is { } ve) _state.OmniVoiceDesignEnvInstalled = ve;
                if (model is { } vm) _state.OmniVoiceDesignModelDownloaded = vm;
                break;
            case VoiceDesigner.Breeze:
                if (env is { } be) _state.BreezeDesignEnvInstalled = be;
                if (model is { } bm) _state.BreezeDesignModelDownloaded = bm;
                break;
            default:
                if (env is { } qe) _state.VoiceDesignEnvInstalled = qe;
                if (model is { } qm) _state.VoiceDesignModelDownloaded = qm;
                break;
        }
        SaveState();
    }

    /// <summary>How to install one designer: PyTorch build, packages, and the Hugging Face repos it needs.</summary>
    private record DesignerRecipe(string TorchPackages, string Packages, string? NoDepsPackages,
        (string Repo, string Folder)[] Downloads, string DownloadSize, string? CodeZipUrl = null);

    /// <summary>Breeze's inference code, pinned to the commit Yakkinator was tested with.</summary>
    private const string BreezeCodeZipUrl =
        "https://github.com/breezeblue-ai/breeze-tts/archive/a43d19e718b322e1cb3b2aa66f6d37d7945f4b21.zip";

    private static DesignerRecipe RecipeFor(VoiceDesigner id) => id switch
    {
        // MOSS's remote code needs Transformers 5.0.0; these are its own pinned runtime versions
        VoiceDesigner.Moss => new(
            $"\"torch==2.9.1{GpuInfo.TorchBuildTag}\" \"torchaudio==2.9.1{GpuInfo.TorchBuildTag}\"",
            "\"transformers==5.0.0\" \"accelerate>=1.10.1\" safetensors numpy tqdm einops tiktoken librosa scipy orjson " +
            "soundfile fastapi uvicorn \"huggingface_hub[hf_xet]\"",
            null,
            [("OpenMOSS-Team/MOSS-VoiceGenerator", "model"), ("OpenMOSS-Team/MOSS-Audio-Tokenizer", "audio-tokenizer")],
            "~11 GB"),
        // OmniVoice's README pins PyTorch 2.8; the model folder includes its audio tokenizer
        VoiceDesigner.OmniVoice => new(
            $"\"torch==2.8.0{GpuInfo.TorchBuildTag}\" \"torchaudio==2.8.0{GpuInfo.TorchBuildTag}\"",
            "\"omnivoice==0.2.1\" soundfile fastapi uvicorn \"huggingface_hub[hf_xet]\"",
            null,
            [("k2-fsa/OmniVoice", "model")],
            "~3.1 GB"),
        // Breeze's audio tokenizer is Qwen3-TTS's, so it needs the same packages; PyTorch is its own pin
        VoiceDesigner.Breeze => new(
            $"\"torch==2.9.1{GpuInfo.TorchBuildTag}\" \"torchaudio==2.9.1{GpuInfo.TorchBuildTag}\"",
            QwenTtsPackages,
            QwenTtsNoDepsPackage,
            [("BreezeBlue/Breeze-TTS-2", "model")],
            "~7.7 GB",
            BreezeCodeZipUrl),
        // qwen-tts is installed without its dependencies so its Gradio demo (unused here) isn't pulled in;
        // these are the rest of its requirements, with its transformers/accelerate pins.
        _ => new(
            "torch torchaudio",
            QwenTtsPackages,
            QwenTtsNoDepsPackage,
            [("Qwen/Qwen3-TTS-12Hz-1.7B-VoiceDesign", "model")],
            "~4.5 GB"),
    };

    private const string QwenTtsPackages =
        "\"transformers==4.57.3\" \"accelerate==1.12.0\" librosa soundfile sox onnxruntime einops numpy " +
        "fastapi uvicorn \"huggingface_hub[hf_xet]\"";
    private const string QwenTtsNoDepsPackage = "\"qwen-tts==0.1.1\"";

    private const string DesignerDownloadScript = """
        import sys
        from huggingface_hub import snapshot_download
        snapshot_download(repo_id=sys.argv[1], local_dir=sys.argv[2])
        print("YAK_DONE", flush=True)
        """;

    public Task InstallVoiceDesignAsync(bool force = false, CancellationToken ct = default) =>
        InstallDesignerAsync(VoiceDesigner.Qwen, force, ct);

    /// <summary>
    /// Creates a voice designer's own Python environment (their dependencies clash) and downloads its
    /// model(s) from Hugging Face. None of the models are gated (Breeze's and OmniVoice's are non-commercial; the others are Apache-2.0).
    /// </summary>
    public async Task InstallDesignerAsync(VoiceDesigner id, bool force = false, CancellationToken ct = default)
    {
        var info = VoiceDesigners.Get(id);
        if (info.NeedsNvidia && !GpuInfo.HasNvidia)
            throw Fail($"{info.Name} needs an NVIDIA GPU. Use another voice designer instead: they also run on the CPU.");
        var recipe = RecipeFor(id);
        PathHelper.EnsureDirectories();
        Directory.CreateDirectory(info.WorkDir);

        string uv;
        try { uv = await ProcessHelper.EnsureUvAsync(s => Status($"Installing uv: {s}"), ct); }
        catch (InvalidOperationException ex) { throw Fail(ex.Message); }

        var (envDone, modelDone) = DesignerState(id);
        if (force || !envDone || !File.Exists(info.Python))
        {
            Progress(0.05);
            Status($"Creating the {info.Name} Python environment...");
            var (venvExit, _, venvErr) = await ProcessHelper.RunAsync(uv, "venv .venv --python 3.12 --seed --allow-existing",
                workingDirectory: info.WorkDir, ct: ct, onOutput: s => Status($"venv: {s}"));
            if (venvExit != 0 || !File.Exists(info.Python))
                throw Fail($"Couldn't create the {info.Name} environment: {venvErr}");

            Progress(0.10);
            Status(GpuInfo.TorchInstallStatus);
            var py = $"--python \"{info.Python}\"";
            var (torchExit, _, torchErr) = await ProcessHelper.RunAsync(uv,
                $"pip install {py} {TorchInstallArgs(recipe.TorchPackages, force)}",
                workingDirectory: info.WorkDir, ct: ct, onOutput: s => Status($"PyTorch: {s}"));
            if (torchExit != 0)
                throw Fail($"Failed to install PyTorch: {FilterDownloadErrors(torchErr)}");

            Progress(0.35);
            Status($"Installing {info.Name} and the API server...");
            var (pkgExit, _, pkgErr) = await ProcessHelper.RunAsync(uv, $"pip install {py} {recipe.Packages}",
                workingDirectory: info.WorkDir, ct: ct, onOutput: s => Status($"Packages: {s}"));
            if (pkgExit != 0)
                throw Fail($"Failed to install {info.Name}'s dependencies: {FilterDownloadErrors(pkgErr)}");
            if (recipe.NoDepsPackages != null)
            {
                var (ndExit, _, ndErr) = await ProcessHelper.RunAsync(uv, $"pip install {py} --no-deps {recipe.NoDepsPackages}",
                    workingDirectory: info.WorkDir, ct: ct, onOutput: s => Status($"Packages: {s}"));
                if (ndExit != 0)
                    throw Fail($"Failed to install {info.Name}: {FilterDownloadErrors(ndErr)}");
            }

            SetDesignerState(id, env: true);
        }
        Progress(0.45);

        if (recipe.CodeZipUrl != null && info.CodeDir != null && (force || !info.IsInstalled))
            await InstallDesignerCodeAsync(info, recipe.CodeZipUrl, ct);

        if (force || !modelDone || !info.IsInstalled)
        {
            var scriptPath = Path.Combine(info.WorkDir, "_download.py");
            File.WriteAllText(scriptPath, DesignerDownloadScript);
            try
            {
                for (var i = 0; i < recipe.Downloads.Length; i++)
                {
                    var (repo, folder) = recipe.Downloads[i];
                    Status($"Downloading {repo} from Hugging Face ({info.Name} totals {recipe.DownloadSize}, this may take a while)...");
                    Progress(0.45 + 0.5 * i / recipe.Downloads.Length);
                    var (exitCode, _, error) = await ProcessHelper.RunAsync(info.Python,
                        $"\"{scriptPath}\" {repo} {folder}",
                        workingDirectory: info.WorkDir, ct: ct,
                        environment: new Dictionary<string, string> { ["PYTHONUTF8"] = "1" },
                        onOutput: s => { if (!s.StartsWith("YAK_")) Status($"Download: {s}"); });
                    if (exitCode != 0)
                        throw Fail($"{repo} download failed (exit {exitCode}).\n{FilterDownloadErrors(error)}");
                }
            }
            finally
            {
                if (File.Exists(scriptPath)) File.Delete(scriptPath);
            }
            if (!info.IsInstalled)
                throw Fail($"{info.Name} downloaded, but its model files are missing. Try reinstalling it.");

            SetDesignerState(id, model: true);
        }

        Progress(1.0);
        _state.ErrorMessage = null;
        SaveState();
        Status($"{info.Name} installed! Open the Voice Library page to design a voice.");
        OnVoiceDesignSetupCompleted?.Invoke();
    }

    /// <summary>Downloads a GitHub source zip and puts its contents (without the zip's top folder) in the designer's CodeDir.</summary>
    private async Task InstallDesignerCodeAsync(VoiceDesignerInfo info, string zipUrl, CancellationToken ct)
    {
        var zipPath = Path.Combine(info.WorkDir, "_code.zip");
        var tempDir = Path.Combine(info.WorkDir, "_code");
        try
        {
            await DownloadFileAsync(zipUrl, zipPath, $"{info.Name} code", 0.45, 0.46, ct);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            await Task.Run(() => System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, tempDir), ct);
            if (Directory.Exists(info.CodeDir)) Directory.Delete(info.CodeDir, true);
            Directory.Move(Directory.GetDirectories(tempDir).Single(), info.CodeDir!);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                       or InvalidOperationException or UnauthorizedAccessException)
        {
            throw Fail($"Failed to install {info.Name}'s code: {ex.Message}");
        }
        finally
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private async Task DownloadFileAsync(string url, string destPath, string label,
        double progressStart, double progressEnd, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var dest = File.Create(destPath);
        var buffer = new byte[1 << 20];
        long done = 0;
        var lastPct = -1;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await dest.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total is > 0)
            {
                var pct = (int)(done * 100 / total.Value);
                if (pct == lastPct) continue;
                lastPct = pct;
                Status($"Downloading {label}... {pct}% ({done / 1_048_576:N0} / {total.Value / 1_048_576:N0} MB)");
                Progress(progressStart + (progressEnd - progressStart) * pct / 100.0);
            }
        }
    }

    public async Task DownloadModelsAsync(bool force = false, CancellationToken ct = default)
    {
        await DownloadModelsCoreAsync(force, ct);
        OnSetupCompleted?.Invoke();
    }

    private async Task DownloadModelsCoreAsync(bool force, CancellationToken ct)
    {
        if (!force && _state.ModelsDownloaded)
        {
            Status("Models already downloaded. Use force=true to re-download.");
            return;
        }

        var uv = ProcessHelper.Uv;
        Status("Downloading IndexTTS-2 models from HuggingFace (this may take 10-30 minutes)...");
        Status("Ensuring huggingface-hub CLI with Xet support is installed...");

        // Ensure hf CLI with hf_xet is available (needed for Xet Storage files)
        await ProcessHelper.RunAsync(uv, "tool install \"huggingface-hub[hf_xet]\" --force",
            workingDirectory: PathHelper.BackendDir, ct: ct,
            onOutput: s => Status($"CLI: {s}"));

        Status("Downloading models using hf CLI (supports Xet Storage)...");
        var (exitCode, _, error) = await ProcessHelper.RunAsync(
            uv, "tool run hf download IndexTeam/IndexTTS-2 --local-dir checkpoints",
            workingDirectory: PathHelper.BackendDir, ct: ct,
            onOutput: s => Status($"Download: {s}"));

        if (exitCode != 0)
        {
            var actualErrors = FilterDownloadErrors(error);
            if (!string.IsNullOrEmpty(actualErrors))
                throw Fail($"Download failed (exit {exitCode}):\n{actualErrors}");
        }

        // Verify critical files — if any are missing, try a targeted per-file download
        // using hf_hub_download inside the project venv (where hf_xet is installed).
        Status("Verifying downloaded files...");
        var missing = CriticalModelFiles
            .Where(f => !File.Exists(Path.Combine(PathHelper.CheckpointsDir, f)))
            .ToList();

        if (missing.Count > 0)
        {
            Status($"Some files are missing ({string.Join(", ", missing)}), retrying with direct download...");

            // Install hf_xet into the project venv so hf_hub_download can use it
            await ProcessHelper.RunAsync(uv, "pip install \"huggingface_hub[hf_xet]\"",
                workingDirectory: PathHelper.BackendDir, ct: ct,
                onOutput: s => Status($"  {s}"));

            foreach (var file in missing)
            {
                Status($"Downloading {file}...");
                var script = $@"
import sys, os
os.makedirs('checkpoints', exist_ok=True)
from huggingface_hub import hf_hub_download
path = hf_hub_download(
    repo_id='IndexTeam/IndexTTS-2',
    filename='{file}',
    local_dir='checkpoints',
)
print(f'Downloaded: {{path}}')
";
                var scriptPath = Path.Combine(PathHelper.BackendDir, "_dl_file.py");
                File.WriteAllText(scriptPath, script);
                try
                {
                    await ProcessHelper.RunAsync(uv, $"run python \"{scriptPath}\"",
                        workingDirectory: PathHelper.BackendDir, ct: ct,
                        onOutput: s => Status($"  {s}"));
                }
                finally
                {
                    if (File.Exists(scriptPath)) File.Delete(scriptPath);
                }

                if (!File.Exists(Path.Combine(PathHelper.CheckpointsDir, file)))
                    throw Fail($"Failed to download {file} even with direct method. " +
                               "Check your internet connection and try again.");
            }
        }

        _state.ModelsDownloaded = true;
        _state.LastSetupDate = DateTime.UtcNow;
        _state.ErrorMessage = null;
        SaveState();
        Status("Model download complete!");
    }

    /// <summary>
    /// IndexTTS's pyproject.toml always asks for the CUDA build of PyTorch on Windows. Without an NVIDIA GPU,
    /// point it at PyTorch's CPU index instead. This has to be in the project file: the backend starts with
    /// "uv run", which re-syncs to it every time and would bring CUDA back. Returns true if it changed.
    /// </summary>
    private async Task<bool> SelectIndexTtsTorchBuildAsync(CancellationToken ct)
    {
        const string cpuIndex = "https://download.pytorch.org/whl/cpu";
        var pyproject = Path.Combine(PathHelper.BackendDir, "pyproject.toml");
        if (!File.Exists(pyproject)) return false;
        var text = await File.ReadAllTextAsync(pyproject, ct);

        if (GpuInfo.HasNvidia)
        {
            if (!text.Contains(cpuIndex)) return false;
            // An NVIDIA card was added since a CPU install: back to the repo's own files
            var (exitCode, _, error) = await ProcessHelper.RunAsync("git", "checkout -- pyproject.toml uv.lock",
                workingDirectory: PathHelper.BackendDir, ct: ct);
            if (exitCode != 0)
                throw Fail($"Couldn't switch IndexTTS-2 back to the CUDA version of PyTorch: {error}");
            return true;
        }

        var cpuText = System.Text.RegularExpressions.Regex.Replace(
            text, @"https://download\.pytorch\.org/whl/cu\d+", cpuIndex);
        if (cpuText == text) return false;
        await File.WriteAllTextAsync(pyproject, cpuText, ct);
        return true;
    }

    public async Task RunFullSetupAsync(CancellationToken ct = default)
    {
        PathHelper.EnsureDirectories();

        // Step 1: Check Git
        Progress(0.05);
        Status("Checking for Git...");
        if (ProcessHelper.FindExecutable("git") == null)
            throw Fail("Git is not installed. Please install Git from https://git-scm.com and restart.");
        _state.GitInstalled = true;
        SaveState();

        // Step 2: Git LFS
        Progress(0.10);
        Status("Setting up Git LFS...");
        await ProcessHelper.RunAsync("git", "lfs install", ct: ct);
        _state.GitLfsInstalled = true;
        SaveState();

        // Step 3: Install/Check uv
        Progress(0.15);
        Status("Checking for uv package manager...");
        string uv;
        try
        {
            uv = await ProcessHelper.EnsureUvAsync(s => Status($"Installing uv: {s}"), ct);
        }
        catch (InvalidOperationException ex)
        {
            throw Fail(ex.Message);
        }
        _state.UvInstalled = true;
        SaveState();

        // Step 4: Clone the IndexTTS repo
        Progress(0.20);
        if (!_state.RepoCloned || !Directory.Exists(PathHelper.BackendDir))
        {
            Status("Cloning IndexTTS repository (this may take a moment)...");
            if (Directory.Exists(PathHelper.BackendDir))
            {
                // Git pack files are read-only on Windows; strip attributes before deleting
                foreach (var f in Directory.GetFiles(PathHelper.BackendDir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(PathHelper.BackendDir, true);
            }

            // A fresh clone has no venv or checkpoints, whatever the saved state says
            _state.DependenciesInstalled = false;
            _state.ModelsDownloaded = false;

            // Skip LFS smudge: the repo's LFS budget is often exceeded for example WAV files.
            // Model weights are downloaded separately from HuggingFace.
            var (exitCode, _, error) = await ProcessHelper.RunAsync(
                "git", $"-c filter.lfs.smudge= -c filter.lfs.required=false clone https://github.com/index-tts/index-tts.git \"{PathHelper.BackendDir}\"",
                ct: ct, onOutput: s => Status($"Cloning: {s}"));

            if (exitCode != 0)
                throw Fail($"Failed to clone repository: {error}");

            _state.RepoCloned = true;
            SaveState();
        }
        Progress(0.40);

        // Step 5: Install Python dependencies with uv
        if (await SelectIndexTtsTorchBuildAsync(ct))
        {
            // Whatever is installed was the other build; the sync below swaps it
            _state.DependenciesInstalled = false;
            SaveState();
        }
        if (!_state.DependenciesInstalled)
        {
            Status(GpuInfo.HasNvidia
                ? "Installing Python dependencies (this will take several minutes)..."
                : "No NVIDIA GPU found: installing Python dependencies with the CPU version of PyTorch (no CUDA)...");
            var (exitCode, _, error) = await ProcessHelper.RunAsync(
                uv, "sync --extra webui",
                workingDirectory: PathHelper.BackendDir, ct: ct,
                onOutput: s => Status($"Dependencies: {s}"));

            if (exitCode != 0)
                throw Fail($"Failed to install dependencies: {error}");
            _state.DependenciesInstalled = true;
            SaveState();
        }
        Progress(0.60);

        // Step 6: Install FastAPI + Uvicorn into the uv environment
        Status("Installing API server dependencies...");
        var (apiExit, _, apiError) = await ProcessHelper.RunAsync(uv, "pip install fastapi uvicorn python-multipart",
            workingDirectory: PathHelper.BackendDir, ct: ct);
        if (apiExit != 0)
            throw Fail($"Failed to install API server dependencies: {apiError}");
        Progress(0.65);

        // Step 7: Download models
        await DownloadModelsCoreAsync(force: false, ct);

        Progress(1.0);
        _state.LastSetupDate = DateTime.UtcNow;
        _state.ErrorMessage = null;
        SaveState();
        Status("Setup complete! Ready to generate speech.");
        OnSetupCompleted?.Invoke();
    }
}
