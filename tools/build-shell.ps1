[CmdletBinding()]
param(
    [string[]]$Runtimes = @('win-x64', 'win-arm64'),
    [string]$Configuration = 'Release',
    [string]$OutputDirectory,
    [string]$ZigPath,
    [string]$LinkPath,
    [string]$WindowsSdkLibRoot
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $root 'artifacts\shell'
}
$source = Join-Path $root 'src\NullZip.Shell\shell_extension.cpp'
$defFile = Join-Path $root 'src\NullZip.Shell\NullZip.Shell.def'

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
    throw "Zig 0.13 or newer is required to build NullZip.Shell.dll. Install it (for example 'pip install ziglang' or from ziglang.org) or pass -ZigPath / set NULLZIP_ZIG."
}

function Resolve-MsvcLink {
    param([string]$Requested)
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        if (Test-Path $Requested -PathType Leaf) { return (Resolve-Path $Requested).Path }
        throw "MSVC link.exe was not found at '$Requested'."
    }
    $candidates = @()
    $vsRoots = @()
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere -PathType Leaf) {
        $located = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($located)) {
            $vsRoots += $located.Trim()
        }
    }
    foreach ($edition in @('Community', 'Professional', 'Enterprise', 'BuildTools')) {
        $vsRoots += (Join-Path $env:ProgramFiles "Microsoft Visual Studio\2022\$edition")
        $vsRoots += (Join-Path $env:ProgramFiles "Microsoft Visual Studio\18\$edition")
    }
    foreach ($vsRoot in ($vsRoots | Select-Object -Unique)) {
        if ([string]::IsNullOrWhiteSpace($vsRoot)) { continue }
        $toolsRoot = Join-Path $vsRoot 'VC\Tools\MSVC'
        if (-not (Test-Path $toolsRoot -PathType Container)) { continue }
        foreach ($versionDir in (Get-ChildItem $toolsRoot -Directory | Sort-Object Name -Descending)) {
            foreach ($hostDir in @('Hostx64\x64', 'Hostarm64\arm64', 'Hostx64\x86')) {
                $candidate = Join-Path $versionDir.FullName "bin\$hostDir\link.exe"
                if (Test-Path $candidate -PathType Leaf) { $candidates += $candidate }
            }
        }
    }
    if ($candidates.Count -gt 0) { return $candidates[0] }
    throw "MSVC link.exe was not found. Install the Visual Studio Build Tools with the Desktop development with C++ workload, or pass -LinkPath."
}

function Resolve-SdkLibRoot {
    param([string]$Requested)
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        if (Test-Path $Requested -PathType Container) { return (Resolve-Path $Requested).Path }
        throw "Windows SDK library folder was not found at '$Requested'."
    }
    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Lib'
    if (Test-Path $kitsRoot -PathType Container) {
        foreach ($versionDir in (Get-ChildItem $kitsRoot -Directory | Sort-Object Name -Descending)) {
            $um = Join-Path $versionDir.FullName 'um'
            if ((Test-Path (Join-Path $um 'x64\kernel32.lib')) -or (Test-Path (Join-Path $um 'arm64\kernel32.lib'))) {
                return $um
            }
        }
    }
    throw "The Windows 10/11 SDK UM import libraries were not found. Install the Windows SDK or pass -WindowsSdkLibRoot."
}

$zig = Resolve-Zig -Requested $ZigPath
$link = Resolve-MsvcLink -Requested $LinkPath
$sdkUm = Resolve-SdkLibRoot -Requested $WindowsSdkLibRoot

if (-not (Test-Path $source -PathType Leaf)) { throw "Missing source file: $source" }
if (-not (Test-Path $defFile -PathType Leaf)) { throw "Missing definition file: $defFile" }

Write-Host "Using Zig: $zig"
Write-Host "Using link.exe: $link"
Write-Host "Using Windows SDK import libraries: $sdkUm"

$targets = @{
    'win-x64' = @{ ZigTarget = 'x86_64-windows-gnu'; Machine = 'X64'; Arch = 'x64' }
    'win-arm64' = @{ ZigTarget = 'aarch64-windows-gnu'; Machine = 'ARM64'; Arch = 'arm64' }
}

$importLibraries = @('kernel32.lib', 'shell32.lib', 'user32.lib', 'ole32.lib', 'advapi32.lib')

foreach ($runtime in $Runtimes) {
    if (-not $targets.ContainsKey($runtime)) {
        throw "Unsupported runtime '$runtime'. Expected win-x64 or win-arm64."
    }
    $target = $targets[$runtime]
    $zigTarget = [string]$target.ZigTarget
    $machine = [string]$target.Machine
    $arch = [string]$target.Arch
    $archLibDir = Join-Path $sdkUm $arch
    foreach ($library in $importLibraries) {
        if (-not (Test-Path (Join-Path $archLibDir $library) -PathType Leaf)) {
            throw "Missing SDK import library: $(Join-Path $archLibDir $library)"
        }
    }

    $ridOut = Join-Path $OutputDirectory $runtime
    $objDir = Join-Path $OutputDirectory "obj\$runtime"
    New-Item -ItemType Directory -Force -Path $ridOut, $objDir | Out-Null
    $obj = Join-Path $objDir 'shell_extension.obj'
    $dll = Join-Path $ridOut 'NullZip.Shell.dll'
    $implib = Join-Path $objDir 'NullZip.Shell.lib'

    Write-Host "Compiling NullZip.Shell for $runtime..."
    $compileArgs = @(
        'c++',
        '-target', $zigTarget,
        '-c',
        '-O2',
        '-fno-exceptions',
        '-fno-rtti',
        '-ffreestanding',
        '-fno-stack-protector',
        '-fno-unwind-tables',
        '-fno-asynchronous-unwind-tables',
        '-o', $obj,
        $source
    )
    if ($arch -eq 'x64') {
        # Frames are kept below one page, so no helper stack-probe symbol is needed.
        $compileArgs += '-mno-stack-arg-probe'
    }
    & $zig @compileArgs
    if ($LASTEXITCODE -ne 0) { throw "Zig compilation failed for $runtime." }

    Write-Host "Linking NullZip.Shell for $runtime..."
    $linkArgs = @(
        '/NOLOGO',
        '/DLL',
        "/MACHINE:$machine",
        '/NODEFAULTLIB',
        "/DEF:$defFile",
        '/ENTRY:DllMain',
        "/OUT:$dll",
        "/IMPLIB:$implib",
        '/DYNAMICBASE',
        '/NXCOMPAT',
        '/OPT:REF',
        '/OPT:ICF',
        $obj
    )
    foreach ($library in $importLibraries) {
        $linkArgs += (Join-Path $archLibDir $library)
    }
    & $link @linkArgs
    if ($LASTEXITCODE -ne 0) { throw "MSVC link failed for $runtime." }

    $sizeKb = [math]::Round((Get-Item $dll).Length / 1KB, 1)
    Write-Host "Built $dll ($sizeKb KB)"
}
