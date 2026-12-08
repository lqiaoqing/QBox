param(
    [Parameter(Mandatory)][string]$InnoCompiler,
    [Parameter(Mandatory)][string]$ChineseMessages,
    [string]$RuntimePackageSource = 'https://api.nuget.org/v3/index.json'
)

$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$messages = (Resolve-Path -LiteralPath $ChineseMessages).Path
if (Test-Path -LiteralPath $RuntimePackageSource) {
    $RuntimePackageSource = (Resolve-Path -LiteralPath $RuntimePackageSource).Path
}
$project = [xml](Get-Content -Raw -LiteralPath (Join-Path $workspace 'src\QBox.Desktop\QBox.Desktop.csproj'))
$version = $project.SelectSingleNode('/Project/PropertyGroup[not(@Condition)]/Version').InnerText
$release = (New-Item -ItemType Directory -Force (Join-Path $workspace "releases\$version")).FullName
$staging = Join-Path $release ('.portable-' + [guid]::NewGuid().ToString('N'))
$portable = New-Item -ItemType Directory (Join-Path $staging 'QBox') -Force
$archive = Join-Path $release "QBox-Portable-$version-x64.zip"

try {
    & (Join-Path $PSScriptRoot 'publish-desktop.ps1') -OutputDirectory $release -VersionOverride $version
    & $compiler "/DQBoxVersion=$version" "/DReleaseDirectory=$release" "/DChineseMessages=$messages" (Join-Path $PSScriptRoot 'qbox-installer.iss')
    if ($LASTEXITCODE -ne 0) { throw '轻量安装包编译失败' }

    $portableOptions = @{ OutputDirectory = $portable.FullName; VersionOverride = $version; SelfContained = $true; RuntimePackageSource = $RuntimePackageSource }
    & (Join-Path $PSScriptRoot 'publish-desktop.ps1') @portableOptions
    # ZIP 内只有一个 QBox 目录，解压时保留主程序、运行时及守护进程的相对位置。
    Compress-Archive -LiteralPath $portable.FullName -DestinationPath (Join-Path $staging 'portable.zip') -CompressionLevel Optimal
    Move-Item -LiteralPath (Join-Path $staging 'portable.zip') -Destination $archive -Force
} finally {
    if ((Test-Path -LiteralPath $staging) -and
        ((Split-Path -Parent (Resolve-Path -LiteralPath $staging).Path) -eq $release)) {
        Remove-Item -LiteralPath $staging -Recurse -Force
    }
}
