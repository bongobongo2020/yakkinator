using System.IO;
using IndexTTSStudio.Helpers;

namespace IndexTTSStudio.Models;

/// <summary>The voice-design models Yakkinator can install; each runs python/voicedesign_server.py from its own venv.</summary>
public enum VoiceDesigner
{
    Qwen,
    Moss,
    OmniVoice,
    Breeze, // settings.json stores the number: add new ones at the end
}

/// <summary>Everything the app needs to know to install, start and describe one designer.</summary>
public record VoiceDesignerInfo(
    VoiceDesigner Id,
    string Name,
    /// <summary>What it's good at, shown in the design panel's model picker.</summary>
    string Tagline,
    /// <summary>--engine for voicedesign_server.py.</summary>
    string EngineArg,
    string ModelName,
    string WorkDir,
    string Python,
    string ModelDir,
    string? CodecDir,
    int PortOffset,
    /// <summary>Whether the model takes a language setting (the others infer it from the text).</summary>
    bool UsesLanguage,
    Func<bool> FilesPresent,
    /// <summary>Folder with the model's inference code, for models that don't ship it as a Python package.</summary>
    string? CodeDir = null,
    bool NeedsNvidia = false)
{
    public bool IsInstalled => (!NeedsNvidia || GpuInfo.HasNvidia) && File.Exists(Python) && FilesPresent();
}

public static class VoiceDesigners
{
    public static VoiceDesignerInfo Breeze { get; } = new(
        VoiceDesigner.Breeze, "Breeze TTS 2",
        "Follows free-form descriptions closely. English and Chinese. The sample text can include sounds " +
        "like (laugh), (sigh) or (clears throat). Needs an NVIDIA GPU. Non-commercial.",
        "breeze", "Breeze-TTS-2",
        PathHelper.BreezeDesignDir, PathHelper.BreezeDesignPython, PathHelper.BreezeDesignModelDir, null, 4, false,
        () => File.Exists(Path.Combine(PathHelper.BreezeDesignModelDir, "model-00001-of-00002.safetensors")) &&
              File.Exists(Path.Combine(PathHelper.BreezeDesignModelDir, "model-00002-of-00002.safetensors")) &&
              File.Exists(Path.Combine(PathHelper.BreezeDesignModelDir, "audio_tokenizer", "model.safetensors")) &&
              File.Exists(Path.Combine(PathHelper.BreezeDesignCodeDir, "breeze_infer", "runtime.py")),
        PathHelper.BreezeDesignCodeDir, NeedsNvidia: true);

    public static VoiceDesignerInfo Qwen { get; } = new(
        VoiceDesigner.Qwen, "Qwen3-TTS",
        "Good all-round. 10 languages. Can't do Irish or Scottish accents.",
        "qwen", "Qwen3-TTS-12Hz-1.7B-VoiceDesign",
        PathHelper.VoiceDesignDir, PathHelper.VoiceDesignPython, PathHelper.VoiceDesignModelDir, null, 0, true,
        () => File.Exists(Path.Combine(PathHelper.VoiceDesignModelDir, "model.safetensors")) &&
              File.Exists(Path.Combine(PathHelper.VoiceDesignModelDir, "speech_tokenizer", "model.safetensors")));

    public static VoiceDesignerInfo Moss { get; } = new(
        VoiceDesigner.Moss, "MOSS-VoiceGenerator",
        "Best for Irish accents, good for Scottish and British. English and Chinese.",
        "moss", "MOSS-VoiceGenerator",
        PathHelper.MossDesignDir, PathHelper.MossDesignPython, PathHelper.MossDesignModelDir, PathHelper.MossDesignCodecDir, 1, false,
        () => File.Exists(Path.Combine(PathHelper.MossDesignModelDir, "model.safetensors")) &&
              File.Exists(Path.Combine(PathHelper.MossDesignCodecDir, "model.safetensors.index.json")));

    public static VoiceDesignerInfo OmniVoice { get; } = new(
        VoiceDesigner.OmniVoice, "OmniVoice",
        "Fast and small. Understands gender, age, pitch, whisper and English accents " +
        "(American, British, Australian, Canadian, Indian, Chinese, Korean, Japanese, Portuguese, Russian). Non-commercial.",
        "omnivoice", "OmniVoice",
        PathHelper.OmniVoiceDesignDir, PathHelper.OmniVoiceDesignPython, PathHelper.OmniVoiceDesignModelDir, null, 2, false,
        () => File.Exists(Path.Combine(PathHelper.OmniVoiceDesignModelDir, "model.safetensors")) &&
              File.Exists(Path.Combine(PathHelper.OmniVoiceDesignModelDir, "audio_tokenizer", "model.safetensors")));

    /// <summary>In picker order: the default first.</summary>
    public static IReadOnlyList<VoiceDesignerInfo> All { get; } = [Breeze, Qwen, Moss, OmniVoice];

    public static VoiceDesignerInfo Get(VoiceDesigner id) => All.First(d => d.Id == id);
}
