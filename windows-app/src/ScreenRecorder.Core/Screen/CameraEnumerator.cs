using System.ComponentModel;
using System.Text.RegularExpressions;
using ScreenRecorder.Core.Infrastructure;

namespace ScreenRecorder.Core.Screen;

/// <summary>通过 <c>ffmpeg -list_devices true -f dshow -i dummy</c> 枚举摄像头（DirectShow）。</summary>
public static partial class CameraEnumerator
{
    public static async Task<IReadOnlyList<string>> GetCamerasAsync(
        string? ffmpegPath = null, CancellationToken ct = default)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(
                ffmpegPath ?? FfmpegLocator.Locate(),
                new[] { "-hide_banner", "-nostdin", "-list_devices", "true", "-f", "dshow", "-i", "dummy" },
                TimeSpan.FromSeconds(8),
                ct).ConfigureAwait(false);

            // ffmpeg 把设备列表打印在 stderr，且因为没有真正的输入而以非 0 退出，这是正常的。
            return ParseVideoDevices(r.StdErr);
        }
        catch (Win32Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 兼容两种输出格式：
    /// 新版：<c>[dshow @ 0x..] "Integrated Camera" (video)</c>
    /// 旧版：分段标题 <c>DirectShow video devices</c> 下逐行列出设备名。
    /// </summary>
    public static IReadOnlyList<string> ParseVideoDevices(string stderr)
    {
        var devices = new List<string>();
        var section = string.Empty;

        foreach (var line in stderr.Split('\n'))
        {
            if (line.Contains("DirectShow video devices")) { section = "video"; continue; }
            if (line.Contains("DirectShow audio devices")) { section = "audio"; continue; }
            if (line.Contains("Alternative name")) continue;

            var m = DeviceLine().Match(line);
            if (!m.Success) continue;

            var kind = m.Groups["kind"].Success ? m.Groups["kind"].Value : section;
            if (kind == "video") devices.Add(m.Groups["name"].Value);
        }

        return devices.Distinct().ToList();
    }

    [GeneratedRegex("\"(?<name>[^\"]+)\"(\\s+\\((?<kind>video|audio|none)\\))?")]
    private static partial Regex DeviceLine();
}
