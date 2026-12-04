<#
.SYNOPSIS
    Synthesizes the original Sakana Launcher interface sounds as PCM WAV files.
.DESCRIPTION
    The script renders each cue from sine waves and amplitude envelopes.
.EXAMPLE
    .\scripts\generate-interaction-sounds.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\src\Sakana.App\Assets\Sounds')
)

$ErrorActionPreference = 'Stop'
$sampleRate = 24000
$twoPi = 2.0 * [Math]::PI

function Add-NavigationPluck {
    param(
        [double[]]$Samples,
        [double]$FrequencyHz,
        [int]$OffsetMs,
        [double]$Gain
    )

    $offset = [int]($sampleRate * $OffsetMs / 1000)
    for ($i = $offset; $i -lt $Samples.Length; $i++) {
        $time = ($i - $offset) / $sampleRate
        $phase = $twoPi * $FrequencyHz * $time
        $attack = 1.0 - [Math]::Exp(-$time / 0.0026)
        $body = [Math]::Sin($phase) * [Math]::Exp(-$time / 0.016)
        $upper = 0.32 * [Math]::Sin(2.0 * $phase) * [Math]::Exp(-$time / 0.008)
        $contact = 0.15 * [Math]::Sin(3.06 * $phase) * [Math]::Exp(-$time / 0.004)
        $Samples[$i] += $Gain * $attack * $attack * ($body + $upper + $contact)
    }
}

function New-NavigationCue {
    param([double]$FirstHz, [double]$SecondHz)

    $samples = [double[]]::new([int]($sampleRate * 0.104))
    Add-NavigationPluck -Samples $samples -FrequencyHz $FirstHz -OffsetMs 0 -Gain 0.72
    Add-NavigationPluck -Samples $samples -FrequencyHz $SecondHz -OffsetMs 33 -Gain 1.0
    return ,$samples
}

function New-FolderCue {
    # Short, inharmonic resonances give the folder action a soft, percussive tap.
    $samples = [double[]]::new([int]($sampleRate * 0.076))
    for ($i = 0; $i -lt $samples.Length; $i++) {
        $time = $i / $sampleRate
        $phase = $twoPi * $time
        $body = [Math]::Sin(356.0 * $phase) * [Math]::Exp(-$time / 0.010)
        $contact = 0.42 * [Math]::Sin(738.0 * $phase) * [Math]::Exp(-$time / 0.0055)
        $edge = 0.12 * [Math]::Sin(1511.0 * $phase) * [Math]::Exp(-$time / 0.0035)
        $samples[$i] = $body + $contact + $edge
    }
    return ,$samples
}

function Write-CueWav {
    param([string]$Path, [double[]]$Samples)

    # Fade to and from silence to avoid clicks at the file boundaries.
    $peak = 0.0
    for ($i = 0; $i -lt $Samples.Length; $i++) {
        $attack = [Math]::Min(1.0, $i / ($sampleRate * 0.003))
        $release = [Math]::Min(1.0, ($Samples.Length - 1 - $i) / ($sampleRate * 0.020))
        $fadeIn = $attack * $attack * (3.0 - 2.0 * $attack)
        $fadeOut = $release * $release * (3.0 - 2.0 * $release)
        $Samples[$i] *= $fadeIn * $fadeOut
        $peak = [Math]::Max($peak, [Math]::Abs($Samples[$i]))
    }
    $scale = (0.13 * [int16]::MaxValue) / $peak

    $dataSize = 2 * $Samples.Length
    $ascii = [Text.Encoding]::ASCII
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($Path))
    try {
        $writer.Write($ascii.GetBytes('RIFF'))
        $writer.Write([int](36 + $dataSize))
        $writer.Write($ascii.GetBytes('WAVE'))
        $writer.Write($ascii.GetBytes('fmt '))
        $writer.Write([int]16)             # PCM format chunk size
        $writer.Write([int16]1)           # PCM format
        $writer.Write([int16]1)           # Mono
        $writer.Write([int]$sampleRate)
        $writer.Write([int](2 * $sampleRate))
        $writer.Write([int16]2)           # Block align
        $writer.Write([int16]16)          # Bits per sample
        $writer.Write($ascii.GetBytes('data'))
        $writer.Write([int]$dataSize)
        foreach ($sample in $Samples) {
            $writer.Write([int16][Math]::Round($sample * $scale))
        }
    } finally {
        $writer.Dispose()
    }
}

$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($outputPath)
Write-CueWav -Path (Join-Path $outputPath 'forward.wav') -Samples (New-NavigationCue -FirstHz 392.00 -SecondHz 493.88)
Write-CueWav -Path (Join-Path $outputPath 'back.wav') -Samples (New-NavigationCue -FirstHz 493.88 -SecondHz 392.00)
Write-CueWav -Path (Join-Path $outputPath 'folder.wav') -Samples (New-FolderCue)
