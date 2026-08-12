param(
    [Parameter(Mandatory = $true)]
    [string]$SoundFontPath
)

$ErrorActionPreference = 'Stop'
$ExampleRoot = $PSScriptRoot
$SoundFontDirectory = Join-Path $ExampleRoot 'Assets\SoundFonts'
$AudioDirectory = Join-Path $ExampleRoot 'Assets\Audio'
New-Item -ItemType Directory -Path $SoundFontDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $AudioDirectory -Force | Out-Null
Copy-Item -LiteralPath (Resolve-Path -LiteralPath $SoundFontPath) -Destination (Join-Path $SoundFontDirectory 'Preview.sf2') -Force

$OutputPath = Join-Path $AudioDirectory 'Transition.wav'
$SampleRate = 48000
$FrameCount = 14400
$Stream = [System.IO.File]::Open($OutputPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
$Writer = [System.IO.BinaryWriter]::new($Stream)
try {
    $DataSize = $FrameCount * 2 * 4
    $Writer.Write([System.Text.Encoding]::ASCII.GetBytes('RIFF'))
    $Writer.Write(36 + $DataSize)
    $Writer.Write([System.Text.Encoding]::ASCII.GetBytes('WAVE'))
    $Writer.Write([System.Text.Encoding]::ASCII.GetBytes('fmt '))
    $Writer.Write(16)
    $Writer.Write([uint16]3)
    $Writer.Write([uint16]2)
    $Writer.Write($SampleRate)
    $Writer.Write($SampleRate * 8)
    $Writer.Write([uint16]8)
    $Writer.Write([uint16]32)
    $Writer.Write([System.Text.Encoding]::ASCII.GetBytes('data'))
    $Writer.Write($DataSize)
    for ($Index = 0; $Index -lt $FrameCount; $Index++) {
        $Time = $Index / [double]$SampleRate
        $Envelope = [Math]::Exp(-$Time * 13)
        $Sweep = 180 + (1500 * (1 - ($Index / [double]$FrameCount)))
        $Left = [single]([Math]::Sin(2 * [Math]::PI * $Sweep * $Time) * $Envelope * 0.45)
        $Right = [single]([Math]::Sin(2 * [Math]::PI * ($Sweep * 1.015) * $Time) * $Envelope * 0.45)
        $Writer.Write($Left)
        $Writer.Write($Right)
    }
}
finally {
    $Writer.Dispose()
    $Stream.Dispose()
}

Write-Output "[MusicMcp:Fixture] Copied Preview.sf2 and generated Transition.wav."
