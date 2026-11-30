#requires -Version 5.1
<#
  发布脚本：自包含 win-x64（用户无需安装 .NET），并检查 ffmpeg 是否已随包。
  用法：  powershell -ExecutionPolicy Bypass -File build\publish.ps1
  产物：  windows-app\publish\ScreenRecorder.exe
  体积：  .NET 8 运行时约 60MB + 精简 ffmpeg 约 25MB ≈ 85MB
#>
param(
    [string]$Configuration = "Release",
    [string]$Output = "publish"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\ScreenRecorder.App\ScreenRecorder.App.csproj"
$out = Join-Path $root $Output

Write-Host "==> dotnet publish ($Configuration, win-x64, self-contained)" -ForegroundColor Cyan
dotnet publish $project `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none `
    -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

$ffmpeg = Join-Path $out "ffmpeg\ffmpeg.exe"
if (-not (Test-Path $ffmpeg)) {
    Write-Warning "未在发布目录找到 ffmpeg\ffmpeg.exe。请把 ffmpeg.exe 放进 build\ffmpeg\ 后重新发布（见 build\ffmpeg\README.md）。"
} else {
    $size = [math]::Round((Get-Item $ffmpeg).Length / 1MB, 1)
    Write-Host "==> 已包含 ffmpeg ($size MB)" -ForegroundColor Green
}

$total = [math]::Round((Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB, 1)
Write-Host "==> 发布完成：$out（共 $total MB）" -ForegroundColor Green
Write-Host "    如需安装包：用 Inno Setup 编译 build\installer.iss"
