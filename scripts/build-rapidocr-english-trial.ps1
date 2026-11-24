param(
    [Parameter(Mandatory = $true)][string]$RuntimeDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$build = Join-Path $workspace 'work/rapidocr-english-trial'
$runtime = (Resolve-Path -LiteralPath $RuntimeDirectory).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
$releaseRoot = (Join-Path $workspace 'releases') + [IO.Path]::DirectorySeparatorChar
if (!$output.StartsWith($releaseRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw '英文 OCR 试用程序必须输出到 releases 下'
}

New-Item -ItemType Directory -Force $build, $output | Out-Null
$archive = Join-Path $build 'upstream.zip'
if (!(Test-Path -LiteralPath $archive)) {
    curl.exe -fsSL 'https://codeload.github.com/hiroi-sora/RapidOCR-json/zip/refs/tags/v0.2.0' -o $archive
    if ($LASTEXITCODE -ne 0) { throw '无法下载 RapidOCR 源码' }
}
if ((Get-FileHash -LiteralPath $archive).Hash -ne '5CA612BD0783C508F280C700763138CDA30157A8EE1326D9D8ADDD853B944918') {
    throw 'RapidOCR 源码校验失败'
}

$source = Join-Path $build 'RapidOCR-json-0.2.0/cpp'
tar.exe -xf $archive -C $build --include 'RapidOCR-json-0.2.0/cpp/*'
if ($LASTEXITCODE -ne 0) { throw '无法解压 RapidOCR 源码' }
tar.exe -xf (Join-Path $source 'lib.7z') -C $source
if ($LASTEXITCODE -ne 0) { throw '无法解压 RapidOCR 构建依赖' }

# 保留原版裁图和解码，只调整英文识字模型内部的计算线程数。
$recognizer = Join-Path $source 'src/CrnnNet.cpp'
$code = [IO.File]::ReadAllText($recognizer)
$needle = '//sessionOptions.SetIntraOpNumThreads(numThread);'
if (!$code.Contains($needle)) { throw '找不到 RapidOCR 线程配置' }
[IO.File]::WriteAllText($recognizer, $code.Replace($needle, 'sessionOptions.SetIntraOpNumThreads(numThread < 4 ? numThread : 4);'))

# 负的检测上限仅由试用桥接传入，触发同一次识别中的漏框补测。
$header = Join-Path $source 'include/OcrLite.h'
$native = Join-Path $source 'src/OcrLite.cpp'
$code = [IO.File]::ReadAllText($header)
$signature = 'float unClipRatio = 2.0f, bool doAngle = true, bool mostAngle = true);'
if (!$code.Contains($signature)) { throw '找不到 RapidOCR 检测声明' }
[IO.File]::WriteAllText($header, $code.Replace($signature, $signature.Replace(');', ', bool adaptive = false);')))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'rapidocr/AdaptiveDetection.h') -Destination (Join-Path $source 'include')
$code = [IO.File]::ReadAllText($native)
$decode = '    cv::Mat originSrc = mat;'
$call = 'boxScoreThresh, boxThresh, unClipRatio, doAngle, mostAngle);'
$start = $code.IndexOf($decode)
$callAt = $code.IndexOf($call, $start)
$signature = 'float boxScoreThresh, float boxThresh, float unClipRatio, bool doAngle, bool mostAngle) {'
$lastSignature = $code.LastIndexOf($signature, [StringComparison]::Ordinal)
$det = 'dbNet.getTextBoxes(src, scale, boxScoreThresh, boxThresh, unClipRatio);'
if ($start -lt 0 -or $callAt -lt $start -or $lastSignature -le $callAt -or !$code.Contains($det)) {
    throw '找不到 RapidOCR 检测实现'
}
$code = $code.Insert($lastSignature + $signature.Length - 3, ', bool adaptive')
$code = $code.Insert($callAt + $call.Length - 2, ', adaptive')
$code = $code.Replace($decode, "    const bool adaptive = maxSideLen <= -1024 && maxSideLen >= -3840;`n    if (adaptive) maxSideLen = -maxSideLen;`n$decode")
$code = $code.Replace($det, "$det`n    if (adaptive) textBoxes = qbox::ImproveDetection(dbNet, src, originRect, scale, boxScoreThresh, boxThresh, unClipRatio, std::move(textBoxes));")
[IO.File]::WriteAllText($native, ('#include "AdaptiveDetection.h"' + "`n" + $code))

Push-Location $build
try {
    # 原版 ONNX 头文件通过兼容 API 调用新版运行库。
    [IO.File]::WriteAllLines((Join-Path $build 'onnxruntime.def'), @('LIBRARY onnxruntime.dll', 'EXPORTS', 'OrtGetApiBase'))
    lib.exe /nologo /machine:x64 /def:onnxruntime.def /out:qbox-ort.lib
    if ($LASTEXITCODE -ne 0) { throw 'ONNX Runtime 导入库构建失败' }

    $ortHeaders = Join-Path $source 'onnxruntime-static/windows-x64/include'
    $opencv = Join-Path $source 'opencv-static/windows-x64'
    $sources = Get-ChildItem (Join-Path $source 'src') -Filter '*.cpp' |
        Where-Object Name -NotIn 'OcrLiteCApi.cpp', 'OcrLiteJni.cpp'
    $libraries = Get-ChildItem (Join-Path $opencv 'x64/vc16/staticlib') -Filter '*.lib'
    cl.exe /nologo /MP4 /O2 /MT /EHsc /std:c++17 /utf-8 /wd4828 /DNDEBUG /DUNICODE /D_UNICODE /D__EXEC__ /DORT_DLL_IMPORT `
        "/I$source/include" "/I$ortHeaders" "/I$opencv/include" $sources.FullName `
        /link "/OUT:$output/QBox.RapidOCR.Adaptive.exe" qbox-ort.lib $libraries.FullName user32.lib advapi32.lib gdi32.lib shell32.lib
    if ($LASTEXITCODE -ne 0) { throw 'RapidOCR 英文试用程序构建失败' }
    Copy-Item -LiteralPath (Join-Path $runtime 'onnxruntime.dll'),
        (Join-Path $runtime 'onnxruntime_providers_shared.dll') -Destination $output -Force
} finally { Pop-Location }
