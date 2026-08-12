param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath,
    [ValidateSet('Stable', 'Hang', 'Crash', 'Nan')]
    [string]$Behavior = 'Stable'
)

$ErrorActionPreference = 'Stop'
$VsWhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $VsWhere)) {
    throw 'Visual Studio Installer vswhere.exe was not found.'
}

$Installation = & $VsWhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ([string]::IsNullOrWhiteSpace($Installation)) {
    throw 'The Visual C++ x64 build tools are not installed.'
}

$DeveloperShell = Join-Path $Installation 'Common7\Tools\VsDevCmd.bat'
$SourcePath = Join-Path $PSScriptRoot 'ClapProbe.c'
$ResolvedOutput = [System.IO.Path]::GetFullPath($OutputPath)
$OutputDirectory = Split-Path -Parent $ResolvedOutput
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$ObjectPath = Join-Path $OutputDirectory 'ClapProbe.obj'
$ImportLibraryPath = Join-Path $OutputDirectory 'ClapProbe.lib'
$Define = switch ($Behavior) {
    'Hang' { '/DMUSICMCP_FIXTURE_HANG' }
    'Crash' { '/DMUSICMCP_FIXTURE_CRASH' }
    'Nan' { '/DMUSICMCP_FIXTURE_NAN' }
    default { '' }
}
$Command = '"{0}" -arch=x64 -host_arch=x64 >nul && cl.exe /nologo /LD /O2 /W4 /WX {5} /Fo"{3}" "{1}" /link /OUT:"{2}" /IMPLIB:"{4}"' -f $DeveloperShell, $SourcePath, $ResolvedOutput, $ObjectPath, $ImportLibraryPath, $Define
& $env:ComSpec /d /s /c $Command
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $ResolvedOutput)) {
    throw "CLAP fixture compilation failed with exit code $LASTEXITCODE."
}
