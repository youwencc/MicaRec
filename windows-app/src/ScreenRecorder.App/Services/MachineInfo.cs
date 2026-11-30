using Microsoft.Win32;

namespace ScreenRecorder.App.Services;

/// <summary>显卡厂商。用于把"适配器确实存在"和"编码器探测结果"交叉校验。</summary>
public enum GpuVendor
{
    Nvidia,
    Amd,
    Intel,
    Other
}

/// <summary>
/// 采集 CPU / 显卡型号，用于日志环境信息头。
/// 走注册表而不是 WMI：无需额外依赖，也不受 WMI 服务被禁用影响，耗时在毫秒级。
/// </summary>
public static class MachineInfo
{
    /// <summary>显示适配器类 GUID（Windows 固定的设备类）。</summary>
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>虚拟显示器驱动关键词：这些不是真的显卡，日志里列出来只会干扰排查。</summary>
    private static readonly string[] VirtualMarkers =
    {
        "virtual", "idd", "basic render", "basic display", "mirror", "remote display", "rdp"
    };

    /// <summary>CPU 型号 + 逻辑核心数，如 "Intel(R) Core(TM) i5-1035G1 @ 1.20GHz（8 线程）"。</summary>
    public static string Cpu()
    {
        var name = ReadCpuName();
        var threads = Environment.ProcessorCount;
        return string.IsNullOrWhiteSpace(name) ? $"{threads} 线程" : $"{name}（{threads} 线程）";
    }

    /// <summary>显卡型号列表（已过滤虚拟显示器；过滤后为空则返回原始列表）。</summary>
    public static IReadOnlyList<string> Gpus()
    {
        var all = ReadGpuNames();
        var real = all.Where(n => !IsVirtual(n)).ToList();
        return real.Count > 0 ? real : all;
    }

    /// <summary>一行显示全部显卡，多显卡用 " + " 连接；读不到时返回 "未知"。</summary>
    public static string GpuSummary()
    {
        var gpus = Gpus();
        return gpus.Count == 0 ? "未知" : string.Join(" + ", gpus);
    }

    /// <summary>本机实际存在的显卡厂商（去重，忽略无法识别的）。</summary>
    public static IReadOnlyList<GpuVendor> GpuVendors() =>
        Gpus().Select(Classify).Where(v => v != GpuVendor.Other).Distinct().ToList();

    /// <summary>
    /// 适配器型号 → 厂商。只认强特征词：显卡型号里出现 "Intel"、"Radeon"、"NVIDIA" 这类
    /// 厂商标识；识别不出的一律 Other，避免把虚拟适配器或驱动描述误判成独显。
    /// </summary>
    public static GpuVendor Classify(string adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName)) return GpuVendor.Other;
        var n = adapterName;

        if (Has(n, "nvidia") || Has(n, "geforce") || Has(n, "quadro") || Has(n, "rtx") || Has(n, "gtx"))
            return GpuVendor.Nvidia;
        if (Has(n, "amd") || Has(n, "radeon") || Has(n, "firepro"))
            return GpuVendor.Amd;
        if (Has(n, "intel") || Has(n, "iris") || Has(n, "arc graphics") || Has(n, "uhd graphics"))
            return GpuVendor.Intel;
        return GpuVendor.Other;

        static bool Has(string s, string word) => s.Contains(word, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ReadGpuNames()
    {
        var list = new List<string>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (cls is null) return list;

            foreach (var sub in cls.GetSubKeyNames())
            {
                // 只有 0000 / 0001 … 这类数字子键是实际适配器
                if (sub.Length != 4 || !sub.All(char.IsAsciiDigit)) continue;

                using var adapter = cls.OpenSubKey(sub);
                var desc = (adapter?.GetValue("DriverDesc") as string)?.Trim();
                if (string.IsNullOrWhiteSpace(desc)) continue;
                if (!list.Contains(desc, StringComparer.OrdinalIgnoreCase)) list.Add(desc);
            }
        }
        catch
        {
            // 读不到就算了，日志里显示"未知"即可，不能因为采集环境信息而影响导出
        }
        return list;
    }

    private static bool IsVirtual(string name) =>
        VirtualMarkers.Any(m => name.Contains(m, StringComparison.OrdinalIgnoreCase));
}
