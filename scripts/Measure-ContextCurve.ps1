<#
.SYNOPSIS
    文脈長に対する LLM 読み込み速度の劣化曲線を実測する（T-32）。

.DESCRIPTION
    Ollama に対して長さの異なるプロンプトを投げ、prompt_eval の速度が
    文脈長とともにどう悪化するかを測定する。

    docs/01 の 1.5 は 60分の会議を 14,000〜19,000 トークンと見積もり、
    読み込み速度 20.6 tok/s（入力2,054トークンでの実測値）を前提に
    所要時間を算出している。しかし読み込み速度は文脈長とともに悪化する
    ことが実測2点で判明しており、見積もりは楽観側に振れている。

    本スクリプトはその劣化曲線を埋める。

.NOTES
    - 測定前に他の処理を止めること（docs/01 付録B.3）
    - 本スクリプトは冒頭で Ollama のモデルをアンロードする
    - 長い文脈の測定には時間がかかる（19,000トークンで20分以上を要しうる）
#>
[CmdletBinding()]
param(
    [string]   $Model     = 'offreco-minutes:latest',
    [string]   $OllamaUrl = $(if ($env:OLLAMA_HOST) { $env:OLLAMA_HOST } else { 'http://127.0.0.1:11434' }),
    [int[]]    $TargetTokens = @(2000, 4000, 8000, 12000, 16000, 19000),
    [string]   $OutFile   = ''
)

$ErrorActionPreference = 'Stop'

if ($OllamaUrl -notmatch '^https?://') { $OllamaUrl = "http://$OllamaUrl" }

function Write-Step { param([string]$Text) Write-Host "  $Text" -ForegroundColor DarkGray }

# ---------------------------------------------------------------- 測定用テキスト
# 会議の文字起こしを模した日本語。速度は内容に依らないため合成で足りるが、
# トークン化の傾向を実際の文字起こしへ寄せるためセグメント形式にする。
$phrases = @(
    'その件については来週の定例までに一度整理してお持ちします',
    'いま出ている案だと工数が読めないので前提を揃えたいです',
    'すみません、そこは持ち帰らせてください。確認が必要です',
    'ではその方向で進めるということで問題ないでしょうか',
    '予算の枠は決まっているので、そこから逆算する形になります',
    '先方の反応を見てから判断したいというのが正直なところです',
    'この部分は前回の議事録にも同じ指摘が残っていたはずです',
    '担当をはっきりさせないとまた宙に浮いてしまうと思います',
    '技術的には可能ですが、運用でカバーする範囲が増えます',
    '次回までに叩き台を作ってきますので、それを見て決めましょう',
    'そこは今日結論を出さずに、いったん保留にしておきませんか',
    'リリースの時期から逆算すると、来月頭が実質の締切です'
)

function New-TranscriptText {
    param([int]$ApproxTokens)

    # 日本語は 1文字あたり約0.8トークン（docs/01 の1.5 の換算率）
    $targetChars = [int]($ApproxTokens / 0.8)
    $sb = [System.Text.StringBuilder]::new()
    $i = 0
    $sec = 0
    while ($sb.Length -lt $targetChars) {
        $ts = [TimeSpan]::FromSeconds($sec)
        $null = $sb.AppendFormat("[{0:hh\:mm\:ss}] 発言{1}: {2}。`n", $ts, $i, $phrases[$i % $phrases.Count])
        $i++
        $sec += 7
    }
    $sb.ToString()
}

# ---------------------------------------------------------------- Ollama 操作
function Invoke-OllamaGenerate {
    param([string]$Prompt, [int]$NumCtx)

    $body = @{
        model      = $Model
        prompt     = $Prompt
        stream     = $false
        think      = $false          # 必須。有効時と約4倍の速度差（CLAUDE.md ルール6）
        keep_alive = 0               # 測定後に常駐させない（docs/04 の4.6）
        options    = @{
            num_ctx     = $NumCtx
            num_predict = 16         # 生成は最小限。測るのは読み込みである
            temperature = 0.1
        }
    } | ConvertTo-Json -Depth 6 -Compress

    $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
    Invoke-RestMethod -Uri "$OllamaUrl/api/generate" -Method Post `
        -ContentType 'application/json; charset=utf-8' -Body $bytes -TimeoutSec 7200
}

function Clear-OllamaMemory {
    $body = @{ model = $Model; keep_alive = 0 } | ConvertTo-Json -Compress
    try {
        Invoke-RestMethod -Uri "$OllamaUrl/api/generate" -Method Post `
            -ContentType 'application/json' -Body $body -TimeoutSec 120 | Out-Null
    } catch { }
}

# ---------------------------------------------------------------- 本体
Write-Host ''
Write-Host 'オフレコ / 文脈長に対する読み込み速度の測定（T-32）' -ForegroundColor Cyan
Write-Host ('-' * 64)
Write-Host "  モデル   : $Model"
Write-Host "  接続先   : $OllamaUrl"
Write-Host "  測定点   : $($TargetTokens -join ', ') トークン（目標値）"
Write-Host ''

try {
    $tags = Invoke-RestMethod -Uri "$OllamaUrl/api/tags" -TimeoutSec 30
} catch {
    throw "Ollama に接続できません（$OllamaUrl）。起動を確認してください。"
}
if ($tags.models.name -notcontains $Model) {
    throw "モデル '$Model' が見つかりません。取得済みのモデル: $($tags.models.name -join ', ')"
}

Write-Step '測定前にモデルをアンロードします'
Clear-OllamaMemory

$results = [System.Collections.Generic.List[object]]::new()

foreach ($target in $TargetTokens) {
    $text = New-TranscriptText -ApproxTokens $target
    $prompt = @"
次の会議の文字起こしから、決定事項・ToDo・未決事項を抽出してください。

$text
"@
    $numCtx = [int][Math]::Ceiling(($target + 2048) / 512) * 512

    Write-Host ("[{0,6} トークン目標] num_ctx={1} 文字数={2} … 測定中" -f $target, $numCtx, $text.Length) -ForegroundColor Yellow

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $r  = Invoke-OllamaGenerate -Prompt $prompt -NumCtx $numCtx
    $sw.Stop()

    $inTok   = [int]$r.prompt_eval_count
    $inNs    = [double]$r.prompt_eval_duration
    $outTok  = [int]$r.eval_count
    $outNs   = [double]$r.eval_duration

    $readTps = if ($inNs  -gt 0) { [Math]::Round($inTok  / ($inNs  / 1e9), 2) } else { 0 }
    $genTps  = if ($outNs -gt 0) { [Math]::Round($outTok / ($outNs / 1e9), 2) } else { 0 }

    # 切り捨ての検出（docs/04 の5.2）。送った量に対して読まれた量が
    # 大きく下回る場合、num_ctx が効いていない。
    $expected  = [int]($prompt.Length * 0.8)
    $truncated = ($inTok -lt ($expected * 0.5))

    $row = [pscustomobject]@{
        TargetTok  = $target
        InputTok   = $inTok
        ReadTps    = $readTps
        ReadSec    = [Math]::Round($inNs / 1e9, 1)
        GenTps     = $genTps
        TotalSec   = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
        NumCtx     = $numCtx
        Truncated  = $truncated
    }
    $results.Add($row)

    $flag = if ($truncated) { '  ★切り捨ての疑い' } else { '' }
    Write-Host ("    -> 入力 {0} tok / 読み込み {1} tok/s / {2} 秒{3}" -f $inTok, $readTps, $row.ReadSec, $flag) -ForegroundColor Green

    Clear-OllamaMemory
}

Write-Host ''
Write-Host '測定結果' -ForegroundColor Cyan
$results | Format-Table -AutoSize

# ---------------------------------------------------------------- 見積もりへの影響
$base = $results | Where-Object { -not $_.Truncated } | Select-Object -First 1
$last = $results | Where-Object { -not $_.Truncated } | Select-Object -Last 1

if ($base -and $last -and $base.InputTok -ne $last.InputTok) {
    $ratio = [Math]::Round($base.ReadTps / $last.ReadTps, 2)
    Write-Host ''
    Write-Host ('劣化率: {0} tok（{1} tok/s）→ {2} tok（{3} tok/s）で {4} 倍遅い' -f `
        $base.InputTok, $base.ReadTps, $last.InputTok, $last.ReadTps, $ratio) -ForegroundColor Yellow

    # 60分の会議（14,000〜19,000トークン）を一括投入した場合の読み込み時間
    $tps = $last.ReadTps
    $lo  = [Math]::Round(14000 / $tps / 60, 1)
    $hi  = [Math]::Round(19000 / $tps / 60, 1)
    Write-Host ('一括投入した場合の読み込み: 約 {0}〜{1} 分（docs/01 の1.5 は 12〜16分と見積もっている）' -f $lo, $hi) -ForegroundColor Yellow
}

if ($OutFile) {
    $results | ConvertTo-Json -Depth 4 | Set-Content -Path $OutFile -Encoding utf8
    Write-Host ''
    Write-Host "結果を $OutFile へ保存しました"
}

Write-Host ''
Write-Host '注意: 測定値は docs/01 の付録B へ、測定条件とともに記録すること。' -ForegroundColor DarkGray
