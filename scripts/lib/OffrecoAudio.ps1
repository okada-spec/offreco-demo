<#
    オフレコ 測定スクリプト — 測定用音声の生成

    実会議の録音がなくても T-1 を測れるようにする。
    Windows の音声合成（System.Speech）で、任意長の 16kHz・モノラル・16bit の wav を作る。
    追加の依存を持たない（System.Speech は .NET Framework に同梱される）。

    重要: 合成音声で測れるのは「速度」だけである。
          文字起こしの精度を評価するには実録音が要る。出力には必ずその旨を明記すること。
#>

function Get-OffrecoSpeechSynthesizer {
    try {
        Add-Type -AssemblyName System.Speech -ErrorAction Stop
    } catch {
        throw ('System.Speech を読み込めない。Windows PowerShell 5.1 で実行すること: {0}' -f $_.Exception.Message)
    }
    return (New-Object System.Speech.Synthesis.SpeechSynthesizer)
}

function Get-OffrecoInstalledVoices {
    <#
        .SYNOPSIS
        利用可能な音声の一覧を返す。
    #>
    $synth = $null
    try {
        $synth = Get-OffrecoSpeechSynthesizer
        $list = New-Object System.Collections.ArrayList
        foreach ($v in $synth.GetInstalledVoices()) {
            if (-not $v.Enabled) { continue }
            [void]$list.Add([ordered]@{
                name    = $v.VoiceInfo.Name
                culture = $v.VoiceInfo.Culture.Name
                gender  = [string]$v.VoiceInfo.Gender
            })
        }
        return @($list)
    } finally {
        if ($synth) { $synth.Dispose() }
    }
}

function Select-OffrecoVoiceName {
    <#
        .SYNOPSIS
        使用する音声を決める。指定が無ければ日本語（ja-JP）の音声を優先する。
        .NOTES
        検証機では Microsoft Haruka Desktop が使えた。
        日本語音声が無い場合は Windows の設定から追加すること
        （設定 > 時刻と言語 > 音声認識 > 音声の管理）。
    #>
    param([string]$VoiceName)

    $voices = Get-OffrecoInstalledVoices
    if ($voices.Count -eq 0) { throw '利用可能な音声が1つも見つからない' }

    if ($VoiceName) {
        $hit = $voices | Where-Object { $_.name -eq $VoiceName }
        if ($hit) { return $VoiceName }
        throw ('指定された音声が見つからない: {0}。利用可能: {1}' -f $VoiceName, (($voices | ForEach-Object { $_.name }) -join ', '))
    }

    $ja = @($voices | Where-Object { $_.culture -eq 'ja-JP' })
    if ($ja.Count -gt 0) { return $ja[0].name }

    throw ('日本語（ja-JP）の音声が見つからない。設定 > 時刻と言語 > 音声認識 から日本語の音声を追加すること。利用可能: {0}' -f (($voices | ForEach-Object { $_.name }) -join ', '))
}

function New-OffrecoSpeechText {
    <#
        .SYNOPSIS
        合成音声の読み上げ用テキストを作る。実在の会議ではない。
    #>
    param([int]$Chars = 500)

    $lines = @(
        '本日の議題は三点です。前回の課題の進捗確認、次期リリースの日程調整、運用体制の見直しの順で進めます。',
        '進捗ですが、想定より遅れています。原因は検証環境の準備に時間がかかったことです。来週中には解消できる見込みです。',
        '日程については、現行案のままだと検証期間が一週間しか取れません。二週間は確保したいと考えています。',
        'それであれば、公開日を一週間後ろに倒す案を検討すべきだと思います。関係部署への連絡はこちらで行います。',
        '運用体制の話に移ります。現状は一名に負荷が集中しており、休暇のときに対応できる者がいません。',
        '交代要員を立てる前提で、手順書を整備する必要があります。今の手順書は口頭の補足がないと読めない状態です。',
        '費用の観点では、追加の支出は発生しない見込みです。既存の枠内で対応できます。',
        '確認ですが、この決定はいつまでに確定させる必要がありますか。来月の定例までで問題ないでしょうか。',
        'それでは遅いです。今週の金曜までに結論を出したいと考えています。それまでに各自で検討をお願いします。',
        'では決定事項を整理します。公開日は一週間の延期、検証期間は二週間の確保、手順書の改訂は今月中に着手とします。',
        '次回までの宿題として、手順書の目次案の作成と、関係部署への連絡状況の共有をお願いします。',
        '他に議題はありますか。無ければ本日はここまでとします。ありがとうございました。'
    )
    $sb = New-Object System.Text.StringBuilder
    $i = 0
    while ($sb.Length -lt $Chars) {
        [void]$sb.AppendLine($lines[$i % $lines.Count])
        $i++
        if ($i -gt 20000) { break }
    }
    return $sb.ToString()
}

function New-OffrecoTestAudio {
    <#
        .SYNOPSIS
        指定秒数ちょうどの 16kHz・モノラル・16bit wav を音声合成で作る。
        .DESCRIPTION
        目標より長めに合成してから末尾を切り詰め、長さを正確に合わせる。
        速度測定が目的であるため、文が途中で切れても差し支えない。
        .OUTPUTS
        path / seconds / voice / synthetic を持つオブジェクト
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][double]$Seconds,
        [string]$VoiceName,
        [int]$Rate = 0,
        [int]$SampleRate = 16000
    )

    if ($Seconds -le 0) { throw '秒数には正の値を指定すること' }

    $voice = Select-OffrecoVoiceName -VoiceName $VoiceName
    $dir = Split-Path -Parent $Path
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }

    $temp = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), ('offreco_tts_' + [System.Guid]::NewGuid().ToString('N') + '.wav'))
    $charsPerSec = 7.0     # 日本語 TTS のおおよその初期値。実測して補正する
    $produced = 0.0
    $attempt = 0

    try {
        while ($attempt -lt 5) {
            $attempt++
            $targetChars = [int][math]::Ceiling($Seconds * $charsPerSec * 1.15) + 50
            $text = New-OffrecoSpeechText -Chars $targetChars

            $synth = $null
            try {
                $synth = Get-OffrecoSpeechSynthesizer
                $synth.SelectVoice($voice)
                $synth.Rate = $Rate
                $fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
                    $SampleRate,
                    [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,
                    [System.Speech.AudioFormat.AudioChannel]::Mono)
                $synth.SetOutputToWaveFile($temp, $fmt)
                Write-Host ('    音声合成 [{0}回目] 目標 {1} 秒 / 読み上げ {2} 文字 / 音声 {3} ...' -f $attempt, $Seconds, $text.Length, $voice)
                $synth.Speak($text)
                $synth.SetOutputToNull()
            } finally {
                if ($synth) { $synth.Dispose() }
            }

            $info = Get-OffrecoWavInfo -Path $temp
            if (-not $info.is_wav) { throw '合成した wav を解析できなかった' }
            $produced = [double]$info.duration_sec
            if ($produced -ge $Seconds) { break }
            if ($produced -gt 0) { $charsPerSec = ($text.Length / $produced) }
        }

        if ($produced -lt $Seconds) {
            throw ('目標 {0} 秒に届かなかった（{1} 秒）。-Rate を上げるか、音声を変えて再試行すること' -f $Seconds, $produced)
        }

        $final = Set-OffrecoWavDuration -SourcePath $temp -DestinationPath $Path -Seconds $Seconds
        return [pscustomobject][ordered]@{
            path            = (Resolve-Path -LiteralPath $Path).Path
            seconds         = $final.duration_sec
            sample_rate     = $final.sample_rate
            channels        = $final.channels
            bits_per_sample = $final.bits_per_sample
            voice           = $voice
            synthetic       = $true
            note            = '音声合成で生成した測定用音声である。速度は測れるが、文字起こしの精度の根拠にはならない（精度評価には実録音が要る）'
        }
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
    }
}
