param(
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputDirectory = "",
    [string]$WorkDirectory = ""
)

$ErrorActionPreference = "Stop"
if ($RuntimeIdentifier -notlike "win-*") {
    throw "Build Windows NativeAOT libraries on Windows; use build.sh on Linux."
}

$buildRoot = Join-Path (Split-Path $PSScriptRoot -Parent) "MNX_Builds"
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $buildRoot "ext.format.ms-is_cab/$RuntimeIdentifier"
}
if (-not $WorkDirectory) {
    $WorkDirectory = Join-Path $buildRoot ".build/ext.format.ms-is_cab/$RuntimeIdentifier"
}
New-Item -ItemType Directory -Force -Path $OutputDirectory, $WorkDirectory | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path
$WorkDirectory = (Resolve-Path $WorkDirectory).Path

$native = Join-Path $WorkDirectory "codec"
cmake -S (Join-Path $PSScriptRoot Native) -B $native -A x64
if ($LASTEXITCODE -ne 0) { throw "CMake configure failed." }
cmake --build $native --config Release
if ($LASTEXITCODE -ne 0) { throw "Cabinet decoder build failed." }
$library = Join-Path $native "Release/mnxcabcodec.lib"
# Keep compiler intermediates and debugging files outside the plugin output.
dotnet publish (Join-Path $PSScriptRoot "ext.format.ms-is_cab.csproj") `
    -c Release -r $RuntimeIdentifier `
    "-p:CabCodecLibrary=$library" --artifacts-path (Join-Path $WorkDirectory "artifacts") `
    -o (Join-Path $WorkDirectory "publish")
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}
Copy-Item (Join-Path $WorkDirectory "publish/ext.format.ms-is_cab.mnxp") `
    (Join-Path $OutputDirectory "ext.format.ms-is_cab.mnxp") -Force
Write-Host "Plugin: $(Join-Path $OutputDirectory 'ext.format.ms-is_cab.mnxp')"
