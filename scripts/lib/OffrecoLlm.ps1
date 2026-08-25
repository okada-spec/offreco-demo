<#
    オフレコ 測定スクリプト — LLM段（Ollama）の測定

    CLAUDE.md 4. のとおり、Ollama は HTTP API（127.0.0.1:11434）でのみ扱う。
    実行ファイルのパス解決は行わない。環境変数 OLLAMA_HOST があればそれを優先する。

    CLAUDE.md 6. のとおり、推論要求には think=false を必ず指定する。
#>

function Get-OffrecoOllamaBaseUrl {
    <#
        .SYNOPSIS
        Ollama のベース URL を決める。優先順位は 引数 > 環境変数 OLLAMA_HOST > 既定値。
    #>
    param([string]$OllamaHost)

    $value = $OllamaHost
    if (-not $value) { $value = $env:OLLAMA_HOST }
    if (-not $value) { $value = '127.0.0.1:11434' }
    $value = $value.Trim()
    if ($value -notmatch '^[a-zA-Z][a-zA-Z0-9+.-]*://') { $value = 'http://' + $value }
    return $value.TrimEnd('/')
}

function Invoke-OffrecoOllamaRequest {
    <#
        .SYNOPSIS
        Ollama API を呼び、成功可否・本文・エラー本文を返す。例外は投げない。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$BaseUrl,
        [Parameter(Mandatory = $true)][string]$Path,
        [string]$Method = 'GET',
        $Body,
        [int]$TimeoutSec = 600
    )

    $uri = $BaseUrl + $Path
    $result = [ordered]@{ ok = $false; data = $null; error = $null; status = $null }
    try {
        if ($Method -eq 'GET') {
            $result.data = Invoke-RestMethod -Uri $uri -Method Get -TimeoutSec $TimeoutSec -ErrorAction Stop
        } else {
            $json  = $Body | ConvertTo-Json -Depth 10 -Compress
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
            $result.data = Invoke-RestMethod -Uri $uri -Method Post -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec $TimeoutSec -ErrorAction Stop
        }
        $result.ok = $true
    } catch {
        $result.error = $_.Exception.Message
        $resp = $null
        try { $resp = $_.Exception.Response } catch { }
        if ($resp) {
            try { $result.status = [int]$resp.StatusCode } catch { }
            try {
                $reader = New-Object System.IO.StreamReader($resp.GetResponseStream())
                $bodyText = $reader.ReadToEnd()
                $reader.Dispose()
                if ($bodyText) { $result.error = $bodyText.Trim() }
            } catch { }
        }
    }
    return [pscustomobject]$result
}

function Get-OffrecoOllamaStatus {
    <#
        .SYNOPSIS
        Ollama の稼働状況・バージョン・モデル一覧を取得する（docs/02 9.1 の順序2・順序3）。
    #>
    param(
        [string]$BaseUrl,
        [int]$TimeoutSec = 15
    )
    if (-not $BaseUrl) { $BaseUrl = Get-OffrecoOllamaBaseUrl }

    $status = [ordered]@{
        base_url      = $BaseUrl
        host_source   = $(if ($env:OLLAMA_HOST) { '環境変数 OLLAMA_HOST' } else { '既定値' })
        reachable     = $false
        version       = $null
        models        = @()
        error         = $null
    }

    $ver = Invoke-OffrecoOllamaRequest -BaseUrl $BaseUrl -Path '/api/version' -TimeoutSec $TimeoutSec
    if ($ver.ok) {
        $status.reachable = $true
        $status.version   = $ver.data.version
    } else {
        $status.error = $ver.error
        return $status
    }

    $tags = Invoke-OffrecoOllamaRequest -BaseUrl $BaseUrl -Path '/api/tags' -TimeoutSec $TimeoutSec
    if ($tags.ok -and $tags.data.models) {
        $list = New-Object System.Collections.ArrayList
        foreach ($m in $tags.data.models) {
            [void]$list.Add([ordered]@{
                name               = $m.name
                size_gb            = [math]::Round(([double]$m.size / 1GB), 2)
                parameter_size     = $(if ($m.details) { $m.details.parameter_size } else { $null })
                quantization_level = $(if ($m.details) { $m.details.quantization_level } else { $null })
                family             = $(if ($m.details) { $m.details.family } else { $null })
            })
        }
        $status.models = @($list)
    }
    return $status
}

function New-OffrecoJapaneseTranscriptText {
    <#
        .SYNOPSIS
        測定用の疑似会議テキストを作る。実在の会議ではない。
        .NOTES
        LLM段の速度は内容に依らずトークン数で決まるため、これで読み込み／生成速度は測れる。
        議事録の品質評価には使えない。
    #>
    param([int]$Chars = 4000)

    $lines = @(
        '本日の議題は三点です。前回の課題の進捗確認、次期リリースの日程調整、運用体制の見直しの順で進めます。',
        '進捗ですが、想定より遅れています。原因は検証環境の準備に時間がかかったことです。来週中には解消できる見込みです。',
        '日程については、現行案のままだと検証期間が一週間しか取れません。二週間は確保したいと考えています。',
        'それであれば、公開日を一週間後ろに倒す案を検討すべきだと思います。関係部署への連絡は私のほうで行います。',
        '運用体制の話に移ります。現状は一名に負荷が集中しており、休暇時に対応できる者がいません。',
        '交代要員を立てる前提で手順書を整備する必要があります。今の手順書は口頭補足がないと読めない状態です。',
        '費用の観点では追加の支出は発生しない見込みです。既存の枠内で対応できます。',
        '確認ですが、この決定はいつまでに確定させる必要がありますか。来月の定例までで問題ないでしょうか。',
        '来月では遅いです。今週金曜までに結論を出したいと考えています。それまでに各自で検討をお願いします。',
        'では決定事項を整理します。公開日は一週間延期、検証期間は二週間確保、手順書の改訂を今月中に着手とします。',
        '次回までの宿題として、手順書の目次案の作成と、関係部署への連絡状況の共有をお願いします。',
        '他に議題はありますか。無ければ本日はここまでとします。ありがとうございました。'
    )

    $sb = New-Object System.Text.StringBuilder
    $i = 0
    while ($sb.Length -lt $Chars) {
        $mm = [int]($i / 4)
        $ss = ($i * 15) % 60
        [void]$sb.AppendLine(('[00:{0:d2}:{1:d2}] 発言者{2}: {3}' -f $mm, $ss, (($i % 4) + 1), $lines[$i % $lines.Count]))
        $i++
        if ($i -gt 20000) { break }
    }
    return $sb.ToString()
}

function Measure-OffrecoLlm {
    <#
        .SYNOPSIS
        Ollama に対して推論を行い、読み込み（prompt eval）と生成の tok/s を算出する。
        .NOTES
        think=false を指定する（CLAUDE.md 6.）。モデルが think に対応しない場合のみ、
        指定を外して再試行し、その旨を結果に記録する。
        ウォームアップを1回捨ててから複数回測り、最速値を採る。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$BaseUrl,
        [Parameter(Mandatory = $true)][string]$Model,
        [int]$PromptChars = 4000,
        [int]$NumPredict = 256,
        [int]$Warmup = 1,
        [int]$Repeat = 2,
        [int]$TimeoutSec = 900
    )

    $prompt = (New-OffrecoJapaneseTranscriptText -Chars $PromptChars) + "`n`n上の会議記録から、決定事項と次回までの宿題を箇条書きで抽出してください。"

    $result = [ordered]@{
        model               = $Model
        base_url            = $BaseUrl
        think_specified     = $true
        think_note          = $null
        prompt_chars        = $prompt.Length
        num_predict         = $NumPredict
        warmup              = $Warmup
        repeat              = $Repeat
        runs                = @()
        prompt_eval_count   = $null
        eval_count          = $null
        load_tok_s          = $null
        gen_tok_s           = $null
        available           = $false
        error               = $null
    }

    $body = [ordered]@{
        model      = $Model
        prompt     = $prompt
        stream     = $false
        think      = $false
        keep_alive = '5m'
        options    = [ordered]@{
            num_predict = $NumPredict
            temperature = 0
        }
    }

    $runs = New-Object System.Collections.ArrayList
    $total = $Warmup + $Repeat
    for ($i = 1; $i -le $total; $i++) {
        $kind = 'measure'
        if ($i -le $Warmup) { $kind = 'warmup' }
        Write-Host ('    LLM {0} [{1}/{2}] {3} ...' -f $kind, $i, $total, $Model)

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $res = Invoke-OffrecoOllamaRequest -BaseUrl $BaseUrl -Path '/api/generate' -Method 'POST' -Body $body -TimeoutSec $TimeoutSec
        $sw.Stop()

        if (-not $res.ok -and $res.error -and ($res.error -match 'think')) {
            # think 非対応モデル。指定を外して再試行する（その旨を記録する）
            $result.think_specified = $false
            $result.think_note = ('think=false を受け付けないモデルのため指定を外して測定した。Ollama の応答: {0}' -f $res.error)
            $body.Remove('think')
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $res = Invoke-OffrecoOllamaRequest -BaseUrl $BaseUrl -Path '/api/generate' -Method 'POST' -Body $body -TimeoutSec $TimeoutSec
            $sw.Stop()
        }

        if (-not $res.ok) {
            $result.error = $res.error
            break
        }

        $d = $res.data
        $run = [ordered]@{
            index                  = $i
            kind                   = $kind
            wall_sec               = [math]::Round($sw.Elapsed.TotalSeconds, 3)
            prompt_eval_count      = [int]$d.prompt_eval_count
            prompt_eval_duration_s = [math]::Round(([double]$d.prompt_eval_duration / 1e9), 4)
            eval_count             = [int]$d.eval_count
            eval_duration_s        = [math]::Round(([double]$d.eval_duration / 1e9), 4)
            load_duration_s        = [math]::Round(([double]$d.load_duration / 1e9), 4)
            total_duration_s       = [math]::Round(([double]$d.total_duration / 1e9), 4)
            load_tok_s             = $null
            gen_tok_s              = $null
        }
        if ($run.prompt_eval_duration_s -gt 0) { $run.load_tok_s = [math]::Round(($run.prompt_eval_count / $run.prompt_eval_duration_s), 1) }
        if ($run.eval_duration_s -gt 0)        { $run.gen_tok_s  = [math]::Round(($run.eval_count / $run.eval_duration_s), 1) }
        [void]$runs.Add($run)
    }

    $result.runs = @($runs)
    $measured = @($runs | Where-Object { $_.kind -eq 'measure' })
    if ($measured.Count -gt 0) {
        $result.available = $true
        $best = $measured | Sort-Object { $_.load_tok_s } -Descending | Select-Object -First 1
        $result.load_tok_s = $best.load_tok_s
        $result.prompt_eval_count = $best.prompt_eval_count
        $bestGen = $measured | Sort-Object { $_.gen_tok_s } -Descending | Select-Object -First 1
        $result.gen_tok_s = $bestGen.gen_tok_s
        $result.eval_count = $bestGen.eval_count
    }
    return $result
}

function Write-OffrecoLlmReport {
    param($LlmResults, $OllamaStatus)

    Write-OffrecoHeading 'LLM段（Ollama）'
    Write-OffrecoLine '接続先'   ('{0}（{1}）' -f $OllamaStatus.base_url, $OllamaStatus.host_source)
    if (-not $OllamaStatus.reachable) {
        Write-OffrecoWarn ('Ollama に疎通できない。docs/02 9.1 の順序2 で止まっている: {0}' -f (Format-OffrecoValue $OllamaStatus.error '理由不明'))
        return
    }
    Write-OffrecoLine 'バージョン' (Format-OffrecoValue $OllamaStatus.version)
    Write-OffrecoLine 'モデル一覧' $(if ($OllamaStatus.models.Count -gt 0) { (($OllamaStatus.models | ForEach-Object { $_.name }) -join ', ') } else { '（0件）' })

    foreach ($r in @($LlmResults)) {
        if (-not $r) { continue }
        Write-Host ''
        Write-OffrecoLine 'モデル' $r.model
        if (-not $r.available) {
            Write-OffrecoWarn ('測定できなかった: {0}' -f (Format-OffrecoValue $r.error '理由不明'))
            continue
        }
        Write-OffrecoLine '読み込み速度' ('{0} tok/s（prompt eval {1} tok）' -f $r.load_tok_s, $r.prompt_eval_count)
        Write-OffrecoLine '生成速度'     ('{0} tok/s（eval {1} tok）' -f $r.gen_tok_s, $r.eval_count)
        Write-OffrecoLine 'think'        $(if ($r.think_specified) { 'false を指定（CLAUDE.md 6.）' } else { '未指定' })
        if ($r.think_note) { Write-OffrecoWarn $r.think_note }
    }
}
