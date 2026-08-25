<#
    オフレコ 測定スクリプト — 文字起こし段（T-1）の測定

    whisper.cpp と faster-whisper の双方に対応する。一方しか無くても動く。
    エンジンのパスは引数、または既定の相対パスで受ける。PATH は参照しない（CLAUDE.md 4.）。

    測定で判明している注意点（いずれも実測に基づく）
      - スレッド数の既定は4である。8コアあっても4しか使わない。-t <コア数> を明示指定する
      - 初回実行はモデルのディスク読み込みを含むため遅い。ウォームアップを捨てて最速値を採る
      - コンソールへの全文出力は測定を歪める。whisper.cpp では -np を付ける
      - 実行ファイルのアーキテクチャ（x64 / ARM64）で結果が大きく変わる。PE ヘッダを読んで併記する
#>

function Get-OffrecoEngineDefaults {
    <#
        .SYNOPSIS
        エンジンごとの既定（探索する相対パス・引数テンプレート）を返す。
        .NOTES
        引数テンプレートはエンジンのバージョンによって変わりうる。
        合わない場合は -WhisperArgTemplate / -FasterWhisperArgTemplate で差し替えること。
        置換される記号: {exe} {model} {audio} {threads} {outdir} {outbase}
    #>
    return @{
        'whisper.cpp' = [ordered]@{
            exe_candidates = @(
                'engines\whisper.cpp\whisper-cli.exe',
                'engines\whisper.cpp\main.exe',
                'engines\whisper.cpp\build\bin\Release\whisper-cli.exe',
                'engines\whisper.cpp\build\bin\whisper-cli.exe',
                'bin\whisper.cpp\whisper-cli.exe',
                'bin\whisper.cpp\main.exe',
                'tools\whisper.cpp\whisper-cli.exe'
            )
            model_globs = @(
                'models\ggml-*.bin',
                'engines\whisper.cpp\models\ggml-*.bin',
                'bin\whisper.cpp\models\ggml-*.bin'
            )
            arg_template = @('-m', '{model}', '-f', '{audio}', '-t', '{threads}', '-l', 'ja', '-np', '-otxt', '-of', '{outbase}')
            model_kind   = 'file'
        }
        'faster-whisper' = [ordered]@{
            exe_candidates = @(
                'engines\faster-whisper\faster-whisper-xxl.exe',
                'engines\faster-whisper\whisper-faster.exe',
                'engines\faster-whisper\faster-whisper.exe',
                'bin\faster-whisper\faster-whisper-xxl.exe',
                'tools\faster-whisper\faster-whisper-xxl.exe'
            )
            model_globs = @()
            arg_template = @('{audio}', '--model', '{model}', '--language', 'ja', '--threads', '{threads}', '--output_dir', '{outdir}', '--output_format', 'txt')
            model_kind   = 'name'
        }
    }
}

function Expand-OffrecoArgTemplate {
    param(
        [string[]]$Template,
        [hashtable]$Values
    )
    $out = New-Object System.Collections.ArrayList
    foreach ($t in $Template) {
        $s = [string]$t
        foreach ($k in $Values.Keys) {
            $s = $s.Replace(('{' + $k + '}'), [string]$Values[$k])
        }
        [void]$out.Add($s)
    }
    return @($out)
}

function Get-OffrecoModelLabel {
    param([string]$ModelRef)
    if (-not $ModelRef) { return $null }
    if (Test-Path -LiteralPath $ModelRef -PathType Leaf) {
        return [System.IO.Path]::GetFileName($ModelRef)
    }
    return $ModelRef
}

function ConvertTo-OffrecoWhisperModelName {
    <#
        .SYNOPSIS
        ggml-small.bin のようなファイル名から faster-whisper 用のモデル名 small を得る。
    #>
    param([string]$ModelFile)
    if (-not $ModelFile) { return $null }
    $name = [System.IO.Path]::GetFileNameWithoutExtension($ModelFile)
    $name = $name -replace '^ggml-', ''
    $name = $name -replace '-(q\d.*|f16|f32)$', ''
    return $name
}

function Measure-OffrecoTranscribe {
    <#
        .SYNOPSIS
        指定音声に対し文字起こしを実行し、音声長・処理時間・実時間比・ピークメモリを記録する。
        .NOTES
        エンジンが見つからない場合は available=$false を返す。呼び出し側は他の測定を継続すること。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$EngineName,
        [Parameter(Mandatory = $true)][string]$ExePath,
        [Parameter(Mandatory = $true)][string]$ModelRef,
        [Parameter(Mandatory = $true)][string]$AudioPath,
        [double]$AudioSeconds = 0,
        [Parameter(Mandatory = $true)][int]$Threads,
        [string[]]$ArgTemplate,
        [int]$Warmup = 1,
        [int]$Repeat = 2,
        [Parameter(Mandatory = $true)][string]$OutDir,
        [int]$TimeoutSec = 3600,
        [string]$OsArchitecture,
        [bool]$IsSyntheticAudio = $false
    )

    $result = [ordered]@{
        engine              = $EngineName
        exe_path            = $ExePath
        exe_architecture    = $null
        exe_arch_note       = $null
        model               = (Get-OffrecoModelLabel -ModelRef $ModelRef)
        model_ref           = $ModelRef
        threads             = $Threads
        audio_path          = $AudioPath
        audio_is_synthetic  = $IsSyntheticAudio
        audio_sec           = 0.0
        warmup              = $Warmup
        repeat              = $Repeat
        runs                = @()
        elapsed_sec         = $null
        realtime_ratio      = $null
        peak_memory_gb      = $null
        verdict_code        = $null
        verdict             = $null
        transcript_path     = $null
        command             = $null
        available           = $false
        error               = $null
    }

    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        $result.error = ('実行ファイルが見つからない: {0}' -f $ExePath)
        return $result
    }
    if (-not (Test-Path -LiteralPath $AudioPath -PathType Leaf)) {
        $result.error = ('音声ファイルが見つからない: {0}' -f $AudioPath)
        return $result
    }

    $pe = Get-OffrecoPeArchitecture -Path $ExePath
    $result.exe_architecture = $pe.architecture
    $result.exe_arch_note    = Get-OffrecoBinaryArchNote -BinaryArchitecture $pe.architecture -OsArchitecture $OsArchitecture

    $audioFull = (Resolve-Path -LiteralPath $AudioPath).Path
    $sec = $AudioSeconds
    if ($sec -le 0) { $sec = Get-OffrecoAudioDurationSeconds -Path $audioFull }
    if ($sec -le 0) {
        $result.error = '音声長を取得できなかった。-AudioSeconds で明示指定すること'
        return $result
    }
    $result.audio_sec = [math]::Round($sec, 3)

    if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
    $outDirFull = (Resolve-Path -LiteralPath $OutDir).Path

    $modelFull = $ModelRef
    if (Test-Path -LiteralPath $ModelRef -PathType Leaf) { $modelFull = (Resolve-Path -LiteralPath $ModelRef).Path }

    $safeName = ('{0}_{1}' -f ($EngineName -replace '[^A-Za-z0-9]', ''), ((Get-OffrecoModelLabel -ModelRef $ModelRef) -replace '[^A-Za-z0-9]', ''))
    $outBase  = Join-Path $outDirFull ('transcript_' + $safeName)

    $defaults = Get-OffrecoEngineDefaults
    if (-not $ArgTemplate -or $ArgTemplate.Count -eq 0) {
        if ($defaults.ContainsKey($EngineName)) { $ArgTemplate = $defaults[$EngineName].arg_template }
        else { $result.error = ('引数テンプレートが指定されていない: {0}' -f $EngineName); return $result }
    }

    $args0 = Expand-OffrecoArgTemplate -Template $ArgTemplate -Values @{
        exe     = $ExePath
        model   = $modelFull
        audio   = $audioFull
        threads = $Threads
        outdir  = $outDirFull
        outbase = $outBase
    }
    $result.command = ('"{0}" {1}' -f $ExePath, ($args0 -join ' '))

    $workDir = Split-Path -Parent (Resolve-Path -LiteralPath $ExePath).Path
    $runs = New-Object System.Collections.ArrayList
    $total = $Warmup + $Repeat

    for ($i = 1; $i -le $total; $i++) {
        $kind = 'measure'
        if ($i -le $Warmup) { $kind = 'warmup' }
        Write-Host ('    {0} / {1} : {2} [{3}/{4}] 音声 {5} 秒 ...' -f $EngineName, $result.model, $kind, $i, $total, $result.audio_sec)

        $p = Invoke-OffrecoProcess -FilePath (Resolve-Path -LiteralPath $ExePath).Path -Arguments $args0 -WorkingDirectory $workDir -TimeoutSec $TimeoutSec

        $run = [ordered]@{
            index          = $i
            kind           = $kind
            elapsed_sec    = $p.elapsed_sec
            realtime_ratio = [math]::Round(($p.elapsed_sec / $sec), 4)
            exit_code      = $p.exit_code
            peak_memory_gb = (Format-OffrecoGb $p.peak_bytes)
            timed_out      = $p.timed_out
        }
        [void]$runs.Add($run)

        if ($p.error) {
            $result.error = $p.error
            break
        }
        if ($p.timed_out) {
            $result.error = ('タイムアウト（{0} 秒）' -f $TimeoutSec)
            break
        }
        if ($p.exit_code -ne 0) {
            $tail = ''
            if ($p.stderr) { $tail = $p.stderr }
            elseif ($p.stdout) { $tail = $p.stdout }
            if ($tail.Length -gt 800) { $tail = $tail.Substring(0, 800) + ' ...' }
            $result.error = ('終了コード {0}。出力: {1}' -f $p.exit_code, $tail)
            break
        }
    }

    $result.runs = @($runs)
    $measured = @($runs | Where-Object { $_.kind -eq 'measure' -and $_.exit_code -eq 0 })
    if ($measured.Count -gt 0) {
        $best = $measured | Sort-Object { $_.elapsed_sec } | Select-Object -First 1
        $result.available      = $true
        $result.elapsed_sec    = $best.elapsed_sec
        $result.realtime_ratio = [math]::Round(($best.elapsed_sec / $sec), 4)
        $result.peak_memory_gb = ($measured | ForEach-Object { $_.peak_memory_gb } | Sort-Object -Descending | Select-Object -First 1)
        $v = Get-OffrecoRealtimeVerdict -Ratio $result.realtime_ratio
        $result.verdict_code = $v.code
        $result.verdict      = $v.text
        $result.error        = $null
    }

    foreach ($cand in @(($outBase + '.txt'), (Join-Path $outDirFull ([System.IO.Path]::GetFileNameWithoutExtension($audioFull) + '.txt')))) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) { $result.transcript_path = $cand; break }
    }

    return $result
}

function Write-OffrecoTranscribeReport {
    param($Results)

    Write-OffrecoHeading '文字起こし段（T-1）'
    $any = $false
    foreach ($r in @($Results)) {
        if (-not $r) { continue }
        $any = $true
        Write-Host ''
        Write-OffrecoLine 'エンジン' $r.engine
        Write-OffrecoLine '実行ファイル' (Format-OffrecoValue $r.exe_path)
        if ($r.exe_architecture) {
            Write-OffrecoLine 'バイナリのアーキ' ('{0}（{1}）' -f $r.exe_architecture, (Format-OffrecoValue $r.exe_arch_note ''))
        }
        Write-OffrecoLine 'モデル' (Format-OffrecoValue $r.model)
        if (-not $r.available) {
            Write-OffrecoWarn ('測定できなかった: {0}' -f (Format-OffrecoValue $r.error '理由不明'))
            continue
        }
        Write-OffrecoLine 'スレッド数' ('{0}（既定は4。明示指定しないと4しか使わない）' -f $r.threads)
        Write-OffrecoLine '音声長' ('{0} 秒{1}' -f $r.audio_sec, $(if ($r.audio_is_synthetic) { '（合成音声）' } else { '' }))
        Write-OffrecoLine '処理時間' ('{0} 秒（ウォームアップ {1} 回を捨てた後の最速値）' -f $r.elapsed_sec, $r.warmup)
        Write-OffrecoLine '実時間比' ('{0} 倍' -f $r.realtime_ratio)
        Write-OffrecoLine 'ピークメモリ' ('{0} GB（150ms 間隔サンプリングの近似値）' -f (Format-OffrecoValue $r.peak_memory_gb '不明'))
        Write-OffrecoLine '判定' $r.verdict
        if ($r.audio_is_synthetic) {
            Write-OffrecoWarn '合成音声による測定である。速度は測れるが、文字起こしの精度の根拠にはならない'
        }
    }
    if (-not $any) {
        Write-OffrecoWarn '文字起こしの測定を1件も実行していない'
    }
}
