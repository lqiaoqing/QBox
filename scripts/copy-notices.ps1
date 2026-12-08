param([Parameter(Mandatory = $true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$qboxRoot = Split-Path -Parent $PSScriptRoot
$licenseDirectory = Join-Path $OutputDirectory 'licenses'
New-Item -ItemType Directory -Path $licenseDirectory -Force | Out-Null
# 独立发布目录同时保留项目与第三方完整许可。
foreach ($notice in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
    Copy-Item -LiteralPath (Join-Path $qboxRoot $notice) -Destination (Join-Path $OutputDirectory $notice) -Force
}
Copy-Item -LiteralPath (Join-Path $qboxRoot 'third_party\pinyin-data\LICENSE') -Destination (Join-Path $licenseDirectory 'pinyin-data-LICENSE.txt') -Force
