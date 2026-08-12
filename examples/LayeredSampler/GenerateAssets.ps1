$ErrorActionPreference = 'Stop'
$AudioDirectory = Join-Path $PSScriptRoot 'Assets\Audio'
New-Item -ItemType Directory -Path $AudioDirectory -Force | Out-Null

function Write-Sample {
    param(
        [string]$Name,
        [double]$Frequency,
        [double]$Amplitude,
        [int]$FrameCount,
        [double]$Decay = 0
    )

    $SampleRate = 48000
    $OutputPath = Join-Path $AudioDirectory $Name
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
            $Envelope = if ($Decay -gt 0) { [Math]::Exp(-$Time * $Decay) } else { 1 }
            $Fundamental = [Math]::Sin(2 * [Math]::PI * $Frequency * $Time)
            $Harmonic = [Math]::Sin(2 * [Math]::PI * ($Frequency * 2) * $Time) * 0.22
            $Value = [single](($Fundamental + $Harmonic) * $Amplitude * $Envelope)
            $Writer.Write($Value)
            $Writer.Write($Value)
        }
    }
    finally {
        $Writer.Dispose()
        $Stream.Dispose()
    }
}

Write-Sample 'Keys.SoftA.wav' 264 0.18 24000
Write-Sample 'Keys.SoftB.wav' 264 0.20 24000
Write-Sample 'Keys.Hard.wav' 264 0.34 24000
Write-Sample 'Keys.Staccato.wav' 528 0.30 6000 18
Write-Sample 'Hat.Open.wav' 7200 0.18 12000 16
Write-Sample 'Hat.Closed.wav' 9200 0.22 3600 45

Write-Output '[MusicMcp:Fixture] Generated six deterministic layered-sampler WAV assets.'
