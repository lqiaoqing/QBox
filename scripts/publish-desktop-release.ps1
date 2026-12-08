param(
    [string]$InnoCompiler,
    [string]$ChineseMessages
)

$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$localTools = Join-Path $workspace 'work\installer-tools'
# 优先使用仓库本机准备的工具，其次查找常见的 Inno Setup 安装目录。
if (!$InnoCompiler) {
    $compilerPaths = @(Join-Path $localTools 'Inno Setup 6\ISCC.exe')
    foreach ($programFiles in (@(${env:ProgramFiles(x86)}, $env:ProgramFiles) | Where-Object { $_ })) {
        $compilerPaths += Join-Path $programFiles 'Inno Setup 6\ISCC.exe'
    }
    $InnoCompiler = $compilerPaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$InnoCompiler) { $InnoCompiler = (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue).Source }
    if (!$InnoCompiler) { throw 'Inno Setup 6 was not found. Install it or specify -InnoCompiler.' }
}
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
if (!$ChineseMessages) {
    $compilerFolder = Split-Path -Parent $compiler
    $ChineseMessages = @(
        (Join-Path $localTools 'ChineseSimplified.isl')
        (Join-Path $compilerFolder 'Languages\ChineseSimplified.isl')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$ChineseMessages) { throw 'ChineseSimplified.isl was not found. Place it in work\installer-tools or specify -ChineseMessages.' }
}
$messages = (Resolve-Path -LiteralPath $ChineseMessages).Path
$project = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $workspace 'src\QBox.Desktop\QBox.Desktop.csproj'))
$version = $project.SelectSingleNode('/Project/PropertyGroup[not(@Condition)]/Version').InnerText
$release = (New-Item -ItemType Directory -Force (Join-Path $workspace "releases\$version")).FullName
# .NET 由微软单独分发，正式发布只生成使用系统运行时的安装包。
& (Join-Path $PSScriptRoot 'publish-desktop.ps1') -OutputDirectory $release -VersionOverride $version
& $compiler "/DQBoxVersion=$version" "/DReleaseDirectory=$release" "/DChineseMessages=$messages" (Join-Path $PSScriptRoot 'qbox-installer.iss')
if ($LASTEXITCODE -ne 0) { throw '轻量安装包编译失败' }
Write-Host ("Installer: " + (Join-Path $release "QBox-Setup-$version-x64.exe"))
