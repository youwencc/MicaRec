using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using ScreenRecorder.Core.Recorders;
using Serilog;

namespace ScreenRecorder.Core.Audio;

/// <summary>
/// 把一路 WASAPI 音频通过命名管道喂给 ffmpeg。
///
/// 为什么用命名管道而不是 stdin：stdin 要留给 "q" 命令做优雅停止（保证 moov/索引写完整），
/// 音频 PCM 走独立管道，二者互不干扰；两路音频（系统声音 + 麦克风）也各用一条管道。
///
/// 音频同步：WASAPI Loopback 在系统静音时不产生数据，ffmpeg 的音频时间线会“断掉”。
/// 泵线程以墙上时钟为基准，数据落后超过 100ms 就补静音，保证音频时间线连续、与视频对齐。
/// 再配合 ffmpeg 端的 aresample=async=1:first_pts=0 消除启动偏移。
/// </summary>
public sealed class AudioPipeWriter : IAsyncDisposable
{
    private static readonly ILogger Log = Serilog.Log.ForContext<AudioPipeWriter>();

    /// <summary>
    /// 队列积压上限（按秒折算的音频字节）：正常只有 10–30ms 的抖动缓冲，
    /// 一旦 ffmpeg 卡住 / 管道不读，泵线程会停在 WriteAsync 上，采集回调仍在入队。
    /// 没有上限时这里是纯内存黑洞（44.1k 立体声 16bit ≈ 176KB/s，卡 10 分钟就 100MB+），
    /// 所以超过 5 秒音频就丢最旧的块——宁可音频短暂断续，也不能把进程撑爆。
    /// </summary>
    private const double MaxQueuedSeconds = 5.0;

    private readonly WasapiAudioCapture _capture;
    private readonly NamedPipeServerStream _pipe;
    private readonly ConcurrentQueue<byte[]> _queue = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private readonly long _maxQueuedBytes;
    private long _queuedBytes;
    private long _droppedChunks;

    public AudioPipeWriter(AudioSourceKind kind, string tag, string? deviceName = null)
    {
        _capture = new WasapiAudioCapture(kind, deviceName);
        try
        {
            PipeName = $"screenrec_{Environment.ProcessId}_{tag}_{Guid.NewGuid():N}";
            _pipe = new NamedPipeServerStream(
                PipeName,
                PipeDirection.Out,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 1 << 20);

            // 上限必须在 Start() 之前算好：采集线程一起来就会回调 OnDataAvailable，
            // 若此时 cap 还是 0，第一块数据就会被当成超限丢掉。
            _maxQueuedBytes = Math.Max(1 << 20, (long)(_capture.Format.BytesPerSecond * MaxQueuedSeconds));
            _capture.DataAvailable += OnDataAvailable;
            _capture.Start();
            _pump = Task.Run(() => PumpAsync(_cts.Token));
        }
        catch
        {
            _capture.Dispose();
            throw;
        }
    }

    public string PipeName { get; }
    public string PipePath => $@"\\.\pipe\{PipeName}";
    public AudioFormatInfo Format => _capture.Format;
    public string DeviceName => _capture.DeviceName;

    public AudioInputSpec ToInputSpec() =>
        new(PipePath, Format.FfmpegFormat, Format.SampleRate, Format.Channels);

    /// <summary>采集回调（WASAPI 线程）：入队 + 限长，超限丢最旧的块。</summary>
    private void OnDataAvailable(byte[] chunk)
    {
        _queue.Enqueue(chunk);
        var total = Interlocked.Add(ref _queuedBytes, chunk.Length);
        var cap = _maxQueuedBytes;
        while (total > cap && _queue.TryDequeue(out var dropped))
        {
            total = Interlocked.Add(ref _queuedBytes, -dropped.Length);
            var n = Interlocked.Increment(ref _droppedChunks);
            // 只在前几次和每 100 次打一条，避免持续堆积时把日志刷爆
            if (n is 1 or 5 || n % 100 == 0)
                Log.Warning("音频积压超过 {Cap} KB，已丢弃 {Count} 个旧数据块（{Pipe}）", cap / 1024, n, PipeName);
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            await _pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

            // 连接建立前积压的数据属于“过去”，丢弃，以连接时刻作为音频时间线起点。
            while (_queue.TryDequeue(out var stale)) Interlocked.Add(ref _queuedBytes, -stale.Length);

            var fmt = Format;
            var clock = Stopwatch.StartNew();
            long written = 0;

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);

                while (_queue.TryDequeue(out var chunk))
                {
                    Interlocked.Add(ref _queuedBytes, -chunk.Length);
                    await _pipe.WriteAsync(chunk, ct).ConfigureAwait(false);
                    written += chunk.Length;
                }

                var expected = (long)(clock.Elapsed.TotalSeconds * fmt.BytesPerSecond);
                var deficit = expected - written;
                if (deficit > fmt.BytesPerSecond / 10)
                {
                    deficit -= deficit % fmt.BlockAlign;
                    await WriteSilenceAsync(deficit, ct).ConfigureAwait(false);
                    written += deficit;
                }
            }
        }
        catch (OperationCanceledException) { /* 正常停止 */ }
        catch (IOException) { /* ffmpeg 已关闭管道 */ }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "音频管道写入线程异常退出 ({Pipe})", PipeName);
        }
    }

    private async Task WriteSilenceAsync(long bytes, CancellationToken ct)
    {
        var block = new byte[Math.Min(bytes, 64 * 1024)];
        while (bytes > 0)
        {
            var n = (int)Math.Min(bytes, block.Length);
            await _pipe.WriteAsync(block.AsMemory(0, n), ct).ConfigureAwait(false);
            bytes -= n;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _capture.Dispose();
        try { await _pump.ConfigureAwait(false); } catch { /* 忽略 */ }
        _pipe.Dispose();
        _cts.Dispose();
    }
}
