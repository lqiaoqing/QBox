param([switch]$Measure)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$env:DOTNET_CLI_HOME = Join-Path $repo 'work/dotnet-home'
$env:NUGET_PACKAGES = Join-Path $repo 'work/nuget-packages'
$dest = Join-Path $repo 'releases/1.3.30/EditorLab'
Push-Location $PSScriptRoot
try {
    npm ci --ignore-scripts --no-audit --no-fund
    if ($LASTEXITCODE) { throw '依赖安装失败' }
    npm run build
    if ($LASTEXITCODE) { throw '本地资源构建失败' }
    dotnet publish -c Release -o $dest -p:DebugType=embedded
    if ($LASTEXITCODE) { throw '试验版构建失败' }
    if ($Measure) {
        # 每组单独启动浏览器进程，避免上一组的页面和缓存混入内存数据。
        $previous = $env:QBOX_LAB_ENGINE
        try {
            foreach ($name in 'qbox','milkdown','tiptap','vditor') {
                $env:QBOX_LAB_ENGINE = $name
                $out = Join-Path $repo "work/lab-$name.json"
                $process = Start-Process -FilePath "$dest/QBox.EditorLab.exe" -ArgumentList ('--report "{0}"' -f $out) -WindowStyle Hidden -Wait -PassThru
                if ($process.ExitCode) { throw "$name 进程异常" }
                $result = (Get-Content -Raw -Encoding UTF8 $out | ConvertFrom-Json).results[0]
                if ($result.error) { throw $result.error }
                Write-Output $out
            }
        } finally { $env:QBOX_LAB_ENGINE = $previous }
    }
} finally { Pop-Location }
