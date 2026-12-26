using System.IO;
using System.Runtime.InteropServices;

namespace IndexTTSStudio.Helpers;

/// <summary>
/// Whether this PC can run CUDA. Setup installs the CUDA build of PyTorch (~2.5 GB) only when it can,
/// and the much smaller CPU build otherwise (AMD, Intel or no graphics card).
/// </summary>
public static class GpuInfo
{
    /// <summary>
    /// Asks the NVIDIA driver itself (nvcuda.dll, which only the driver installs) how many CUDA devices
    /// there are, so a leftover DLL from a removed card doesn't count. Checked once per run.
    /// Setting CUDA_VISIBLE_DEVICES=-1 hides the card, which is how to test CPU mode on an NVIDIA PC.
    /// </summary>
    public static bool HasNvidia => _hasNvidia.Value;

    private static readonly Lazy<bool> _hasNvidia = new(Detect);

    /// <summary>PyTorch's package index for this PC.</summary>
    public static string TorchIndexUrl => $"https://download.pytorch.org/whl/{(HasNvidia ? "cu128" : "cpu")}";

    /// <summary>Version suffix of PyTorch builds from <see cref="TorchIndexUrl"/>.</summary>
    public static string TorchBuildTag => HasNvidia ? "+cu128" : "+cpu";

    public static string TorchInstallStatus => HasNvidia
        ? "NVIDIA GPU found: installing PyTorch with CUDA (~2.5 GB, this takes a while)..."
        : "No NVIDIA GPU found: installing the CPU version of PyTorch (no CUDA)...";

    /// <summary>How long one generation may take before the app gives up; a CPU is many times slower.</summary>
    public static TimeSpan GenerationTimeout => HasNvidia ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(3);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuInit(uint flags);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuDeviceGetCount(out int count);

    private static bool Detect()
    {
        try
        {
            if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"), out var lib))
                return false;
            // The library stays loaded: unloading the driver DLL after cuInit isn't supported
            return NativeLibrary.TryGetExport(lib, "cuInit", out var init) &&
                   NativeLibrary.TryGetExport(lib, "cuDeviceGetCount", out var getCount) &&
                   Marshal.GetDelegateForFunctionPointer<CuInit>(init)(0) == 0 &&
                   Marshal.GetDelegateForFunctionPointer<CuDeviceGetCount>(getCount)(out var count) == 0 &&
                   count > 0;
        }
        catch (Exception ex) when (ex is BadImageFormatException or DllNotFoundException or SEHException)
        {
            return false;
        }
    }
}
