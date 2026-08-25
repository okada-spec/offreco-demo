<#
.SYNOPSIS
    測定用の音声を Windows の音声合成で生成する（16kHz・モノラル・16bit の wav）。

.DESCRIPTION
    実会議の録音が無くても T-1（文字起こし速度）を測れるようにするための道具である。
    追加の依存を持たない（System.Speech は .NET Framework に同梱される）。

    **合成音声で測れるのは速度だけである。**
    文字起こしの精度を評価するには、実際の会議の録音が要る。

.PARAMETER Seconds
    生成する長さ（秒）。複数指定できる。既定は 60。

.PARAMETER Path
    出力先。省略時は scripts\results\testaudio_<秒>s_16k_mono.wav。
    -Seconds を複数指定した場合は無視される。

.PARAMETER VoiceName
    使用する音声。省略時は日本語（ja-JP）の音声を自動選択する。
    検証機では Microsoft Haruka Desktop が使えた。

.PARAMETER ListVoices
    利用可能な音声の一覧を表示して終了する。

.EXAMPLE
    .\New-TestAudio.ps1 -ListVoices

.EXAMPLE
    .\New-TestAudio.ps1 -Seconds 60,600

.NOTES
    Windows PowerShell 5.1 で実行すること。管理者権限は不要。
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    [double[]]$Seconds = @(60),
    [string]$Path,
    [string]$VoiceName,
    [int]$Rate = 0,
    [int]$SampleRate = 16000,
    [switch]$ListVoices
)

$ErrorActionPreference = 'Stop'
Get-ChildItem -Path (Join-Path $PSScriptRoot 'lib') -Filter '*.ps1' | Sort-Object Name | ForEach-Object { . $_.FullName }

if ($ListVoices) {
    Write-OffrecoHeading '利用可能な音声'
    foreach ($v in (Get-OffrecoInstalledVoices)) {
        Write-Host ('  {0,-40} {1}  {2}' -f $v.name, $v.culture, $v.gender)
    }
    Write-Host ''
    Write-Host '  日本語（ja-JP）の音声が無い場合は、設定 > 時刻と言語 > 音声認識 から追加すること。'
    return
}

$outDir = Join-Path $PSScriptRoot 'results'
if (-not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

Write-OffrecoHeading '測定用音声の生成'
Write-OffrecoWarn '合成音声で測れるのは速度だけである。文字起こしの精度を評価するには実際の会議の録音が要る'

foreach ($sec in $Seconds) {
    $dest = $Path
    if (-not $dest -or $Seconds.Count -gt 1) {
        $dest = Join-Path $outDir ('testaudio_{0}s_16k_mono.wav' -f [int]$sec)
    }
    if (-not [System.IO.Path]::IsPathRooted($dest)) { $dest = Join-Path (Get-Location).Path $dest }

    $made = New-OffrecoTestAudio -Path $dest -Seconds ([double]$sec) -VoiceName $VoiceName -Rate $Rate -SampleRate $SampleRate
    Write-OffrecoLine '出力' $made.path
    Write-OffrecoLine '長さ' ('{0} 秒' -f $made.seconds)
    Write-OffrecoLine '書式' ('{0} Hz / {1} ch / {2} bit' -f $made.sample_rate, $made.channels, $made.bits_per_sample)
    Write-OffrecoLine '音声' $made.voice
    Write-Host ''
}
