param([string]$OutputDirectory = 'releases\QBox', [switch]$GlobalNameSharing, [switch]$SkipRust, [string]$VersionOverride, [switch]$SelfContained, [string]$RuntimePackageSource = 'https://api.nuget.org/v3/index.json')
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$env:DOTNET_CLI_HOME = Join-Path $workspace 'work\dotnet-home'
$env:NUGET_PACKAGES = Join-Path $workspace 'work\nuget-packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $workspace 'work\nuget-http-cache'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
Push-Location $workspace
try {
    $modeArguments = @()
    if ($GlobalNameSharing) {
        # 使用独立 SDK 产物目录，避免把全局策略 DLL 留在标准版的 bin/obj 中。
        $modeArguments = @('-p:QBoxGlobalNameSharing=true', '-p:UseArtifactsOutput=true',
            ('-p:ArtifactsPath=' + (Join-Path $workspace 'work\global-sharing-build')))
    }
    if ($VersionOverride) {
        $modeArguments += "-p:Version=$VersionOverride"
    }
    $runtimeArguments = @('--self-contained', 'false', '-p:PublishSingleFile=true',
        '-p:PublishSelfContained=false', '-p:SelfContained=false', '-p:EnableRuntimePackDownload=false')
    if ($SelfContained) {
        # 主程序和守护进程共享本地运行时；仅兼容包从官方 NuGet 源还原运行时包。
        $runtimeArguments = @('--self-contained', 'true', '-p:PublishSingleFile=false',
            '-p:PublishSelfContained=true', '-p:SelfContained=true',
            "-p:RestoreSources=$RuntimePackageSource")
    }
    dotnet publish src\QBox.Desktop -c Release -r win-x64 -o $OutputDirectory @runtimeArguments `
        -p:EnableSingleFileAnalyzer=false -p:DebugType=embedded `
        -m:1 -nodeReuse:false -p:UseSharedCompilation=false --nologo @modeArguments
    if ($LASTEXITCODE -ne 0) { throw '窗口版发布失败' }
    dotnet publish src\QBox.DesktopGuard -c Release -r win-x64 -o $OutputDirectory @runtimeArguments `
        -p:EnableSingleFileAnalyzer=false -p:DebugType=embedded `
        -m:1 -nodeReuse:false -p:UseSharedCompilation=false --nologo @modeArguments
    if ($LASTEXITCODE -ne 0) { throw '桌面图标守护进程发布失败' }
    if (!$SkipRust) {
        Push-Location (Join-Path $workspace 'rust\qbox-engine')
        try {
            cargo build --release --lib
            if ($LASTEXITCODE -ne 0) { throw 'Rust 搜索引擎构建失败' }
        } finally { Pop-Location }
        $engineDll = Join-Path $workspace 'work\rust-target\release\qbox_engine.dll'
        if (-not (Test-Path -LiteralPath $engineDll)) { throw 'Rust 搜索引擎 DLL 不存在' }
        # 单文件发布只打包托管程序，sidecar 必须与 QBox.exe 同级供 LibraryImport 加载。
        Copy-Item -LiteralPath $engineDll -Destination (Join-Path $OutputDirectory 'qbox_engine.dll') -Force
    }
    & (Join-Path $PSScriptRoot 'copy-notices.ps1') -OutputDirectory $OutputDirectory
    if ($SelfContained) {
        $runtime = Get-Content -Raw -LiteralPath (Join-Path $OutputDirectory 'QBox.runtimeconfig.json') | ConvertFrom-Json
        foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
            $id = $framework.name.ToLowerInvariant()
            $pack = Join-Path $env:NUGET_PACKAGES "$id.runtime.win-x64\$($framework.version)"
            $notices = New-Item -ItemType Directory -Force (Join-Path $OutputDirectory "licenses\$id")
            $license = @(Get-ChildItem -LiteralPath $pack -File | Where-Object Name -in @('LICENSE', 'LICENSE.TXT'))
            if ($license.Count -eq 0) { throw "运行时包缺少许可文件：$id" }
            $license | Copy-Item -Destination $notices.FullName
            $thirdParty = Join-Path $pack 'THIRD-PARTY-NOTICES.TXT'
            if (Test-Path -LiteralPath $thirdParty -PathType Leaf) {
                Copy-Item -LiteralPath $thirdParty -Destination $notices.FullName
            }
        }
    }
} finally { Pop-Location }
