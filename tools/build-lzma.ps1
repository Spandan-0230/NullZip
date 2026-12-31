[CmdletBinding()]
param(
    [string[]]$Runtimes = @('win-x64', 'win-arm64'),
    [string]$OutputDirectory,
    [string]$ZigPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $root 'src\NullZip.Core\Native'
}
$sourceRoot = Join-Path $root 'src\NullZip.Core\Native\liblzma'
$stageRoot = Join-Path $root 'artifacts\lzma'

function Resolve-Zig {
    param([string]$Requested)
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        if (Test-Path $Requested -PathType Leaf) { return (Resolve-Path $Requested).Path }
        throw "Zig was not found at '$Requested'."
    }
    if (-not [string]::IsNullOrWhiteSpace($env:NULLZIP_ZIG) -and (Test-Path $env:NULLZIP_ZIG -PathType Leaf)) {
        return (Resolve-Path $env:NULLZIP_ZIG).Path
    }
    foreach ($name in @('zig.exe', 'zig')) {
        $command = Get-Command $name -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $command) { return $command.Source }
    }
    foreach ($python in @('python', 'py')) {
        $command = Get-Command $python -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -eq $command) { continue }
        try {
            $candidate = & $python -c "import os, ziglang; print(os.path.join(os.path.dirname(ziglang.__file__), 'zig.exe'))" 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($candidate)) {
                $candidate = $candidate.Trim()
                if (Test-Path $candidate -PathType Leaf) { return $candidate }
            }
        }
        catch {
            # Try the next interpreter.
        }
    }
    throw "Zig 0.13 or newer is required to build NullZip.Lzma.dll. Install it (for example 'pip install ziglang' or from ziglang.org) or pass -ZigPath / set NULLZIP_ZIG."
}

$zig = Resolve-Zig -Requested $ZigPath
if (-not (Test-Path $sourceRoot -PathType Container)) {
    throw "Missing vendored liblzma sources: $sourceRoot"
}

$includeDirs = @(
    'src\liblzma\api',
    'src\liblzma\common',
    'src\liblzma\check',
    'src\liblzma\lz',
    'src\liblzma\rangecoder',
    'src\liblzma\lzma',
    'src\liblzma\delta',
    'src\liblzma\simple',
    'src\common'
) | ForEach-Object { Join-Path $sourceRoot $_ }

$sources = @(
    Get-ChildItem (Join-Path $sourceRoot 'src\liblzma') -Recurse -Filter '*.c' -File |
        Sort-Object FullName |
        ForEach-Object { $_.FullName }
)
foreach ($commonSource in @('tuklib_cgroup.c', 'tuklib_cpucores.c', 'tuklib_physmem.c')) {
    $candidate = Join-Path $sourceRoot "src\common\$commonSource"
    if (-not (Test-Path $candidate -PathType Leaf)) {
        throw "Missing vendored liblzma source: $candidate"
    }
    $sources += $candidate
}
if ($sources.Count -lt 1) {
    throw "No liblzma sources were found under $sourceRoot."
}

$commonDefines = @(
    'WIN32',
    '_WINDOWS',
    'NDEBUG',
    'TUKLIB_SYMBOL_PREFIX=lzma_',
    'HAVE_VISIBILITY=0',
    'DLL_EXPORT',
    'PACKAGE_NAME="XZ Utils"',
    'PACKAGE_BUGREPORT="xz@tukaani.org"',
    'PACKAGE_URL="https://tukaani.org/xz/"',
    'HAVE_STDBOOL_H',
    'HAVE__BOOL',
    'HAVE_STDINT_H',
    'HAVE_INTTYPES_H',
    'HAVE_CHECK_CRC32',
    'TUKLIB_FAST_UNALIGNED_ACCESS',
    'HAVE___BUILTIN_ASSUME_ALIGNED',
    'MYTHREAD_VISTA',
    'HAVE_CHECK_CRC64',
    'HAVE_CHECK_SHA256',
    'HAVE_MF_HC3',
    'HAVE_MF_HC4',
    'HAVE_MF_BT2',
    'HAVE_MF_BT3',
    'HAVE_MF_BT4',
    'HAVE_ENCODER_LZMA1',
    'HAVE_ENCODER_LZMA2',
    'HAVE_ENCODER_DELTA',
    'HAVE_ENCODER_X86',
    'HAVE_ENCODER_ARM',
    'HAVE_ENCODER_ARMTHUMB',
    'HAVE_ENCODER_ARM64',
    'HAVE_ENCODER_POWERPC',
    'HAVE_ENCODER_IA64',
    'HAVE_ENCODER_SPARC',
    'HAVE_ENCODER_RISCV',
    'HAVE_ENCODERS',
    'HAVE_DECODER_LZMA1',
    'HAVE_DECODER_LZMA2',
    'HAVE_DECODER_DELTA',
    'HAVE_DECODER_X86',
    'HAVE_DECODER_ARM',
    'HAVE_DECODER_ARMTHUMB',
    'HAVE_DECODER_ARM64',
    'HAVE_DECODER_POWERPC',
    'HAVE_DECODER_IA64',
    'HAVE_DECODER_SPARC',
    'HAVE_DECODER_RISCV',
    'HAVE_DECODERS',
    'HAVE_LZIP_DECODER'
)

$targets = @{
    'win-x64' = @{ ZigTarget = 'x86_64-windows-gnu'; Arch = 'x64' }
    'win-arm64' = @{ ZigTarget = 'aarch64-windows-gnu'; Arch = 'arm64' }
}

Write-Host "Using Zig: $zig"
Write-Host "Compiling $($sources.Count) liblzma sources..."

foreach ($runtime in $Runtimes) {
    if (-not $targets.ContainsKey($runtime)) {
        throw "Unsupported runtime '$runtime'. Expected win-x64 or win-arm64."
    }
    $target = $targets[$runtime]
    $arch = [string]$target.Arch
    $stageDir = Join-Path $stageRoot $runtime
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $stagedDll = Join-Path $stageDir 'NullZip.Lzma.dll'

    $zigArgs = @(
        'cc',
        '-target', [string]$target.ZigTarget,
        '-shared',
        '-O2',
        '-DNDEBUG',
        '-fno-sanitize=undefined',
        '-Wno-unused-command-line-argument'
    )
    foreach ($define in $commonDefines) {
        if ($define -eq 'NDEBUG') { continue }
        $zigArgs += "-D$define"
    }
    if ($arch -eq 'x64') {
        foreach ($define in @('HAVE_IMMINTRIN_H', 'HAVE__MM_MOVEMASK_EPI8', 'HAVE_USABLE_CLMUL')) {
            $zigArgs += "-D$define"
        }
    }
    foreach ($include in $includeDirs) {
        $zigArgs += "-I$include"
    }
    $zigArgs += $sources
    $zigArgs += @('-o', $stagedDll)

    Write-Host "Building NullZip.Lzma.dll for $runtime..."
    & $zig @zigArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Zig compilation failed for NullZip.Lzma.dll ($runtime)."
    }
    if (-not (Test-Path $stagedDll -PathType Leaf)) {
        throw "NullZip.Lzma.dll was not produced for $runtime."
    }

    $ridOut = Join-Path $OutputDirectory $runtime
    New-Item -ItemType Directory -Force -Path $ridOut | Out-Null
    $finalDll = Join-Path $ridOut 'NullZip.Lzma.dll'
    Copy-Item $stagedDll $finalDll -Force
    $sizeKb = [math]::Round((Get-Item $finalDll).Length / 1KB, 1)
    $hash = (Get-FileHash $finalDll -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Built $finalDll ($sizeKb KB, SHA-256 $hash)"
}
