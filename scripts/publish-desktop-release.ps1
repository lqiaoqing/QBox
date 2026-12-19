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
    $installRoots = @(${env:ProgramFiles(x86)}, $env:ProgramFiles)
    if ($env:LOCALAPPDATA) { $installRoots += Join-Path $env:LOCALAPPDATA 'Programs' }
    foreach ($installRoot in ($installRoots | Where-Object { $_ })) {
        $compilerPaths += Join-Path $installRoot 'Inno Setup 6\ISCC.exe'
    }
    $InnoCompiler = $compilerPaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$InnoCompiler) { $InnoCompiler = (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue).Source }
    if (!$InnoCompiler) { throw 'Inno Setup 6.5+ is required. Run: winget install --id JRSoftware.InnoSetup -e -s winget. For a custom location, pass -InnoCompiler.' }
}
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
if (!$ChineseMessages) {
    $compilerFolder = Split-Path -Parent $compiler
    $ChineseMessages = @(
        (Join-Path $localTools 'ChineseSimplified.isl')
        (Join-Path $compilerFolder 'Languages\ChineseSimplified.isl')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$ChineseMessages) { throw 'ChineseSimplified.isl was not found. See DEVELOPING.md for the download link, or pass -ChineseMessages.' }
}
$messages = (Resolve-Path -LiteralPath $ChineseMessages).Path
$project = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $workspace 'src\QBox.Desktop\QBox.Desktop.csproj'))
$version = $project.SelectSingleNode('/Project/PropertyGroup[not(@Condition)]/Version').InnerText
$release = (New-Item -ItemType Directory -Force (Join-Path $workspace "releases\$version")).FullName
# 正式版使用 C# 搜索引擎，Rust 仅用于单独的试验构建。
& (Join-Path $PSScriptRoot 'publish-desktop.ps1') -OutputDirectory $release -VersionOverride $version -SkipRust
& $compiler "/DQBoxVersion=$version" "/DReleaseDirectory=$release" "/DChineseMessages=$messages" (Join-Path $PSScriptRoot 'qbox-installer.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compiler failed (exit code $LASTEXITCODE)." }
$installerPath = Join-Path $release "QBox-Setup-$version-x64.exe"
$manifestPath = Join-Path $release 'latest.json'
# 生成静态更新清单，供客户端直接从 GitHub Release 下载校验并避开 API 限流。
$manifest = [ordered]@{
    version = $version
    tag     = "v$version"
    file    = [System.IO.Path]::GetFileName($installerPath)
    size    = (Get-Item -LiteralPath $installerPath).Length
    sha256  = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
}
# 合并版本更新摘要（docs/releases/<version>/highlights.json），缺少摘要文件时保持原有清单结构。
$highlightsPath = Join-Path $workspace "docs\releases\$version\highlights.json"
if (Test-Path -LiteralPath $highlightsPath -PathType Leaf) {
    $notes = Get-Content -Raw -Encoding UTF8 -LiteralPath $highlightsPath | ConvertFrom-Json
    if ($notes.title) { $manifest.title = [string]$notes.title }
    if ($notes.publishedAt) { $manifest.publishedAt = [string]$notes.publishedAt }
    if ($null -ne $notes.highlights) {
        $items = @($notes.highlights | ForEach-Object {
            [ordered]@{ title = [string]$_.title; description = [string]$_.description }
        })
        if ($items.Count -gt 0) { $manifest.highlights = $items }
    }
}
$manifestJson = $manifest | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($manifestPath, $manifestJson + "`n", [System.Text.UTF8Encoding]::new($false))
Write-Host ("Installer: " + $installerPath)
Write-Host ("Latest manifest: " + $manifestPath)
