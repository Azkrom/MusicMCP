param(
    [Parameter(Mandatory = $true)]
    [string] $Vst3Sdk,
    [string] $Configuration = "Release",
    [switch] $AllowUnverifiedSdk
)

$ErrorActionPreference = "Stop"
$RepositoryRoot = Split-Path -Parent $PSScriptRoot
$SdkPath = (Resolve-Path -LiteralPath $Vst3Sdk).Path
$RevisionFile = Join-Path $RepositoryRoot "third_party\vst3-sdk\REVISION.txt"
$RevisionMatch = [regex]::Match((Get-Content -LiteralPath $RevisionFile -Raw), "Tested revision:\s*([0-9a-fA-F]{40})")
if (-not $RevisionMatch.Success) { throw "The pinned VST3 SDK revision metadata is invalid." }
$ExpectedRevision = $RevisionMatch.Groups[1].Value.ToLowerInvariant()
$ActualRevision = (& git -c "safe.directory=$($SdkPath.Replace('\', '/'))" -C $SdkPath rev-parse HEAD 2>$null)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($ActualRevision))
{
    if (-not $AllowUnverifiedSdk) { throw "Vst3Sdk must be a Git checkout at revision $ExpectedRevision. Use -AllowUnverifiedSdk only for deliberate development experiments." }
    Write-Warning "The VST3 SDK revision could not be verified. This build is not release-certifiable."
}
elseif ($ActualRevision.Trim().ToLowerInvariant() -ne $ExpectedRevision)
{
    if (-not $AllowUnverifiedSdk) { throw "VST3 SDK revision $($ActualRevision.Trim()) does not match pinned revision $ExpectedRevision." }
    Write-Warning "Building an unverified VST3 SDK revision $($ActualRevision.Trim()); expected $ExpectedRevision."
}
$Source = Join-Path $RepositoryRoot "native\MusicMcp.Vst3Bridge"
$Build = Join-Path $RepositoryRoot ".build_output\Vst3Bridge"
$VisualStudioCMake = "C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
$CMake = if (Get-Command cmake -ErrorAction SilentlyContinue) { "cmake" } elseif (Test-Path $VisualStudioCMake) { $VisualStudioCMake } else { throw "CMake was not found." }

& $CMake -S $Source -B $Build -A x64 "-DMUSICMCP_VST3_SDK=$SdkPath"
if ($LASTEXITCODE -ne 0) { throw "VST3 bridge configure failed." }
& $CMake --build $Build --config $Configuration --target MusicMcp.Vst3Bridge
if ($LASTEXITCODE -ne 0) { throw "VST3 bridge build failed." }

$Output = Join-Path $Build "$Configuration\MusicMcp.Vst3Bridge.dll"
if (-not (Test-Path $Output)) { throw "VST3 bridge output was not produced." }
Write-Output $Output
