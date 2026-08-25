<#
    オフレコ 測定スクリプト — 結果の組み立てと出力

    出力は2種類。
      - 人が読める要約（コンソール出力と Markdown ファイル）
      - 機械可読な JSON

    Markdown は docs/01_目的とゴール定義書.md 付録B と項目名を揃え、
    そのまま並べて比較できる形にする。
#>

function Get-OffrecoLinearityAnalysis {
    <#
        .SYNOPSIS
        同一エンジン・同一モデルで音声長が異なる測定を突き合わせ、実時間比が一致するかを見る。
        .NOTES
        一致するなら、短い音声の測定から長時間の所要時間を外挿できる。
    #>
    param($TranscribeResults)

    $groups = @{}
    foreach ($r in @($TranscribeResults)) {
        if (-not $r -or -not $r.available) { continue }
        $key = ('{0}|{1}|{2}' -f $r.engine, $r.model, $r.exe_architecture)
        if (-not $groups.ContainsKey($key)) { $groups[$key] = New-Object System.Collections.ArrayList }
        [void]$groups[$key].Add([ordered]@{
            audio_sec      = $r.audio_sec
            elapsed_sec    = $r.elapsed_sec
            realtime_ratio = $r.realtime_ratio
        })
    }

    $out = New-Object System.Collections.ArrayList
    foreach ($key in $groups.Keys) {
        $points = @($groups[$key] | Sort-Object { $_.audio_sec })
        if ($points.Count -lt 2) { continue }
        $ratios = @($points | ForEach-Object { [double]$_.realtime_ratio })
        $min = ($ratios | Measure-Object -Minimum).Minimum
        $max = ($ratios | Measure-Object -Maximum).Maximum
        $dev = 0.0
        if ($min -gt 0) { $dev = [math]::Round((($max - $min) / $min) * 100.0, 1) }
        $parts = $key -split '\|'
        [void]$out.Add([ordered]@{
            engine            = $parts[0]
            model             = $parts[1]
            exe_architecture  = $parts[2]
            points            = $points
            ratio_min         = $min
            ratio_max         = $max
            deviation_percent = $dev
            note              = '実時間比の差が小さいほど、処理時間は音声長に対して線形である。線形であれば短い音声の測定から長時間を外挿できる（目安として差 10% 未満なら線形とみなす）'
        })
    }
    return @($out)
}

function New-OffrecoResult {
    param(
        $Environment,
        $OllamaStatus,
        $LlmResults,
        $TranscribeResults,
        $Linearity,
        $Parameters,
        $Triage
    )

    return [ordered]@{
        schema              = 'offreco-measurement/1'
        generated_at        = (Get-Date).ToString('yyyy-MM-ddTHH:mm:sszzz')
        script_version      = '1.0.0'
        disclaimer          = '本結果はこの1台・この構成での実測値である。他機種では変わる。推定値と混同しないこと（CLAUDE.md 2.）'
        judgement_criteria  = [ordered]@{
            source     = 'poc/README.md 「最優先：T-1」'
            ok         = '実時間の 0.5 倍以下 — 製品として成立する'
            workaround = '実時間の 1 倍程度 — 60分の会議で計約75分。運用の工夫が必要'
            broken     = '実時間の 2 倍以上 — 60分の会議で2時間を超える。破綻'
        }
        parameters          = $Parameters
        environment         = $Environment
        ollama              = $OllamaStatus
        llm                 = @($LlmResults)
        transcription       = @($TranscribeResults)
        linearity           = @($Linearity)
        triage              = $Triage
    }
}

function Get-OffrecoTriageStatus {
    <#
        .SYNOPSIS
        docs/02_運用要件定義書.md 9.1 の切り分け手順のうち、本スクリプトで確認できる順序1〜4の可否を返す。
    #>
    param($Environment, $OllamaStatus, $LlmResults, $TranscribeResults)

    $step1 = ($Environment.memory.meets_16gb -and $Environment.disk.meets_run_2gb)
    $step2 = [bool]$OllamaStatus.reachable
    $step3 = ($OllamaStatus.models -and @($OllamaStatus.models).Count -gt 0)
    $llmOk = (@($LlmResults) | Where-Object { $_ -and $_.available }).Count -gt 0
    $trOk  = (@($TranscribeResults) | Where-Object { $_ -and $_.available }).Count -gt 0
    $step4 = ($llmOk -and $trOk)

    return [ordered]@{
        source = 'docs/02_運用要件定義書.md 9.1'
        steps  = @(
            [ordered]@{ order = 1; item = '動作要件を満たすか';       passed = $step1; on_failure = '対象外環境。ここで止まる場合は解決手段がない' },
            [ordered]@{ order = 2; item = 'Ollama が起動しているか';   passed = $step2; on_failure = 'Ollama 未起動または未導入' },
            [ordered]@{ order = 3; item = '言語モデルが取得済みか';   passed = $step3; on_failure = 'モデル未取得' },
            [ordered]@{ order = 4; item = '測定スクリプトが完走するか'; passed = $step4; on_failure = '推論環境の不具合' },
            [ordered]@{ order = 5; item = '短い音声で通しが動くか';   passed = $null;  on_failure = '長時間ファイル固有の問題（メモリ・タイムアウト）。本スクリプトの対象外。アプリケーション本体で確認する' }
        )
        note = '上から順に確認する。上位が失敗している場合、下位を調べても意味がない'
    }
}

function ConvertTo-OffrecoMarkdown {
    <#
        .SYNOPSIS
        docs/01_目的とゴール定義書.md 付録B と並べて比較できる Markdown を作る。
    #>
    param($Result)

    $env0 = $Result.environment
    $sb = New-Object System.Text.StringBuilder

    $arch = ('{0}' -f $env0.architecture.os)
    if ($env0.architecture.is_emulated) { $arch += ('（PowerShell プロセスは {0}／エミュレーション）' -f $env0.architecture.process) }

    $gpuText = 'なし'
    if ($env0.gpu.adapter_count -gt 0) {
        $gpuText = (($env0.gpu.adapters | ForEach-Object { $_.name }) -join ' / ')
    }

    [void]$sb.AppendLine('# オフレコ 測定結果')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine(('- 生成日時: {0}' -f $Result.generated_at))
    [void]$sb.AppendLine(('- ホスト名: {0}' -f $env0.hostname))
    [void]$sb.AppendLine('- **本結果はこの1台・この構成での実測値である。他機種では変わる。**')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('---')
    [void]$sb.AppendLine('')

    # --- 付録B と同じ項目 -------------------------------------------------
    [void]$sb.AppendLine('## 1. `docs/01_目的とゴール定義書.md` 付録B と同じ項目')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('| 項目 | 値 |')
    [void]$sb.AppendLine('|---|---|')
    [void]$sb.AppendLine(('| 測定日 | {0} |' -f (Get-Date -Format 'yyyy-MM-dd')))
    [void]$sb.AppendLine(('| CPU | {0}（{1}コア） |' -f (Format-OffrecoValue $env0.cpu.name '不明'), $env0.cpu.physical_cores))
    [void]$sb.AppendLine(('| メモリ | {0} GB |' -f $env0.memory.visible_gb))
    [void]$sb.AppendLine(('| GPU | {0} |' -f $gpuText))

    $llmOk = @(@($Result.llm) | Where-Object { $_ -and $_.available })
    if ($llmOk.Count -gt 0) {
        $primary = $llmOk[0]
        [void]$sb.AppendLine(('| Ollama | {0} |' -f (Format-OffrecoValue $Result.ollama.version '不明')))
        [void]$sb.AppendLine(('| モデル | {0} |' -f $primary.model))
        [void]$sb.AppendLine(('| **読み込み速度** | **{0} tok/s** |' -f $primary.load_tok_s))
        [void]$sb.AppendLine(('| **生成速度** | **{0} tok/s** |' -f $primary.gen_tok_s))
    } else {
        [void]$sb.AppendLine(('| Ollama | {0} |' -f (Format-OffrecoValue $Result.ollama.version '未検出')))
        [void]$sb.AppendLine('| モデル | （測定できず） |')
        [void]$sb.AppendLine('| **読み込み速度** | **（測定できず）** |')
        [void]$sb.AppendLine('| **生成速度** | **（測定できず）** |')
    }
    [void]$sb.AppendLine('')
    if ($llmOk.Count -gt 0 -and -not $llmOk[0].think_specified) {
        [void]$sb.AppendLine('**注意: `think=false` を指定できなかった。** 上の値は `think` 未指定での測定である（CLAUDE.md 6. の前提と異なる）。')
    } else {
        [void]$sb.AppendLine('**補足：`think=false` の指定が必須。** 有効時と比較して約4倍の速度差が生じる。')
    }
    [void]$sb.AppendLine('')

    if ($llmOk.Count -gt 1) {
        [void]$sb.AppendLine('### 測定した全モデル')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| モデル | 読み込み速度 | 生成速度 |')
        [void]$sb.AppendLine('|---|---|---|')
        foreach ($m in $llmOk) {
            [void]$sb.AppendLine(('| {0} | {1} tok/s | {2} tok/s |' -f $m.model, $m.load_tok_s, $m.gen_tok_s))
        }
        [void]$sb.AppendLine('')
    }

    # --- 文字起こし段 -----------------------------------------------------
    [void]$sb.AppendLine('## 2. 文字起こし段（T-1。付録B に追記する項目）')
    [void]$sb.AppendLine('')
    $trOk = @(@($Result.transcription) | Where-Object { $_ -and $_.available })
    if ($trOk.Count -eq 0) {
        [void]$sb.AppendLine('**測定できなかった。** 詳細は下の「実行できなかった測定」を参照すること。')
        [void]$sb.AppendLine('')
    } else {
        [void]$sb.AppendLine('| エンジン | バイナリのアーキ | モデル | スレッド数 | 音声長 | 処理時間 | **実時間比** | ピークメモリ | 判定 |')
        [void]$sb.AppendLine('|---|---|---|---|---|---|---|---|---|')
        foreach ($t in $trOk) {
            [void]$sb.AppendLine(('| {0} | {1} | {2} | {3} | {4} 秒 | {5} 秒 | **{6} 倍** | {7} GB | {8} |' -f `
                $t.engine, $t.exe_architecture, $t.model, $t.threads, $t.audio_sec, $t.elapsed_sec, $t.realtime_ratio, (Format-OffrecoValue $t.peak_memory_gb '不明'), $t.verdict))
        }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('**判定基準（`poc/README.md`）**')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| 実測結果 | 判定 |')
        [void]$sb.AppendLine('|---|---|')
        [void]$sb.AppendLine('| 実時間の 0.5 倍以下 | 製品として成立する |')
        [void]$sb.AppendLine('| 実時間の 1 倍程度 | 60分の会議で計約75分。運用の工夫が必要 |')
        [void]$sb.AppendLine('| **実時間の 2 倍以上** | **60分の会議で2時間を超える。破綻** |')
        [void]$sb.AppendLine('')

        $synthetic = @($trOk | Where-Object { $_.audio_is_synthetic })
        if ($synthetic.Count -gt 0) {
            [void]$sb.AppendLine('**合成音声で測定した項目を含む。** 速度は測れるが、**文字起こしの精度の根拠にはならない。** 精度を評価するには実際の会議の録音が要る。')
            [void]$sb.AppendLine('')
        }
    }

    # --- 線形性 -----------------------------------------------------------
    if (@($Result.linearity).Count -gt 0) {
        [void]$sb.AppendLine('## 3. 処理時間の線形性')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| エンジン | モデル | 音声長ごとの実時間比 | 差 |')
        [void]$sb.AppendLine('|---|---|---|---|')
        foreach ($l in $Result.linearity) {
            $pts = (($l.points | ForEach-Object { ('{0}秒={1}倍' -f $_.audio_sec, $_.realtime_ratio) }) -join ' / ')
            [void]$sb.AppendLine(('| {0} | {1} | {2} | {3} % |' -f $l.engine, $l.model, $pts, $l.deviation_percent))
        }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('実時間比が一致するなら、処理時間は音声長に対して線形である。**線形であれば、短い音声の測定から長時間の所要時間を外挿できる。**（目安として差 10% 未満なら線形とみなす）')
        [void]$sb.AppendLine('')
    }

    # --- 測定条件 ---------------------------------------------------------
    [void]$sb.AppendLine('## 4. 測定条件')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('| 項目 | 値 |')
    [void]$sb.AppendLine('|---|---|')
    [void]$sb.AppendLine(('| OS | {0} build {1} {2} |' -f (Format-OffrecoValue $env0.os.caption '不明'), (Format-OffrecoValue $env0.os.build '不明'), (Format-OffrecoValue $env0.os.display_version '')))
    [void]$sb.AppendLine(('| アーキテクチャ（OS） | {0} |' -f $arch))
    [void]$sb.AppendLine(('| アーキテクチャ（測定プロセス） | {0} |' -f $env0.architecture.process))
    [void]$sb.AppendLine(('| CPU 物理コア / 論理プロセッサ | {0} / {1} |' -f $env0.cpu.physical_cores, $env0.cpu.logical_processors))
    [void]$sb.AppendLine(('| メモリ（OS 認識 / 搭載） | {0} GB / {1} GB |' -f $env0.memory.visible_gb, (Format-OffrecoValue $env0.memory.installed_gb '不明')))
    [void]$sb.AppendLine(('| 空きディスク | {0} GB（{1}） |' -f $env0.disk.free_gb, (Format-OffrecoValue $env0.disk.drive '不明')))
    [void]$sb.AppendLine(('| Ollama 接続先 | {0}（{1}） |' -f $Result.ollama.base_url, $Result.ollama.host_source))
    [void]$sb.AppendLine(('| PowerShell | {0} |' -f $env0.architecture.powershell))
    foreach ($t in @($Result.transcription)) {
        if (-not $t) { continue }
        [void]$sb.AppendLine(('| 実行コマンド（{0}） | `{1}` |' -f $t.engine, (Format-OffrecoValue $t.command '—')))
    }
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('- 文字起こしは**ウォームアップを捨てた後の最速値**である（初回はモデルのディスク読み込みを含むため遅い）')
    [void]$sb.AppendLine('- **スレッド数は明示指定している。** 既定値は 4 であり、コア数が多くても 4 しか使わない')
    [void]$sb.AppendLine('- ピークメモリは 150ms 間隔のサンプリングによる近似値である')
    [void]$sb.AppendLine('- **他機種では結果が変わる。** この表は測定した1台についてのみ妥当である')
    [void]$sb.AppendLine('')

    # --- 実行できなかった測定 ---------------------------------------------
    $failed = @(@($Result.transcription) + @($Result.llm) | Where-Object { $_ -and -not $_.available })
    if ($failed.Count -gt 0) {
        [void]$sb.AppendLine('## 5. 実行できなかった測定')
        [void]$sb.AppendLine('')
        foreach ($f in $failed) {
            $label = $f.engine
            if (-not $label) { $label = ('LLM: ' + $f.model) }
            [void]$sb.AppendLine(('- **{0}** — {1}' -f $label, (Format-OffrecoValue $f.error '理由不明')))
        }
        [void]$sb.AppendLine('')
    }

    # --- 切り分け ---------------------------------------------------------
    if ($Result.triage) {
        [void]$sb.AppendLine('## 6. 切り分け（`docs/02_運用要件定義書.md` 9.1）')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| 順 | 確認項目 | 結果 | 失敗時の意味 |')
        [void]$sb.AppendLine('|---|---|---|---|')
        foreach ($s in $Result.triage.steps) {
            $mark = '—（本スクリプトの対象外）'
            if ($s.passed -eq $true)  { $mark = 'OK' }
            if ($s.passed -eq $false) { $mark = '**NG**' }
            [void]$sb.AppendLine(('| {0} | {1} | {2} | {3} |' -f $s.order, $s.item, $mark, $s.on_failure))
        }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('**上から順に見ること。上位が失敗している場合、下位を調べても意味がない。**')
        [void]$sb.AppendLine('')
    }

    return $sb.ToString()
}

function Save-OffrecoResult {
    <#
        .SYNOPSIS
        JSON（機械可読）と Markdown（人が読む要約）を保存する。
    #>
    param(
        [Parameter(Mandatory = $true)]$Result,
        [Parameter(Mandatory = $true)][string]$OutDir
    )
    if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $base  = ('offreco-measure_{0}_{1}' -f $env:COMPUTERNAME, $stamp)

    $jsonPath = Join-Path $OutDir ($base + '.json')
    $mdPath   = Join-Path $OutDir ($base + '.md')

    $json = $Result | ConvertTo-Json -Depth 12
    [System.IO.File]::WriteAllText($jsonPath, $json, (New-Object System.Text.UTF8Encoding($false)))

    $md = ConvertTo-OffrecoMarkdown -Result $Result
    [System.IO.File]::WriteAllText($mdPath, $md, (New-Object System.Text.UTF8Encoding($true)))

    return [pscustomobject]@{ json = $jsonPath; markdown = $mdPath }
}
