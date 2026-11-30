# MicaRec · Windows 轻量录屏工具

WPF（.NET 8）+ 外部 ffmpeg 进程的轻量屏幕录制工具：自动探测显卡并优先使用硬件编码（NVIDIA NVENC / Intel QSV / AMD AMF），不支持硬编时回退 libx264 软编保底。仅支持 Windows x64。


## 作者：B站电脑小百科
## 作者网站：https://weget.site/
## QQ:2591735711

## 特性

- **硬编自动适配**：启动时探测 NVENC / QSV / AMF，按显卡自动选择，软编兜底；
- **画质保真**：硬编统一 nv12、软编 yuv420p，显式 `scale=out_color_matrix=bt709`，避免偏色；
- **全屏 / 区域录制**，多显示器支持（ddagrab 输出序号，全屏自动回退 gdigrab）；
- **系统声音 + 麦克风混音**（WASAPI，NAudio）；
- **自包含发布**：用户机器无需安装 .NET 运行时。

## 仓库结构

```
windows-app/                  主工程
├─ ScreenRecorder.sln
├─ src/ScreenRecorder.App     WPF 主程序（MVVM，CommunityToolkit.Mvvm）
├─ src/ScreenRecorder.Core    录制 / 编码探测 / 音频管道纯逻辑库（Serilog）
├─ src/ScreenRecorder.Tests   xUnit 测试
├─ build/publish.ps1          发布脚本（self-contained win-x64）
├─ build/installer.iss        Inno Setup 6 安装包脚本
└─ build/ffmpeg/              放置 ffmpeg.exe（二进制不入库，见下方说明）
```

## 快速开始

开发运行（需 .NET 8 SDK）：

```powershell
cd windows-app
dotnet run --project src/ScreenRecorder.App
```

正式发布（自包含，含 ffmpeg）：

```powershell
cd windows-app
powershell -ExecutionPolicy Bypass -File build/publish.ps1
```

安装包（Inno Setup 6）：

```powershell
cd windows-app
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" build/installer.iss
```

## ffmpeg 说明

仓库不含 ffmpeg 二进制。构建前把 `ffmpeg.exe` 放入 `windows-app/build/ffmpeg/`，程序按
`程序目录\ffmpeg\` → `程序目录\` → `build\ffmpeg\` → `PATH` 的顺序查找。

- 推荐 **gyan.dev 的 FFmpeg 7.1.x `essentials_build`（GPL）**；
- 版本直接影响 NVIDIA 驱动兼容下限（7.1.x 要求驱动 ≥ 537.13），**不要盲目升级到 8.x/9.x**，老驱动机器 NVENC 会全部探测失败；
- 本程序以独立进程方式调用 ffmpeg，不链接其代码；分发 GPL 版 ffmpeg 需遵守其许可证（附带许可文本、提供源码获取方式）。

## 测试

```powershell
cd windows-app
dotnet test src/ScreenRecorder.Tests/ScreenRecorder.Tests.csproj -c Release
```

## 许可证

本项目代码以 [Apache-2.0](LICENSE) 协议开源。ffmpeg 为外部独立进程调用，其自身许可证见 [ffmpeg 官方许可页](https://www.ffmpeg.org/legal.html)。
