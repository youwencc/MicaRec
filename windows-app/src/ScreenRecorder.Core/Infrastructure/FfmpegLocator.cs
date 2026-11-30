namespace ScreenRecorder.Core.Infrastructure;

/// <summary>定位 ffmpeg.exe：根目录下 ffmpeg 文件夹 → 根目录 → 开发目录 build/ffmpeg → PATH。</summary>
public static class FfmpegLocator
{
    /// <summary>程序根目录（MicaRec.exe 所在目录）；缺失 ffmpeg 时提示用户就放这里。</summary>
    public static string AppDirectory { get; } =
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <summary>按优先级排列的候选位置（不含 PATH）。</summary>
    private static readonly string[] Candidates =
    {
        Path.Combine(AppDirectory, "ffmpeg", "ffmpeg.exe"),
        Path.Combine(AppDirectory, "ffmpeg.exe"),
        // 开发时：src/ScreenRecorder.App/bin/Debug/net8.0-windows/ → 仓库根目录/build/ffmpeg
        Path.Combine(AppDirectory, "..", "..", "..", "..", "..", "build", "ffmpeg", "ffmpeg.exe")
    };

    public static string Locate()
    {
        foreach (var candidate in Candidates)
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        return "ffmpeg.exe"; // 交给 PATH
    }

    /// <summary>找到返回完整路径，找不到返回 null（不回退到 PATH）。用于启动时判断要不要提示用户。</summary>
    public static string? TryLocate()
    {
        foreach (var candidate in Candidates)
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>推荐放置位置之一：程序根目录下的 ffmpeg 文件夹。</summary>
    public static string FfmpegSubdirectory => Path.Combine(AppDirectory, "ffmpeg");
}
