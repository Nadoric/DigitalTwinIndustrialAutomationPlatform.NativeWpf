#requires -Version 5.1
# 根据所选配置构建原生动态库与界面；启用验证开关时再运行本机集成检查。
# 图像库根目录只影响本次构建参数，不修改系统环境变量。
[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$OpenCvRoot = 'D:\opencv\5.0.0\opencv',
    [switch]$Verify
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Wpf\DigitalTwinIndustrialAutomationPlatform.csproj'
& dotnet build $project -c $Configuration "-p:OpenCvRoot=$OpenCvRoot" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
if ($Verify) {
    & dotnet run --project (Join-Path $PSScriptRoot 'tests\Verify.csproj') -c $Configuration "-p:OpenCvRoot=$OpenCvRoot"
    if ($LASTEXITCODE -ne 0) { throw 'Verification failed.' }
}
