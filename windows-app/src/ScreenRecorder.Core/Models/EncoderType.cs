namespace ScreenRecorder.Core.Models;

/// <summary>实际用于编码的类型。优先级：NVENC &gt; QSV &gt; AMF &gt; Software。</summary>
public enum EncoderType
{
    NVENC,
    QSV,
    AMF,
    Software
}

/// <summary>用户在“高级设置”里的偏好。Auto = 按优先级自动选择最优编码器。</summary>
public enum EncoderPreference
{
    Auto,
    NVENC,
    QSV,
    AMF,
    Software
}
