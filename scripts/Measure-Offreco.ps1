<#
.SYNOPSIS
    オフレコ 測定スクリプト — 自分のPCの実力を測る。

.DESCRIPTION
    次の4つを測り、人が読める要約（Markdown）と機械可読な JSON の両方を出力する。

      1. 環境情報      CPU / 物理コア数 / メモリ / OS とプロセスのアーキテクチャ / GPU /
                       空きディスク容量 / OS ビルド / Ollama のバージョンと稼働状況
      2. LLM段         Ollama（127.0.0.1:11434）に think=false で推論し、読み込みと生成の tok/s を算出
      3. 文字起こし段  音声長 / 処理時間 / 実時間比 / ピークメモリ。whisper.cpp と faster-whisper の双方に対応
      4. 線形性        60秒と600秒を測り、実時間比が一致するかを確認する

    結果は docs/01_目的とゴール定義書.md 付録B と項目名を揃えて出力する。並べて比較すること。

    測定用の音声が無い場合は、Windows の音声合成で任意長の 16kHz・モノラル・16bit wav を生成できる。
    ただし **合成音声で測れるのは速度だけである。精度の評価には実際の会議の録音が要る。**

.PARAMETER Audio
    測定に使う音声ファイル（複数指定可）。省略時は -GenerateAudio / -Linearity で合成音声を作る。

.PARAMETER AudioSeconds
    音声長を秒で明示指定する（-Audio と同じ順で並べる）。wav 以外で長さを取得できない場合に使う。

.PARAMETER GenerateAudio
    測定用の音声を音声合成で生成する。

.PARAMETER GenerateSeconds
    生成する音声の長さ（秒）。既定は 60。

.PARAMETER Linearity
    処理時間が音声長に対して線形かを確認する。音声の指定が無ければ 60 秒と 600 秒を生成して測る。

.PARAMETER Threads
    文字起こしのスレッド数。既定は物理コア数。
    **エンジン側の既定は 4 であり、コア数が多くても 4 しか使わない。** 本スクリプトは常に明示指定する。

.EXAMPLE
    .\Measure-Offreco.ps1 -EnvironmentOnly

.EXAMPLE
    .\Measure-Offreco.ps1 -GenerateAudio -WhisperCliPath ..\engines\whisper.cpp\whisper-cli.exe -WhisperModel ..\models\ggml-small.bin

.EXAMPLE
    .\Measure-Offreco.ps1 -Audio C:\rec\kaigi.wav -Linearity

.NOTES
    Windows PowerShell 5.1 で実行すること。管理者権限は不要。PATH・レジストリ・Program Files を変更しない。
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    [string[]]$Audio,
    [double[]]$AudioSeconds,
    [switch]$GenerateAudio,
    [double[]]$GenerateSeconds = @(60),
    [switch]$Linearity,
    [string]$VoiceName,
    [int]$SpeechRate = 0,

    [int]$Threads = 0,
    [int]$Warmup = 1,
    [int]$Repeat = 2,

    [string]$WhisperCliPath,
    [string[]]$WhisperModel,
    [string[]]$WhisperArgTemplate,
    [string]$FasterWhisperPath,
    [string[]]$FasterWhisperModel,
    [string[]]$FasterWhisperArgTemplate,

    [string]$OllamaHost,
    [string[]]$LlmModel,
    [int]$PromptChars = 4000,
    [int]$NumPredict = 256,

    [switch]$SkipLlm,
    [switch]$SkipTranscribe,
    [switch]$EnvironmentOnly,

    [string]$OutDir,
    [int]$TimeoutSec = 3600
)

$ErrorActionPreference = 'Stop'

# --- 共通関数の読み込み（PATH に依存しない相対参照） -----------------------
Get-ChildItem -Path (Join-Path $PSScriptRoot 'lib') -Filter '*.ps1' | Sort-Object Name | ForEach-Object { . $_.FullName }

if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot 'results' }
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
$repoRoot = Get-OffrecoRepoRoot

Write-Host ''
Write-Host 'オフレコ 測定スクリプト' -ForegroundColor Green
Write-Host '  測るだけのスクリプトである。性能の期待値は持たない。結果は測定した1台についてのみ妥当である。'
Write-Host ('  出力先: {0}' -f $OutDir)

# ===========================================================================
# 1. 環境情報
# ===========================================================================
$ollamaBase = Get-OffrecoOllamaBaseUrl -OllamaHost $OllamaHost
$environment = Get-OffrecoEnvironment -OllamaHost $OllamaHost -DiskCheckPath $repoRoot
$ollamaStatus = $environment.ollama
Write-OffrecoEnvironmentReport -Environment $environment

if ($Threads -le 0) { $Threads = [int]$environment.cpu.physical_cores }
if ($Threads -le 0) { $Threads = 4 }

$llmResults = @()
$transcribeResults = @()

# ===========================================================================
# 2. LLM段
# ===========================================================================
if (-not $EnvironmentOnly -and -not $SkipLlm) {
    Write-OffrecoHeading 'LLM段の測定'
    if (-not $ollamaStatus.reachable) {
        Write-OffrecoWarn ('Ollama に疎通できないため LLM段を測定しない（{0}）。他の測定は継続する' -f $ollamaBase)
    } else {
        $targets = @($LlmModel)
        if ($targets.Count -eq 0 -or -not $targets[0]) {
            if (@($ollamaStatus.models).Count -gt 0) {
                $targets = @($ollamaStatus.models[0].name)
                Write-Host ('  -LlmModel の指定が無いため、一覧の先頭を使う: {0}' -f $targets[0])
            } else {
                $targets = @()
                Write-OffrecoWarn 'Ollama にモデルが1つも無いため LLM段を測定しない（docs/02 9.1 の順序3）'
            }
        }
        foreach ($m in $targets) {
            $llmResults += (Measure-OffrecoLlm -BaseUrl $ollamaBase -Model $m -PromptChars $PromptChars -NumPredict $NumPredict -Warmup $Warmup -Repeat $Repeat)
        }
    }
    Write-OffrecoLlmReport -LlmResults $llmResults -OllamaStatus $ollamaStatus
}

# ===========================================================================
# 3. 測定用音声の用意
# ===========================================================================
$audioItems = New-Object System.Collections.ArrayList

if (-not $EnvironmentOnly -and -not $SkipTranscribe) {
    if ($Audio -and $Audio.Count -gt 0) {
        for ($i = 0; $i -lt $Audio.Count; $i++) {
            $p = $Audio[$i]
            if (-not [System.IO.Path]::IsPathRooted($p)) { $p = Join-Path (Get-Location).Path $p }
            if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
                Write-OffrecoWarn ('音声ファイルが見つからない: {0}' -f $p)
                continue
            }
            $sec = 0.0
            if ($AudioSeconds -and $i -lt $AudioSeconds.Count) { $sec = [double]$AudioSeconds[$i] }
            [void]$audioItems.Add([ordered]@{ path = (Resolve-Path -LiteralPath $p).Path; seconds = $sec; synthetic = $false })
        }
    }

    $wanted = @()
    if ($Linearity -and $audioItems.Count -eq 0) { $wanted = @(60, 600) }
    elseif ($GenerateAudio) { $wanted = @($GenerateSeconds) }
    elseif ($Linearity) { $wanted = @() }

    if ($wanted.Count -gt 0) {
        Write-OffrecoHeading '測定用音声の生成（音声合成）'
        Write-OffrecoWarn '合成音声で測れるのは速度だけである。文字起こしの精度を評価するには実際の会議の録音が要る'
        foreach ($sec in $wanted) {
            $dest = Join-Path $OutDir ('testaudio_{0}s_16k_mono.wav' -f [int]$sec)
            try {
                $made = New-OffrecoTestAudio -Path $dest -Seconds ([double]$sec) -VoiceName $VoiceName -Rate $SpeechRate
                Write-OffrecoLine '生成' ('{0}（{1} 秒 / {2}Hz {3}ch {4}bit / 音声 {5}）' -f $made.path, $made.seconds, $made.sample_rate, $made.channels, $made.bits_per_sample, $made.voice)
                [void]$audioItems.Add([ordered]@{ path = $made.path; seconds = [double]$made.seconds; synthetic = $true })
            } catch {
                Write-OffrecoWarn ('音声の生成に失敗した: {0}' -f $_.Exception.Message)
            }
        }
    }

    if ($audioItems.Count -eq 0) {
        Write-OffrecoWarn '測定用の音声が無いため文字起こし段を測定しない。-Audio で指定するか、-GenerateAudio を付けること'
    }
}

# ===========================================================================
# 4. 文字起こし段
# ===========================================================================
if (-not $EnvironmentOnly -and -not $SkipTranscribe -and $audioItems.Count -gt 0) {
    Write-OffrecoHeading '文字起こし段の測定'
    Write-OffrecoLine 'スレッド数' ('{0}（既定は4。物理コア数を明示指定している）' -f $Threads)

    $defaults = Get-OffrecoEngineDefaults
    $engines = New-Object System.Collections.ArrayList

    # --- whisper.cpp ---
    $wexe = $WhisperCliPath
    if ($wexe) {
        if (-not [System.IO.Path]::IsPathRooted($wexe)) { $wexe = Join-Path (Get-Location).Path $wexe }
        if (-not (Test-Path -LiteralPath $wexe -PathType Leaf)) {
            Write-OffrecoWarn ('-WhisperCliPath が見つからない: {0}' -f $wexe)
            $wexe = $null
        }
    } else {
        $wexe = Resolve-OffrecoFirstExisting -Candidates $defaults['whisper.cpp'].exe_candidates -BaseDirectory $repoRoot
    }
    if ($wexe) {
        $wmodels = @($WhisperModel | Where-Object { $_ })
        if ($wmodels.Count -eq 0) {
            $wmodels = @(Get-OffrecoFilesByGlob -Patterns $defaults['whisper.cpp'].model_globs -BaseDirectory $repoRoot)
            if ($wmodels.Count -gt 0) { Write-Host ('  whisper.cpp のモデルを自動検出: {0}' -f (($wmodels | ForEach-Object { Split-Path -Leaf $_ }) -join ', ')) }
        } else {
            $resolved = @()
            foreach ($m in $wmodels) {
                $mp = $m
                if (-not [System.IO.Path]::IsPathRooted($mp)) { $mp = Join-Path (Get-Location).Path $mp }
                if (Test-Path -LiteralPath $mp -PathType Leaf) { $resolved += (Resolve-Path -LiteralPath $mp).Path }
                else { Write-OffrecoWarn ('whisper.cpp のモデルが見つからない: {0}' -f $mp) }
            }
            $wmodels = $resolved
        }
        if ($wmodels.Count -eq 0) {
            Write-OffrecoWarn 'whisper.cpp のモデル（ggml-*.bin）が見つからない。-WhisperModel で指定すること'
        } else {
            [void]$engines.Add([ordered]@{ name = 'whisper.cpp'; exe = $wexe; models = $wmodels; template = $WhisperArgTemplate })
        }
    } else {
        Write-OffrecoWarn ('whisper.cpp の実行ファイルが見つからない（-WhisperCliPath で指定する）。既定の探索先: {0}' -f (($defaults['whisper.cpp'].exe_candidates) -join ' , '))
    }

    # --- faster-whisper ---
    $fexe = $FasterWhisperPath
    if ($fexe) {
        if (-not [System.IO.Path]::IsPathRooted($fexe)) { $fexe = Join-Path (Get-Location).Path $fexe }
        if (-not (Test-Path -LiteralPath $fexe -PathType Leaf)) {
            Write-OffrecoWarn ('-FasterWhisperPath が見つからない: {0}' -f $fexe)
            $fexe = $null
        }
    } else {
        $fexe = Resolve-OffrecoFirstExisting -Candidates $defaults['faster-whisper'].exe_candidates -BaseDirectory $repoRoot
    }
    if ($fexe) {
        $fmodels = @($FasterWhisperModel | Where-Object { $_ })
        if ($fmodels.Count -eq 0 -and $WhisperModel) {
            $fmodels = @($WhisperModel | ForEach-Object { ConvertTo-OffrecoWhisperModelName -ModelFile $_ } | Where-Object { $_ })
            if ($fmodels.Count -gt 0) { Write-Host ('  faster-whisper のモデル名を whisper.cpp のモデルから推定: {0}' -f ($fmodels -join ', ')) }
        }
        if ($fmodels.Count -eq 0) {
            Write-OffrecoWarn 'faster-whisper のモデル名が指定されていないため実行しない（-FasterWhisperModel）。未取得のモデル名を渡すとダウンロードが発生する点に注意すること'
        } else {
            [void]$engines.Add([ordered]@{ name = 'faster-whisper'; exe = $fexe; models = $fmodels; template = $FasterWhisperArgTemplate })
        }
    } else {
        Write-OffrecoWarn ('faster-whisper の実行ファイルが見つからない（-FasterWhisperPath で指定する）。ARM64 Windows での提供状況は T-2 として未確認である')
    }

    if ($engines.Count -eq 0) {
        Write-OffrecoWarn '文字起こしエンジンが1つも見つからないため、文字起こし段を測定しない。環境情報と LLM段の結果のみを出力する'
    }

    foreach ($eng in $engines) {
        foreach ($model in $eng.models) {
            foreach ($item in $audioItems) {
                if ($eng.name -eq 'whisper.cpp') {
                    $wi = Get-OffrecoWavInfo -Path $item.path
                    if (-not $wi.is_wav -or $wi.sample_rate -ne 16000 -or $wi.channels -ne 1) {
                        Write-OffrecoWarn ('whisper.cpp は 16kHz モノラルの wav を前提とする。この音声は条件が異なる可能性がある: {0}' -f $item.path)
                    }
                }
                $r = Measure-OffrecoTranscribe `
                        -EngineName $eng.name `
                        -ExePath $eng.exe `
                        -ModelRef $model `
                        -AudioPath $item.path `
                        -AudioSeconds ([double]$item.seconds) `
                        -Threads $Threads `
                        -ArgTemplate $eng.template `
                        -Warmup $Warmup `
                        -Repeat $Repeat `
                        -OutDir $OutDir `
                        -TimeoutSec $TimeoutSec `
                        -OsArchitecture $environment.architecture.os `
                        -IsSyntheticAudio ([bool]$item.synthetic)
                $transcribeResults += $r
                if (-not $r.available) { Write-OffrecoWarn ('{0} / {1} の測定に失敗した: {2}' -f $r.engine, $r.model, (Format-OffrecoValue $r.error '理由不明')) }
            }
        }
    }

    Write-OffrecoTranscribeReport -Results $transcribeResults
}

# ===========================================================================
# 5. 線形性
# ===========================================================================
$linearity = @(Get-OffrecoLinearityAnalysis -TranscribeResults $transcribeResults)
if ($linearity.Count -gt 0) {
    Write-OffrecoHeading '処理時間の線形性'
    foreach ($l in $linearity) {
        $pts = (($l.points | ForEach-Object { ('{0}秒={1}倍' -f $_.audio_sec, $_.realtime_ratio) }) -join ' / ')
        Write-OffrecoLine ('{0} / {1}' -f $l.engine, $l.model) ('{0}  → 差 {1} %' -f $pts, $l.deviation_percent)
    }
    Write-Host '  実時間比が一致するなら、処理時間は音声長に対して線形である。短い音声から長時間を外挿できる（目安：差 10% 未満）。'
} elseif ($Linearity) {
    Write-OffrecoWarn '長さの異なる測定が2件以上そろわなかったため、線形性を確認できない'
}

# ===========================================================================
# 6. 出力
# ===========================================================================
$triage = Get-OffrecoTriageStatus -Environment $environment -OllamaStatus $ollamaStatus -LlmResults $llmResults -TranscribeResults $transcribeResults

Write-OffrecoHeading '切り分け（docs/02_運用要件定義書.md 9.1）'
foreach ($s in $triage.steps) {
    $mark = '—（本スクリプトの対象外。アプリケーション本体で確認する）'
    if ($s.passed -eq $true)  { $mark = 'OK' }
    if ($s.passed -eq $false) { $mark = ('NG — {0}' -f $s.on_failure) }
    Write-OffrecoLine ('順序{0} {1}' -f $s.order, $s.item) $mark
}
Write-Host '  上から順に見ること。上位が失敗している場合、下位を調べても意味がない。'

$parameters = [ordered]@{
    threads          = $Threads
    warmup           = $Warmup
    repeat           = $Repeat
    prompt_chars     = $PromptChars
    num_predict      = $NumPredict
    audio_inputs     = @($audioItems)
    out_dir          = $OutDir
    command_line     = $MyInvocation.Line
}

$result = New-OffrecoResult -Environment $environment -OllamaStatus $ollamaStatus -LlmResults $llmResults `
                            -TranscribeResults $transcribeResults -Linearity $linearity -Parameters $parameters -Triage $triage

$saved = Save-OffrecoResult -Result $result -OutDir $OutDir

Write-OffrecoHeading '出力'
Write-OffrecoLine '要約（Markdown）' $saved.markdown
Write-OffrecoLine '機械可読（JSON）' $saved.json
Write-Host ''
Write-Host '  この結果を docs/01_目的とゴール定義書.md 付録B の検証済み構成と並べて比較すること。' -ForegroundColor Green
Write-Host '  本結果はこの1台・この構成での実測値である。他機種では変わる。'
Write-Host ''
