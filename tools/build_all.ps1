# Windows wrapper: delegates to build_all.sh via bash (Git Bash / WSL),
# or publishes the four desktop RIDs directly with the dotnet SDK.
# Usage: pwsh tools/build_all.ps1 [-SkipAndroid]
param([switch]$SkipAndroid)
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')

if (Get-Command bash -ErrorAction SilentlyContinue) {
    $args = @('tools/build_all.sh')
    if ($SkipAndroid) { $args += '--skip-android' }
    & bash @args
    exit $LASTEXITCODE
}

foreach ($rid in 'linux-x64','linux-arm64','win-x64','win-arm64') {
    Write-Host "== publish $rid"
    dotnet publish src/NeolithSharp.Host -c Release -r $rid `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none `
        -o "dist/$rid" -v q --nologo
}
Write-Host 'Desktop binaries in dist/<rid>/; add the mudlib/ folder beside the binary to run.'
