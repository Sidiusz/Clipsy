param([switch]$Benchmarks, [switch]$Hardware)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$compiler = & $vswhere -latest -products '*' -find 'VC/Tools/MSVC/**/bin/Hostx64/x64/cl.exe' | Select-Object -Last 1
if (!$compiler) { throw 'The Microsoft C++ x64 compiler is required.' }
$toolRoot = Split-Path (Split-Path (Split-Path (Split-Path $compiler -Parent) -Parent) -Parent) -Parent
$sdkRoot = (Get-ItemProperty 'HKLM:/SOFTWARE/Microsoft/Windows Kits/Installed Roots').KitsRoot10
$sdkVersion = Get-ChildItem (Join-Path $sdkRoot 'Lib') -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'um/x64/kernel32.lib') } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
$sdkInclude = Join-Path $sdkRoot "Include/$sdkVersion"
$saved = @{ INCLUDE = $env:INCLUDE; LIB = $env:LIB; PATH = $env:PATH }
try {
    $env:INCLUDE = (Join-Path $toolRoot 'include') + ';' + (Join-Path $sdkInclude 'ucrt') + ';' + (Join-Path $sdkInclude 'shared') + ';' + (Join-Path $sdkInclude 'um') + ';' + (Join-Path $sdkInclude 'winrt')
    $env:LIB = (Join-Path $toolRoot 'lib/x64') + ';' + (Join-Path $sdkRoot "Lib/$sdkVersion/ucrt/x64") + ';' + (Join-Path $sdkRoot "Lib/$sdkVersion/um/x64")
    $env:PATH = (Split-Path $compiler -Parent) + ';' + $env:PATH
    $buildDir = Join-Path $repoRoot '.tools/frame-pacing-tests'
    New-Item -ItemType Directory -Path $buildDir -Force | Out-Null
    $exe = Join-Path $buildDir 'FramePacingTests.exe'
    & $compiler /nologo /EHsc /std:c++17 /O2 /MT "/I$(Join-Path $repoRoot 'Clipsy.Capture')" (Join-Path $PSScriptRoot 'FramePacingTests.cpp') "/Fo$(Join-Path $buildDir 'FramePacingTests.obj')" "/Fe$exe"
    if ($LASTEXITCODE -ne 0) { throw 'Frame pacing test compilation failed.' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "Frame pacing tests failed: $LASTEXITCODE" }
    $pixels = Join-Path $buildDir 'CapturePixelsTests.exe'
    & $compiler /nologo /EHsc /std:c++17 /O2 /MT /utf-8 (Join-Path $repoRoot 'Clipsy.Tests/Native/CapturePixelsTests.cpp') "/Fo$(Join-Path $buildDir 'CapturePixelsTests.obj')" "/Fe$pixels"
    if ($LASTEXITCODE -ne 0) { throw 'Pixel test compilation failed.' }
    & $pixels
    if ($LASTEXITCODE -ne 0) { throw "Pixel tests failed: $LASTEXITCODE" }
    $fxc = Join-Path $sdkRoot "bin/$sdkVersion/x64/fxc.exe"
    & $fxc /nologo /T cs_5_0 /E CompareTiles /Fh (Join-Path $buildDir 'ChangedTiles.h') (Join-Path $repoRoot 'Clipsy.Capture/ChangedTiles.hlsl')
    if ($LASTEXITCODE -ne 0) { throw 'Tile shader compilation failed.' }
    & $fxc /nologo /T vs_5_0 /E VideoVS /Fh (Join-Path $buildDir 'VideoVS.h') (Join-Path $repoRoot 'Clipsy.Capture/VideoVertex.hlsl')
    if ($LASTEXITCODE -ne 0) { throw 'Video vertex shader compilation failed.' }
    & $fxc /nologo /T ps_5_0 /E VideoPS /Fh (Join-Path $buildDir 'VideoPS.h') (Join-Path $repoRoot 'Clipsy.Capture/Video.hlsl')
    if ($LASTEXITCODE -ne 0) { throw 'Video pixel shader compilation failed.' }
    $tiles = Join-Path $buildDir 'TileMapTests.exe'
    & $compiler /nologo /EHsc /std:c++17 /O2 /MT /utf-8 "/I$buildDir" (Join-Path $repoRoot 'Clipsy.Tests/Native/TileMapTests.cpp') "/Fo$(Join-Path $buildDir 'TileMapTests.obj')" "/Fe$tiles" d3d11.lib
    if ($LASTEXITCODE -ne 0) { throw 'Tile test compilation failed.' }
    & $tiles
    if ($LASTEXITCODE -ne 0) { throw "Tile tests failed: $LASTEXITCODE" }
    if ($Hardware) {
        & $tiles hardware
        if ($LASTEXITCODE -ne 0) { throw "GPU tests failed: $LASTEXITCODE" }
    }
    # Инструменты собираются отдельно. Сама сборка не запускает нагрузку или захват экрана.
    if ($Benchmarks) {
        $tools = @{
            VerifyVideo = @('mfplat.lib','mfreadwrite.lib','mfuuid.lib','shlwapi.lib','ole32.lib')
            GpuWorkload = @('d3d11.lib','d3dcompiler.lib','dxgi.lib')
        }
        foreach ($name in $tools.Keys) {
            $source = Join-Path $repoRoot "Clipsy.Tests/Native/$name.cpp"
            $libs = $tools[$name]
            & $compiler /nologo /EHsc /std:c++17 /O2 /MT /utf-8 $source "/Fo$(Join-Path $buildDir "$name.obj")" "/Fe$(Join-Path $buildDir "$name.exe")" @libs
            if ($LASTEXITCODE -ne 0) { throw "$name compilation failed." }
        }
    }
} finally {
    $env:INCLUDE = $saved.INCLUDE
    $env:LIB = $saved.LIB
    $env:PATH = $saved.PATH
}
