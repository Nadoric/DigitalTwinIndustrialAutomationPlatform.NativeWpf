#requires -Version 5.1
# 发布包含运行时的六十四位正式版本，并复制原生依赖与许可文件。
# 每次发布使用独立目录，保留已有发布结果以便回退与比较。
[CmdletBinding()]
param([string]$OpenCvRoot = 'D:\opencv\5.0.0\opencv')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Wpf\DigitalTwinIndustrialAutomationPlatform.csproj'
$output = Join-Path $PSScriptRoot ('artifacts\publish\Release_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_' + [Guid]::NewGuid().ToString('N').Substring(0,6))
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false "-p:OpenCvRoot=$OpenCvRoot" -o $output
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
foreach ($file in @('DigitalTwinIndustrialAutomationPlatform.NativeWpf.exe','DigitalTwin.Vision.Native.dll','opencv_world500.dll','opencv_videoio_ffmpeg500_64.dll','models\yolo26n.onnx','models\yolo26n.names.txt','licenses\Ultralytics-AGPL-3.0.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $output $file))) { throw "Publish output missing: $file" }
}
$licenses = Join-Path $output 'licenses'
$null = New-Item -ItemType Directory -Force -Path $licenses
Copy-Item -LiteralPath (Join-Path $OpenCvRoot 'LICENSE.txt') -Destination (Join-Path $licenses 'OpenCV-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $OpenCvRoot 'LICENSE_FFMPEG.txt') -Destination (Join-Path $licenses 'FFmpeg-LICENSE.txt')
Write-Host "Published: $output"
