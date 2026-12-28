using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed record CompatibilityCheckResult(
    bool IsCompatible,
    string? WarningMessage,
    OutputVideoCodec SuggestedVideoCodec,
    OutputAudioCodec SuggestedAudioCodec);

/// <summary>
/// Validates container ↔ video codec ↔ audio codec compatibility and resolves container extensions and defaults.
/// </summary>
public static class FormatCompatibility
{
    public static string GetExtension(OutputContainer container, string? sourceExtension = null) => container switch
    {
        OutputContainer.Mp4 => ".mp4",
        OutputContainer.Mkv => ".mkv",
        OutputContainer.WebM => ".webm",
        OutputContainer.Mov => ".mov",
        OutputContainer.Gif => ".gif",
        OutputContainer.SameAsSource => NormalizeSourceExt(sourceExtension),
        _ => ".mp4"
    };

    public static OutputContainer ResolveEffectiveContainer(OutputContainer container, string? sourceExtension)
    {
        if (container != OutputContainer.SameAsSource)
            return container;

        return NormalizeSourceExt(sourceExtension) switch
        {
            ".mkv" => OutputContainer.Mkv,
            ".webm" => OutputContainer.WebM,
            ".mov" => OutputContainer.Mov,
            ".gif" => OutputContainer.Gif,
            _ => OutputContainer.Mp4
        };
    }

    public static OutputAudioCodec GetDefaultAudioCodecForContainer(OutputContainer effectiveContainer) =>
        effectiveContainer switch
        {
            OutputContainer.WebM => OutputAudioCodec.Opus,
            OutputContainer.Gif => OutputAudioCodec.Auto,
            _ => OutputAudioCodec.Aac
        };

    public static OutputVideoCodec GetDefaultVideoCodecForContainer(OutputContainer effectiveContainer, ExportPreset preset)
    {
        if (effectiveContainer == OutputContainer.WebM)
            return preset == ExportPreset.Av1Nvenc ? OutputVideoCodec.Av1 : OutputVideoCodec.Vp9;

        return preset switch
        {
            ExportPreset.HevcNvenc => OutputVideoCodec.Hevc,
            ExportPreset.Av1Nvenc => OutputVideoCodec.Av1,
            _ => OutputVideoCodec.H264
        };
    }

    public static CompatibilityCheckResult Check(
        OutputContainer container,
        OutputVideoCodec videoCodec,
        OutputAudioCodec audioCodec,
        string? sourceExtension = null)
    {
        var effContainer = ResolveEffectiveContainer(container, sourceExtension);

        if (effContainer == OutputContainer.Gif)
        {
            return new CompatibilityCheckResult(
                IsCompatible: true,
                WarningMessage: null,
                SuggestedVideoCodec: OutputVideoCodec.Auto,
                SuggestedAudioCodec: OutputAudioCodec.Auto);
        }

        if (effContainer == OutputContainer.WebM)
        {
            var badVideo = videoCodec is OutputVideoCodec.H264 or OutputVideoCodec.Hevc or OutputVideoCodec.ProRes;
            var badAudio = audioCodec is OutputAudioCodec.Aac or OutputAudioCodec.Mp3 or OutputAudioCodec.Flac;
            if (badVideo || badAudio)
            {
                var reasons = new List<string>();
                if (badVideo) reasons.Add($"видеокодек {videoCodec} не поддерживается в WebM (нужен VP9 или AV1)");
                if (badAudio) reasons.Add($"аудиокодек {audioCodec} не поддерживается в WebM (нужен Opus)");
                return new CompatibilityCheckResult(
                    IsCompatible: false,
                    WarningMessage: string.Join("; ", reasons) + ".",
                    SuggestedVideoCodec: badVideo ? OutputVideoCodec.Vp9 : videoCodec,
                    SuggestedAudioCodec: badAudio ? OutputAudioCodec.Opus : audioCodec);
            }
        }

        if (effContainer == OutputContainer.Mp4 && videoCodec == OutputVideoCodec.ProRes)
        {
            return new CompatibilityCheckResult(
                IsCompatible: false,
                WarningMessage: "ProRes не поддерживается контейнером MP4. Используйте MOV или MKV.",
                SuggestedVideoCodec: OutputVideoCodec.H264,
                SuggestedAudioCodec: audioCodec);
        }

        if (effContainer == OutputContainer.Mov && videoCodec == OutputVideoCodec.Vp9)
        {
            return new CompatibilityCheckResult(
                IsCompatible: false,
                WarningMessage: "VP9 плохо совместим с контейнером MOV. Используйте WebM или MKV.",
                SuggestedVideoCodec: OutputVideoCodec.H264,
                SuggestedAudioCodec: audioCodec);
        }

        if (effContainer == OutputContainer.Mov && audioCodec == OutputAudioCodec.Opus)
        {
            return new CompatibilityCheckResult(
                IsCompatible: false,
                WarningMessage: "Opus не стандартен для MOV. Используйте AAC/FLAC или контейнер MKV/WebM.",
                SuggestedVideoCodec: videoCodec,
                SuggestedAudioCodec: OutputAudioCodec.Aac);
        }

        return new CompatibilityCheckResult(true, null, videoCodec, audioCodec);
    }

    public static (int Width, int Height)? GetPresetDimensions(ResolutionPreset preset, int customWidth, int customHeight) => preset switch
    {
        ResolutionPreset.Uhd4K => (3840, 2160),
        ResolutionPreset.Qhd1440p => (2560, 1440),
        ResolutionPreset.Fhd1080p => (1920, 1080),
        ResolutionPreset.Hd720p => (1280, 720),
        ResolutionPreset.Sd480p => (854, 480),
        ResolutionPreset.Vertical1080x1920 => (1080, 1920),
        ResolutionPreset.Vertical720x1280 => (720, 1280),
        ResolutionPreset.Square1080 => (1080, 1080),
        ResolutionPreset.Custom when customWidth >= 16 && customHeight >= 16 => (EnsureEven(customWidth), EnsureEven(customHeight)),
        _ => null
    };

    public static int EnsureEven(int value)
    {
        var clamped = Math.Clamp(value, 16, 7680);
        return (clamped % 2 == 0) ? clamped : clamped - 1;
    }

    private static string NormalizeSourceExt(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".mp4";
        var lower = ext.Trim().ToLowerInvariant();
        if (!lower.StartsWith('.')) lower = "." + lower;
        return lower is ".mp4" or ".mkv" or ".mov" or ".webm" or ".avi" or ".ts" or ".m4v" ? lower : ".mp4";
    }
}
