using NAudio.CoreAudioApi;

namespace ScreenRecorder.Core.Audio;

/// <summary>枚举当前活跃的麦克风（WASAPI 采集端点），供"音频来源"下拉框选择。</summary>
public static class MicrophoneEnumerator
{
    public static IReadOnlyList<string> GetMicrophones()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Select(d => d.FriendlyName)
                .Distinct()
                .ToList();
        }
        catch
        {
            // 没有音频设备或 WASAPI 不可用：返回空列表，UI 下拉框为空即可
            return Array.Empty<string>();
        }
    }
}
