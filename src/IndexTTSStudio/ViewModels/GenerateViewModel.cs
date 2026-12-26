using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IndexTTSStudio.Helpers;
using IndexTTSStudio.Models;
using IndexTTSStudio.Services;
using Microsoft.Win32;

namespace IndexTTSStudio.ViewModels;

public partial class GenerateViewModel : ObservableObject
{
    private readonly TTSApiClient _apiClient;
    private readonly EchoBackendService _echo;
    private readonly IndicBackendService _indic;
    private readonly OmniVoiceBackendService _omni;
    private readonly VoiceDesignService _designer;
    private readonly AudioPlayerService _audioPlayer;
    private readonly VoiceLibraryService _voiceLibrary;
    private readonly MainWindowViewModel _mainVm;
    private readonly SettingsService _settingsService;
    private readonly SetupService _setupService;

    /// <summary>The engine buttons at the top of the Generate page.</summary>
    public IReadOnlyList<EngineChoice> Engines { get; } =
    [
        new(TtsEngine.IndexTTS, "IndexTTS-2", "Clones a voice sample, with emotion control"),
        new(TtsEngine.EchoTTS, "Echo-TTS", "Fast, expressive cloning of a voice sample"),
        new(TtsEngine.IndicSpeak, "Indic-Speak", "22 Indian languages, built-in voices"),
        new(TtsEngine.OmniVoice, "OmniVoice", "Fast cloning of a voice sample, 600+ languages"),
    ];

    /// <summary>Refreshes each engine button's highlight and its installed/loaded line.</summary>
    private void UpdateEngineChoices()
    {
        foreach (var e in Engines)
        {
            e.IsSelected = e.Engine == SelectedEngine;
            e.IsInstalled = e.Engine switch
            {
                TtsEngine.EchoTTS => _setupService.IsEchoSetupComplete,
                TtsEngine.IndicSpeak => _setupService.IsIndicSetupComplete,
                TtsEngine.OmniVoice => _setupService.IsOmniVoiceSetupComplete,
                _ => _setupService.IsSetupComplete,
            };
            var loaded = e.Engine switch
            {
                TtsEngine.EchoTTS => _echo.IsRunning,
                TtsEngine.IndicSpeak => _indic.IsReady,
                TtsEngine.OmniVoice => _omni.IsReady,
                _ => _mainVm.IsBackendRunning,
            };
            e.Status = e.Engine == TtsEngine.EchoTTS && !GpuInfo.HasNvidia ? "Needs an NVIDIA GPU"
                : !e.IsInstalled ? "Not installed · see Setup"
                : loaded ? "Loaded"
                : e.IsSelected ? "Selected · loads when needed"
                : "Installed";
        }
    }

    // Echo-TTS loads during a generation, so refresh the "Loaded" lines when one starts or ends
    partial void OnIsGeneratingChanged(bool value) => UpdateEngineChoices();

    /// <summary>Picks an engine from its button (the PC switches and loads it in the background).</summary>
    [RelayCommand]
    private void SelectEngineChoice(EngineChoice? choice)
    {
        if (choice == null || choice.Engine == SelectedEngine) return;
        if (IsGenerating)
        {
            StatusText = "Wait for the current generation to finish before switching engines.";
            return;
        }
        SelectedEngine = choice.Engine;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIndexTts), nameof(IsEcho), nameof(IsIndic), nameof(IsOmni), nameof(UsesVoiceSample),
        nameof(IsEngineReady), nameof(BackendStatus), nameof(EngineReadyText))]
    private TtsEngine _selectedEngine;

    public bool IsIndexTts => SelectedEngine == TtsEngine.IndexTTS;
    public bool IsEcho => SelectedEngine == TtsEngine.EchoTTS;
    public bool IsIndic => SelectedEngine == TtsEngine.IndicSpeak;
    public bool IsOmni => SelectedEngine == TtsEngine.OmniVoice;
    /// <summary>IndexTTS, Echo and OmniVoice clone a voice sample; Indic-Speak uses its own voice library.</summary>
    public bool UsesVoiceSample => !IsIndic;

    // Echo-TTS loads on the first generation (it needs the voice up front), and Indic-Speak loads in
    // the background when picked (a generation waits for it), so both are "ready" once installed.
    public bool IsEngineReady => SelectedEngine switch
    {
        TtsEngine.EchoTTS => _setupService.IsEchoSetupComplete,
        TtsEngine.IndicSpeak => _setupService.IsIndicSetupComplete,
        TtsEngine.OmniVoice => _setupService.IsOmniVoiceSetupComplete,
        // Unloaded to free GPU memory: Generate loads it again first
        _ => _mainVm.IsBackendRunning || _mainVm.IsUnloaded,
    };
    public string EngineReadyText => SelectedEngine switch
    {
        TtsEngine.EchoTTS => "Echo-TTS ready",
        TtsEngine.IndicSpeak => _indic.IsReady ? "Indic-Speak loaded" : "Indic-Speak installed",
        TtsEngine.OmniVoice => _omni.IsReady ? "OmniVoice loaded" : "OmniVoice ready",
        _ => _mainVm.IsUnloaded ? "Unloaded · loads on Generate" : "Backend ready",
    };
    public string BackendStatus => SelectedEngine switch
    {
        TtsEngine.EchoTTS => "Echo-TTS isn't installed yet. Install it from the Setup page.",
        TtsEngine.IndicSpeak => "Indic-Speak isn't installed yet. Install it from the Setup page.",
        TtsEngine.OmniVoice => "OmniVoice isn't installed yet. Install the OmniVoice voice designer from the Setup page.",
        _ => _mainVm.BackendStatus,
    };

    // Indic-Speak voice library: pick a language, then one of its trained speakers
    public IReadOnlyList<IndicLanguage> IndicLanguages => IndicVoices.Languages;
    public IReadOnlyList<string> IndicStyleSuggestions => IndicVoices.StyleSuggestions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndicSpeakers), nameof(IndicTextHint))]
    private IndicLanguage? _selectedIndicLanguage;

    public IReadOnlyList<string> IndicSpeakers => SelectedIndicLanguage?.Speakers ?? [];

    [ObservableProperty] private string? _selectedIndicSpeaker;
    [ObservableProperty] private string _indicStyle = "";

    public string IndicTextHint => SelectedIndicLanguage?.Code == "en"
        ? "Indian-accented English. Indic words in their own script are read naturally too."
        : $"Type in {SelectedIndicLanguage?.Name ?? "the language"} script. English words, numbers and formulas mixed in are read in the same voice.";

    // Indic-Speak sampling (model card defaults); seed empty = random
    [ObservableProperty] private float _indicTemperature = 0.6f;
    [ObservableProperty] private float _indicTopP = 0.9f;
    [ObservableProperty] private int _indicTopK = 50;
    [ObservableProperty] private string _indicSeed = "";

    [ObservableProperty] private string _text = "";
    [ObservableProperty] private string _voiceFilePath = "";
    [ObservableProperty] private string _voiceFileName = "No voice selected";
    [ObservableProperty] private string _emotionMode = "none";
    [ObservableProperty] private string _emotionAudioPath = "";
    [ObservableProperty] private float _emotionAlpha = 0.6f;

    // Emotion sliders
    [ObservableProperty] private float _joy;
    [ObservableProperty] private float _anger;
    [ObservableProperty] private float _sadness;
    [ObservableProperty] private float _fear;
    [ObservableProperty] private float _disgust;
    [ObservableProperty] private float _melancholy;
    [ObservableProperty] private float _surprise;
    [ObservableProperty] private float _calm;

    // Generation params
    [ObservableProperty] private float _temperature = 1.0f;
    [ObservableProperty] private float _topP = 0.8f;
    [ObservableProperty] private int _topK = 30;
    [ObservableProperty] private int _maxTokens = 120;

    // Echo-TTS params (applied by relaunching its server, so changing them costs a model reload)
    [ObservableProperty] private int _echoSteps = 40;
    [ObservableProperty] private float _echoCfgText = 3.0f;
    [ObservableProperty] private float _echoCfgSpeaker = 8.0f;
    [ObservableProperty] private int _echoSeed;

    // OmniVoice params (sent with each request); seed empty = random
    [ObservableProperty] private int _omniSteps = 32;
    [ObservableProperty] private float _omniGuidance = 2.0f;
    [ObservableProperty] private float _omniSpeed = 1.0f;
    [ObservableProperty] private string _omniSeed = "";

    // State
    [ObservableProperty] private bool _isGenerating;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private string? _lastOutputPath;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private double _generationProgress;

    // Voice library
    [ObservableProperty] private List<VoiceProfile> _savedVoices = [];

    public GenerateViewModel(TTSApiClient apiClient, EchoBackendService echo, IndicBackendService indic,
        OmniVoiceBackendService omni, VoiceDesignService designer, AudioPlayerService audioPlayer, VoiceLibraryService voiceLibrary,
        MainWindowViewModel mainVm, SettingsService settingsService, SetupService setupService)
    {
        _apiClient = apiClient;
        _echo = echo;
        _indic = indic;
        _omni = omni;
        _designer = designer;
        _audioPlayer = audioPlayer;
        _voiceLibrary = voiceLibrary;
        _mainVm = mainVm;
        _settingsService = settingsService;
        _setupService = setupService;
        _selectedEngine = mainVm.SelectedEngine;

        var settings = settingsService.Settings;
        _temperature = settings.DefaultTemperature;
        _topP = settings.DefaultTopP;
        _topK = settings.DefaultTopK;

        _selectedIndicLanguage = IndicVoices.Find(settings.IndicLanguage) ?? IndicVoices.Languages[0];
        _selectedIndicSpeaker = _selectedIndicLanguage.Speakers
            .FirstOrDefault(s => string.Equals(s, settings.IndicSpeaker, StringComparison.OrdinalIgnoreCase))
            ?? _selectedIndicLanguage.Speakers[0];
        _indicStyle = settings.IndicStyle ?? "";

        _mainVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsUnloaded))
            {
                OnPropertyChanged(nameof(IsEngineReady));
                OnPropertyChanged(nameof(EngineReadyText));
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.IsBackendRunning))
            {
                OnPropertyChanged(nameof(IsEngineReady));
                if (_mainVm.IsBackendRunning && IsIndexTts)
                    StatusText = "Backend ready";
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.BackendStatus))
                OnPropertyChanged(nameof(BackendStatus));
        };
        _setupService.OnEchoSetupCompleted += () => App.Current.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(IsEngineReady));
            if (IsEcho) StatusText = "Echo-TTS ready";
        });
        _setupService.OnIndicSetupCompleted += () => App.Current.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(IsEngineReady));
            OnPropertyChanged(nameof(EngineReadyText));
        });
        _indic.StateChanged += () => App.Current.Dispatcher.BeginInvoke(() =>
            OnPropertyChanged(nameof(EngineReadyText)));
        _audioPlayer.OnPlaybackStopped += () =>
            App.Current.Dispatcher.Invoke(() => IsPlaying = false);
        // Keep the engine buttons' installed/loaded lines current
        _mainVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainWindowViewModel.IsBackendRunning) or nameof(MainWindowViewModel.IsUnloaded)
                or nameof(MainWindowViewModel.BackendStatus))
                UpdateEngineChoices();
        };
        _setupService.OnSetupCompleted += () => App.Current.Dispatcher.BeginInvoke(UpdateEngineChoices);
        _setupService.OnEchoSetupCompleted += () => App.Current.Dispatcher.BeginInvoke(UpdateEngineChoices);
        _setupService.OnIndicSetupCompleted += () => App.Current.Dispatcher.BeginInvoke(UpdateEngineChoices);
        _indic.StateChanged += () => App.Current.Dispatcher.BeginInvoke(UpdateEngineChoices);
        _omni.StateChanged += () => App.Current.Dispatcher.BeginInvoke(() =>
        {
            UpdateEngineChoices();
            OnPropertyChanged(nameof(EngineReadyText));
        });
        _setupService.OnVoiceDesignSetupCompleted += () => App.Current.Dispatcher.BeginInvoke(() =>
        {
            UpdateEngineChoices();
            OnPropertyChanged(nameof(IsEngineReady));
        });
        UpdateEngineChoices();
        _voiceLibrary.VoicesChanged += RefreshVoices;
        RefreshVoices();
    }

    partial void OnSelectedIndicLanguageChanged(IndicLanguage? value)
    {
        // Keep the speaker if this language has it too (e.g. Amit speaks Hindi and English)
        if (value != null && (SelectedIndicSpeaker == null || !value.Speakers.Contains(SelectedIndicSpeaker)))
            SelectedIndicSpeaker = value.Speakers[0];
    }

    partial void OnSelectedEngineChanged(TtsEngine value)
    {
        UpdateEngineChoices();
        HasError = false;
        StatusText = value switch
        {
            TtsEngine.EchoTTS when _setupService.IsEchoSetupComplete => "Echo-TTS loads on the first generation.",
            TtsEngine.IndicSpeak when _setupService.IsIndicSetupComplete => "Indic-Speak is loading in the background.",
            TtsEngine.OmniVoice when _setupService.IsOmniVoiceSetupComplete => "OmniVoice loads on the first generation.",
            _ => "Ready",
        };
        _mainVm.SelectedEngine = value;
        _settingsService.Settings.Engine = value;
        try { _settingsService.Save(); }
        catch (Exception ex) { LogError($"Saving engine choice failed: {ex.Message}"); }
    }

    [RelayCommand]
    private void BrowseVoice()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Audio Files|*.wav;*.mp3;*.flac|All Files|*.*",
            Title = "Select Reference Voice"
        };
        if (dlg.ShowDialog() == true)
        {
            VoiceFilePath = dlg.FileName;
            VoiceFileName = System.IO.Path.GetFileName(dlg.FileName);
        }
    }

    [RelayCommand]
    private void BrowseEmotionAudio()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Audio Files|*.wav;*.mp3;*.flac|All Files|*.*",
            Title = "Select Emotion Reference Audio"
        };
        if (dlg.ShowDialog() == true)
        {
            EmotionAudioPath = dlg.FileName;
        }
    }

    [RelayCommand]
    private void SelectSavedVoice(VoiceProfile? profile)
    {
        if (profile == null) return;
        VoiceFilePath = profile.FilePath;
        VoiceFileName = profile.Name;
        EmotionMode = profile.EmotionMode;
        EmotionAlpha = profile.EmotionAlpha;
        var v = profile.EmotionVector;
        Joy        = v.Length > 0 ? v[0] : 0f;
        Anger      = v.Length > 1 ? v[1] : 0f;
        Sadness    = v.Length > 2 ? v[2] : 0f;
        Fear       = v.Length > 3 ? v[3] : 0f;
        Disgust    = v.Length > 4 ? v[4] : 0f;
        Melancholy = v.Length > 5 ? v[5] : 0f;
        Surprise   = v.Length > 6 ? v[6] : 0f;
        Calm       = v.Length > 7 ? v[7] : 0f;
    }

    [RelayCommand]
    private async Task GenerateAsync()
    {
        if (string.IsNullOrWhiteSpace(Text))
        {
            StatusText = "Please enter text to synthesize.";
            return;
        }
        if (IsIndic)
        {
            if (!_setupService.IsIndicSetupComplete)
            {
                StatusText = "Install Indic-Speak from the Setup page first.";
                return;
            }
            if (string.IsNullOrWhiteSpace(SelectedIndicSpeaker))
            {
                StatusText = "Please pick a speaker.";
                return;
            }
            if (!string.IsNullOrWhiteSpace(IndicSeed) && !int.TryParse(IndicSeed.Trim(), out _))
            {
                StatusText = "Seed must be a whole number (or empty for random).";
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(VoiceFilePath) || !System.IO.File.Exists(VoiceFilePath))
        {
            StatusText = "Please select a reference voice file.";
            return;
        }
        if (IsEcho && !_setupService.IsEchoSetupComplete)
        {
            StatusText = "Install Echo-TTS from the Setup page first.";
            return;
        }
        if (IsOmni)
        {
            if (!_setupService.IsOmniVoiceSetupComplete)
            {
                StatusText = "Install the OmniVoice voice designer from the Setup page first.";
                return;
            }
            if (!string.IsNullOrWhiteSpace(OmniSeed) && !int.TryParse(OmniSeed.Trim(), out _))
            {
                StatusText = "Seed must be a whole number (or empty for random).";
                return;
            }
        }
        if (IsIndexTts && EmotionMode == "audio" && (string.IsNullOrWhiteSpace(EmotionAudioPath) || !System.IO.File.Exists(EmotionAudioPath)))
        {
            StatusText = "Please select an emotion reference audio file.";
            return;
        }

        IsGenerating = true;
        HasError = false;
        GenerationProgress = 0;
        StatusText = "Generating speech...";

        using var progressCts = new CancellationTokenSource();
        var progressTask = AnimateProgressAsync(progressCts.Token);

        try
        {
            if (IsIndic) RememberIndicVoice();
            // The voice designer only loads while designing; give its GPU memory back to the engine
            if (_designer.IsRunning) await _designer.StopAsync();
            if (IsIndexTts && !_mainVm.IsBackendRunning && _mainVm.IsUnloaded && _mainVm.ReloadIndexTtsAsync is { } reload)
            {
                StatusText = "Loading IndexTTS-2 again...";
                await reload();
                if (!_mainVm.IsBackendRunning) throw new InvalidOperationException("IndexTTS-2 failed to load again.");
                StatusText = "Generating speech...";
            }
            var result = IsIndic
                ? await _indic.GenerateAsync(
                    new IndicRequest(Text, SelectedIndicSpeaker!, IndicStyle,
                        IndicTemperature, IndicTopP, IndicTopK,
                        int.TryParse(IndicSeed?.Trim(), out var seed) ? seed : null),
                    status => App.Current.Dispatcher.BeginInvoke(() => StatusText = status))
                : IsOmni
                ? await _omni.GenerateAsync(Text, VoiceFilePath,
                    new OmniVoiceSettings(OmniSteps, OmniGuidance, OmniSpeed,
                        int.TryParse(OmniSeed?.Trim(), out var omniSeed) ? omniSeed : null),
                    status => App.Current.Dispatcher.BeginInvoke(() => StatusText = status))
                : IsEcho
                ? await _echo.GenerateAsync(Text, VoiceFilePath,
                    new EchoSamplerSettings(EchoSteps, EchoCfgText, EchoCfgSpeaker, EchoSeed),
                    status => App.Current.Dispatcher.BeginInvoke(() => StatusText = status))
                : await _apiClient.GenerateAsync(new TTSRequest
                {
                    Text = Text,
                    VoiceFilePath = VoiceFilePath,
                    EmotionMode = EmotionMode,
                    EmotionAudioPath = EmotionMode == "audio" ? EmotionAudioPath : null,
                    EmotionAlpha = EmotionAlpha,
                    EmotionVector = [Joy, Anger, Sadness, Fear, Disgust, Melancholy, Surprise, Calm],
                    Temperature = Temperature,
                    TopP = TopP,
                    TopK = TopK,
                    MaxTokens = MaxTokens,
                });

            progressCts.Cancel();
            await progressTask;

            if (result.Success)
            {
                GenerationProgress = 100;
                LastOutputPath = result.AudioFilePath;
                StatusText = $"Generation complete! ({result.JobId})";
                // Remember the voice and its emotion settings; a failure here must not
                // turn a successful generation into an error.
                if (UsesVoiceSample)
                {
                    try { SaveCurrentVoice(); }
                    catch (Exception ex) { LogError($"Auto-saving voice failed: {ex.Message}"); }
                }
            }
            else
            {
                ShowError(result.ErrorMessage ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            progressCts.Cancel();
            await progressTask;
            ShowError(ex.Message);
        }
        finally
        {
            IsGenerating = false;
        }
    }

    private async Task AnimateProgressAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Continuation resumes on the UI thread, so no dispatcher hop is needed
                await Task.Delay(150, ct);
                GenerationProgress += (90.0 - GenerationProgress) * 0.06;
            }
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private void PlayOutput()
    {
        if (LastOutputPath == null || !System.IO.File.Exists(LastOutputPath)) return;

        if (IsPlaying)
        {
            _audioPlayer.Stop();
            IsPlaying = false;
        }
        else
        {
            try
            {
                _audioPlayer.Play(LastOutputPath);
                IsPlaying = true;
            }
            catch (Exception ex)
            {
                StatusText = $"Playback failed: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void SaveVoice()
    {
        if (string.IsNullOrWhiteSpace(VoiceFilePath) || !File.Exists(VoiceFilePath)) return;
        SaveCurrentVoice();
        StatusText = $"Saved \"{VoiceFileName}\" to the voice library.";
    }

    private void SaveCurrentVoice()
    {
        var name = Path.GetFileNameWithoutExtension(VoiceFilePath);
        VoiceFilePath = _voiceLibrary.SaveVoice(name, VoiceFilePath, EmotionMode, EmotionAlpha,
            [Joy, Anger, Sadness, Fear, Disgust, Melancholy, Surprise, Calm]);
    }

    /// <summary>Saves the Indic-Speak language, speaker and style so they're picked next time.</summary>
    private void RememberIndicVoice()
    {
        var settings = _settingsService.Settings;
        settings.IndicLanguage = SelectedIndicLanguage?.Code ?? settings.IndicLanguage;
        settings.IndicSpeaker = SelectedIndicSpeaker ?? settings.IndicSpeaker;
        settings.IndicStyle = IndicStyle ?? "";
        try { _settingsService.Save(); }
        catch (Exception ex) { LogError($"Saving Indic-Speak voice failed: {ex.Message}"); }
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
        HasError = true;
        StatusText = "Generation failed";
        LogError(message);
    }

    private static void LogError(string message)
    {
        try
        {
            PathHelper.EnsureDirectories();
            File.AppendAllText(PathHelper.LogFile,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ERROR: {message}{Environment.NewLine}");
        }
        catch { /* log write failure is non-fatal */ }
    }

    private void RefreshVoices()
    {
        SavedVoices = _voiceLibrary.GetVoices();
    }
}
