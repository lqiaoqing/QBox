param(
    [Parameter(Mandatory)][string]$InnoCompiler,
    [Parameter(Mandatory)][string]$ChineseMessages
)

$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$messages = (Resolve-Path -LiteralPath $ChineseMessages).Path
$project = [xml](Get-Content -Raw -LiteralPath (Join-Path $workspace 'src\QBox.Desktop\QBox.Desktop.csproj'))
$version = $project.SelectSingleNode('/Project/PropertyGroup[not(@Condition)]/Version').InnerText
$release = (New-Item -ItemType Directory -Force (Join-Path $workspace "releases\$version")).FullName
# .NET 由微软单独分发，正式发布只生成使用系统运行时的安装包。
& (Join-Path $PSScriptRoot 'publish-desktop.ps1') -OutputDirectory $release -VersionOverride $version
& $compiler "/DQBoxVersion=$version" "/DReleaseDirectory=$release" "/DChineseMessages=$messages" (Join-Path $PSScriptRoot 'qbox-installer.iss')
if ($LASTEXITCODE -ne 0) { throw '轻量安装包编译失败' }
