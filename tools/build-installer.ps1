[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string[]]$Runtimes = @('win-x64', 'win-arm64')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$payloadDir = Join-Path $artifacts 'payload'
$publishRoot = Join-Path $artifacts 'publish'
$setupRoot = Join-Path $artifacts 'setup'
$distDir = Join-Path $artifacts 'dist'

foreach ($dir in @($payloadDir, $publishRoot, $setupRoot, $distDir)) {
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$appProject = Join-Path $root 'src\NullZip.App\NullZip.App.csproj'
$setupProject = Join-Path $root 'src\NullZip.Setup\NullZip.Setup.csproj'
$sfxProject = Join-Path $root 'src\NullZip.Sfx\NullZip.Sfx.csproj'
$cliProject = Join-Path $root 'src\NullZip.Cli\NullZip.Cli.csproj'
$sfxRoot = Join-Path $artifacts 'sfx'
$cliRoot = Join-Path $artifacts 'cli'
$shellRoot = Join-Path $artifacts 'shell'

Write-Host "Building native Explorer context-menu handler..."
$shellScript = Join-Path $PSScriptRoot 'build-shell.ps1'
if (-not (Test-Path $shellScript -PathType Leaf)) {
    throw "Missing shell-extension build script: $shellScript"
}
& $shellScript -Configuration $Configuration -Runtimes $Runtimes -OutputDirectory $shellRoot
if (-not $?) { throw "Building NullZip.Shell.dll failed." }

foreach ($rid in $Runtimes) {
    $pubDir = Join-Path $publishRoot $rid
    $setupOut = Join-Path $setupRoot $rid
    $sfxOut = Join-Path $sfxRoot $rid
    $cliOut = Join-Path $cliRoot $rid
    $zip = Join-Path $payloadDir "$rid.zip"
    $setupExe = Join-Path $distDir "NullZipSetup-$rid.exe"

    if (Test-Path $pubDir) { Remove-Item -Recurse -Force $pubDir }
    if (Test-Path $setupOut) { Remove-Item -Recurse -Force $setupOut }
    if (Test-Path $sfxOut) { Remove-Item -Recurse -Force $sfxOut }
    if (Test-Path $cliOut) { Remove-Item -Recurse -Force $cliOut }
    if (Test-Path $zip) { Remove-Item -Force $zip }

    Write-Host "Publishing NullZip for $rid..."
    dotnet publish $appProject -c $Configuration -r $rid --self-contained true -o $pubDir -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for NullZip.App ($rid)." }

    Write-Host "Publishing SFX stub for $rid..."
    dotnet publish $sfxProject -c $Configuration -r $rid --self-contained true -o $sfxOut -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for NullZip.Sfx ($rid)." }
    $sfxStub = Join-Path $sfxOut 'NullZipSfx.exe'
    if (-not (Test-Path $sfxStub)) {
        throw "NullZipSfx.exe was not produced for $rid."
    }
    Copy-Item $sfxStub (Join-Path $pubDir 'NullZipSfx.exe') -Force

    Write-Host "Publishing CLI for $rid..."
    dotnet publish $cliProject -c $Configuration -r $rid --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -o $cliOut -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for NullZip.Cli ($rid)." }
    $cliExe = Join-Path $cliOut 'NullZip.Cli.exe'
    if (-not (Test-Path $cliExe)) {
        throw "NullZip.Cli.exe was not produced for $rid."
    }
    Copy-Item $cliExe (Join-Path $pubDir 'NullZip.Cli.exe') -Force

    $shellDll = Join-Path (Join-Path $shellRoot $rid) 'NullZip.Shell.dll'
    if (-not (Test-Path $shellDll -PathType Leaf)) {
        throw "NullZip.Shell.dll was not produced for $rid."
    }
    Copy-Item $shellDll (Join-Path $pubDir 'NullZip.Shell.dll') -Force

    if (-not (Test-Path (Join-Path $pubDir 'NullZip.exe'))) {
        throw "NullZip.exe is missing from the publish output for $rid."
    }
    if (-not (Test-Path (Join-Path $pubDir 'worker\NullZip.Worker.exe'))) {
        throw "NullZip.Worker.exe is missing from the publish output for $rid."
    }
    $nativeDllSource = Join-Path $root "src\NullZip.Core\Native\$rid\NullZip.Lzma.dll"
    if (-not (Test-Path $nativeDllSource -PathType Leaf)) {
        throw "Native LZMA library is missing for ${rid}: $nativeDllSource"
    }
    $nativeDllHash = (Get-FileHash $nativeDllSource -Algorithm SHA256).Hash
    foreach ($nativeRelative in @('NullZip.Lzma.dll', 'worker\NullZip.Lzma.dll')) {
        $nativePublished = Join-Path $pubDir $nativeRelative
        if (-not (Test-Path $nativePublished -PathType Leaf)) {
            throw "$nativeRelative is missing from the publish output for $rid."
        }
        $publishedHash = (Get-FileHash $nativePublished -Algorithm SHA256).Hash
        if ($publishedHash -ne $nativeDllHash) {
            throw "$nativeRelative in the publish output for $rid does not match the bundled library."
        }
    }
    if (-not (Test-Path (Join-Path $pubDir 'NullZipSfx.exe'))) {
        throw "NullZipSfx.exe is missing from the publish output for $rid."
    }
    if (-not (Test-Path (Join-Path $pubDir 'NullZip.Cli.exe'))) {
        throw "NullZip.Cli.exe is missing from the publish output for $rid."
    }
    if (-not (Test-Path (Join-Path $pubDir 'NullZip.Shell.dll'))) {
        throw "NullZip.Shell.dll is missing from the publish output for $rid."
    }

    Write-Host "Packing application payload for $rid..."
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $pubDir, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    Write-Host "Publishing setup executable for $rid..."
    dotnet publish $setupProject -c $Configuration -r $rid --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:PayloadZip=$zip `
        -o $setupOut -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for NullZip.Setup ($rid)." }

    $producedSetup = Join-Path $setupOut 'NullZipSetup.exe'
    if (-not (Test-Path $producedSetup)) {
        throw "NullZipSetup.exe was not produced for $rid."
    }

    Copy-Item $producedSetup $setupExe -Force
    $sizeMb = [math]::Round((Get-Item $setupExe).Length / 1MB, 1)
    Write-Host "Built $setupExe ($sizeMb MB)"
}
