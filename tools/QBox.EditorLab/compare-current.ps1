# 复用 d8f518c 对照包的测试入口，仅在新版本试验目录替换被测页面，原始基线保留。
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$baseline = Join-Path $repo 'releases/1.3.30/EditorLab'
if (!(Test-Path "$baseline/QBox.EditorLab.exe")) { throw '请先在 codex/notes-editor-lab 上运行 tools/QBox.EditorLab/run.ps1 构建对照包。' }
$version = ([xml](Get-Content "$repo/src/QBox.Desktop/QBox.Desktop.csproj" -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $version -eq '1.3.30') { throw '需要独立于基线的当前桌面版本号' }
$dest = Join-Path $repo "releases/$version/EditorLab"
New-Item -Path $dest -ItemType Directory -Force | Out-Null
Copy-Item "$baseline/*" -Destination $dest -Recurse -Force
$old = Get-Content "$baseline/www/qbox.html" -Raw -Encoding UTF8
$bridge = [regex]::Match($old,'(?s)window\.lab = \{.*?\n  \};').Value
$source = Get-Content "$repo/src/QBox.Desktop/Notes/NoteEditorHtml.cs" -Raw -Encoding UTF8
$doc = [regex]::Match($source,'(?s)<!DOCTYPE html>.*?</html>').Value
$ready = "post({ type: 'ready' });"
if (!$bridge -or !$doc.Contains($ready)) { throw '试验入口与速记页面不匹配' }
$doc.Replace($ready,$bridge) | Set-Content "$dest/www/qbox.html" -Encoding UTF8
$previous = $env:QBOX_LAB_ENGINE
try {
    $env:QBOX_LAB_ENGINE = 'qbox'
    $out = Join-Path $repo 'work/lab-enhanced.json'
    $p = Start-Process -FilePath "$dest/QBox.EditorLab.exe" -ArgumentList ('--report "{0}"' -f $out) -PassThru -WindowStyle Hidden
    $p.WaitForExit()
    if ($p.ExitCode) { throw '试验进程异常' }
    $result = (Get-Content -Raw -Encoding UTF8 $out | ConvertFrom-Json).results[0]
    if ($result.error) { throw $result.error }
    foreach ($entry in $result.timing) {
        if ($entry.timeouts -or $entry.correct -ne $entry.total) { throw '文末选区或追加位置异常' }
    }
    if ($result.cases[3].after -notmatch '2\. 第二项') { throw '嵌套列表编号错误' }
    Write-Output $out
} finally { $env:QBOX_LAB_ENGINE = $previous }
