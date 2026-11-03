#requires -Version 5.1
# 查找本机图形化开发环境和原生构建工具，验证依赖后生成对应配置的视觉动态库。
# 构建失败时立即终止，避免界面项目继续复制过期的动态库。
[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$OpenCvRoot = 'D:\opencv\5.0.0\opencv'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# 将原生构建输出、脚本解码和外层构建任务统一为同一字符编码，防止中文日志乱码。
# 编译器的源码字符编码选项只控制源文件，不能代替构建输出的编码设置。
$nativeLogEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = $nativeLogEncoding
[Console]::OutputEncoding = $nativeLogEncoding
$OutputEncoding = $nativeLogEncoding
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio with Desktop development with C++ (MSVC v143).' }
$installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $installation) { throw 'No Visual Studio C++ build tools found.' }
$msbuild = Join-Path $installation 'MSBuild\Current\Bin\MSBuild.exe'
$nativeProject = Join-Path $PSScriptRoot 'Native\DigitalTwin.Vision.Native.vcxproj'
$suffix = if ($Configuration -eq 'Debug') { 'd' } else { '' }
foreach ($relative in @('build\include\opencv2\core\version.hpp', "build\x64\vc16\lib\opencv_world500$suffix.lib", "build\x64\vc16\bin\opencv_world500$suffix.dll")) {
    if (-not (Test-Path -LiteralPath (Join-Path $OpenCvRoot $relative))) { throw "Missing OpenCV dependency: $relative" }
}
& $msbuild $nativeProject /nologo /m /v:minimal "/p:Configuration=$Configuration" /p:Platform=x64 "/p:OpenCvRoot=$OpenCvRoot"
if ($LASTEXITCODE -ne 0) { throw "Native build failed: $LASTEXITCODE" }
