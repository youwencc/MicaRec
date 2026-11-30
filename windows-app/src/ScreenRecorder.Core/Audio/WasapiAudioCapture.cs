using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ScreenRecorder.Core.Audio;

public enum AudioSourceKind
{
    /// <summary>系统声音（WASAPI Loopback，免驱动、免虚拟声卡）。</summary>
    SystemLoopback,

    /// <summary>默认麦克风。</summary>
    Microphone
}

/// <summary>采集格式，同时是传给 ffmpeg 的原始 PCM 描述（-f &lt;FfmpegFormat&gt; -ar -ac）。</summary>
public sealed record AudioFormatInfo(string FfmpegFormat, int SampleRate, int Channels, int BlockAlign)
{
    public int BytesPerSecond => SampleRate * BlockAlign;
}

/// <summary>
/// 基于 NAudio 的 WASAPI 采集。共享模式的混音格式通常是 32-bit float，
/// 这里不做重采样，直接把设备的原生格式告诉 ffmpeg，由 aresample 统一处理，减少 CPU 与延迟。
/// </summary>
public sealed class WasapiAudioCapture : IDisposable
{
    private readonly MMDevice _device;
    private readonly WasapiCapture _capture;
    private bool _started;

    /// <param name="deviceName">麦克风设备友好名；为空时用系统默认麦克风。</param>
    public WasapiAudioCapture(AudioSourceKind kind, string? deviceName = null)
    {
        Kind = kind;
        using var enumerator = new MMDeviceEnumerator();
        _device = kind == AudioSourceKind.SystemLoopback
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : FindMicrophone(enumerator, deviceName);

        _capture = kind == AudioSourceKind.SystemLoopback
            ? new WasapiLoopbackCapture(_device)
            : new WasapiCapture(_device);

        Format = DescribeFormat(_capture.WaveFormat);
        _capture.DataAvailable += OnData;
    }

    public AudioSourceKind Kind { get; }
    public AudioFormatInfo Format { get; }
    public string DeviceName => _device.FriendlyName;

    /// <summary>收到一块 PCM 数据（已拷贝，可在其它线程安全使用）。</summary>
    public event Action<byte[]>? DataAvailable;

    public void Start()
    {
        if (_started) return;
        _capture.StartRecording();
        _started = true;
    }

    public void Dispose()
    {
        _capture.DataAvailable -= OnData;
        try { if (_started) _capture.StopRecording(); } catch { /* 设备被拔出等 */ }
        _capture.Dispose();
        _device.Dispose();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        DataAvailable?.Invoke(copy);
    }

    /// <summary>按友好名找麦克风；找不到（被拔出/改名）时回退系统默认。</summary>
    private static MMDevice FindMicrophone(MMDeviceEnumerator enumerator, string? deviceName)
    {
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var match = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .FirstOrDefault(d => d.FriendlyName == deviceName);
            if (match is not null) return match;
        }
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
    }

    private static AudioFormatInfo DescribeFormat(WaveFormat wf)
    {
        var std = wf is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : wf;
        var fmt = (std.Encoding, std.BitsPerSample) switch
        {
            (WaveFormatEncoding.IeeeFloat, 32) => "f32le",
            (WaveFormatEncoding.Pcm, 16) => "s16le",
            (WaveFormatEncoding.Pcm, 24) => "s24le",
            (WaveFormatEncoding.Pcm, 32) => "s32le",
            _ => throw new NotSupportedException(
                ScreenRecorder.Core.Localization.Loc.F("err.audiocaps.fmt", std.Encoding, std.BitsPerSample))
        };
        return new AudioFormatInfo(fmt, wf.SampleRate, wf.Channels, wf.BlockAlign);
    }
}
