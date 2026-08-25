<#
    オフレコ 測定スクリプト — 共通関数

    追加の依存を持たない。素の Windows PowerShell 5.1 で動くことを前提とする。
    本ファイルは関数定義のみを行い、副作用を持たない（dot-source される）。
#>

# ---------------------------------------------------------------------------
# パス
# ---------------------------------------------------------------------------

function Get-OffrecoRepoRoot {
    <#
        .SYNOPSIS
        リポジトリのルート（scripts/ の親）を返す。PATH には依存しない。
    #>
    return (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
}

function Get-OffrecoScriptsRoot {
    return (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

function Resolve-OffrecoFirstExisting {
    <#
        .SYNOPSIS
        候補パス（相対はリポジトリルート基準）を順に調べ、最初に存在したものを返す。
    #>
    param(
        [string[]]$Candidates,
        [string]$BaseDirectory
    )
    if (-not $BaseDirectory) { $BaseDirectory = Get-OffrecoRepoRoot }
    foreach ($c in $Candidates) {
        if (-not $c) { continue }
        $p = $c
        if (-not [System.IO.Path]::IsPathRooted($p)) { $p = Join-Path $BaseDirectory $c }
        if (Test-Path -LiteralPath $p -PathType Leaf) {
            return (Resolve-Path -LiteralPath $p).Path
        }
    }
    return $null
}

function Get-OffrecoFilesByGlob {
    param(
        [string[]]$Patterns,
        [string]$BaseDirectory
    )
    if (-not $BaseDirectory) { $BaseDirectory = Get-OffrecoRepoRoot }
    $found = New-Object System.Collections.ArrayList
    foreach ($pattern in $Patterns) {
        if (-not $pattern) { continue }
        $p = $pattern
        if (-not [System.IO.Path]::IsPathRooted($p)) { $p = Join-Path $BaseDirectory $pattern }
        try {
            $items = Get-ChildItem -Path $p -File -ErrorAction SilentlyContinue
        } catch {
            $items = @()
        }
        foreach ($i in $items) { [void]$found.Add($i.FullName) }
    }
    return ($found | Select-Object -Unique)
}

# ---------------------------------------------------------------------------
# PE ヘッダからの アーキテクチャ判定
#   実行ファイルが x64 か ARM64 かで文字起こし速度は 2 倍以上変わる。
#   測定結果には必ずこの値を併記すること。
# ---------------------------------------------------------------------------

$script:OffrecoPeMachineMap = @{
    0x014C = 'x86'
    0x8664 = 'x64'
    0xAA64 = 'ARM64'
    0x01C4 = 'ARM32'
    0x0200 = 'IA64'
}

function Get-OffrecoPeArchitecture {
    <#
        .SYNOPSIS
        PE ヘッダ（IMAGE_FILE_HEADER.Machine）を読み、実行ファイルのアーキテクチャを判定する。
        .NOTES
        ARM64EC / ARM64X は Machine 値が ARM64 と同一のため区別しない。
    #>
    param([Parameter(Mandatory = $true)][string]$Path)

    $info = [ordered]@{
        path         = $Path
        machine_hex  = $null
        architecture = '不明'
        note         = $null
    }

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        $info.note = 'ファイルが存在しない'
        return [pscustomobject]$info
    }

    $fs = $null
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $br = New-Object System.IO.BinaryReader($fs)

        if ($fs.Length -lt 0x40) {
            $info.note = 'PE ヘッダを読むにはファイルが小さすぎる'
            return [pscustomobject]$info
        }
        if ($br.ReadUInt16() -ne 0x5A4D) {
            $info.note = 'MZ シグネチャがない（PE 形式ではない）'
            return [pscustomobject]$info
        }
        $fs.Position = 0x3C
        $peOffset = $br.ReadInt32()
        if ($peOffset -le 0 -or ($peOffset + 6) -ge $fs.Length) {
            $info.note = 'PE ヘッダのオフセットが不正'
            return [pscustomobject]$info
        }
        $fs.Position = $peOffset
        if ($br.ReadUInt32() -ne 0x00004550) {
            $info.note = 'PE シグネチャがない'
            return [pscustomobject]$info
        }
        $machine = [int]$br.ReadUInt16()
        $info.machine_hex = ('0x{0:X4}' -f $machine)
        if ($script:OffrecoPeMachineMap.ContainsKey($machine)) {
            $info.architecture = $script:OffrecoPeMachineMap[$machine]
        } else {
            $info.architecture = ('不明({0})' -f $info.machine_hex)
        }
    } catch {
        $info.note = ('PE ヘッダの読み取りに失敗: {0}' -f $_.Exception.Message)
    } finally {
        if ($fs) { $fs.Dispose() }
    }
    return [pscustomobject]$info
}

function Get-OffrecoBinaryArchNote {
    <#
        .SYNOPSIS
        実行ファイルのアーキテクチャと OS のアーキテクチャを突き合わせ、エミュレーション動作かを注記する。
    #>
    param(
        [string]$BinaryArchitecture,
        [string]$OsArchitecture
    )
    if (-not $BinaryArchitecture -or -not $OsArchitecture) { return $null }
    if ($OsArchitecture -eq 'ARM64' -and ($BinaryArchitecture -eq 'x64' -or $BinaryArchitecture -eq 'x86')) {
        return 'エミュレーション動作（ARM64 OS 上の x64/x86 バイナリ）。ARM64 native ビルドとは速度が大きく変わる'
    }
    if ($OsArchitecture -eq $BinaryArchitecture) {
        return 'native 動作'
    }
    return ('OS={0} / バイナリ={1}' -f $OsArchitecture, $BinaryArchitecture)
}

# ---------------------------------------------------------------------------
# WAV の読み書き
# ---------------------------------------------------------------------------

function Get-OffrecoWavInfo {
    <#
        .SYNOPSIS
        RIFF/WAVE のチャンクを走査し、書式と長さを返す。外部ツールを使わない。
    #>
    param([Parameter(Mandatory = $true)][string]$Path)

    $info = [ordered]@{
        path            = $Path
        is_wav          = $false
        sample_rate     = 0
        channels        = 0
        bits_per_sample = 0
        byte_rate       = 0
        block_align     = 0
        data_offset     = 0
        data_bytes      = 0
        duration_sec    = 0.0
        note            = $null
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        $info.note = 'ファイルが存在しない'
        return [pscustomobject]$info
    }

    $fs = $null
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $br = New-Object System.IO.BinaryReader($fs)
        if ($fs.Length -lt 44) { $info.note = 'WAV としては小さすぎる'; return [pscustomobject]$info }

        $riff = [System.Text.Encoding]::ASCII.GetString($br.ReadBytes(4))
        [void]$br.ReadUInt32()
        $wave = [System.Text.Encoding]::ASCII.GetString($br.ReadBytes(4))
        if ($riff -ne 'RIFF' -or $wave -ne 'WAVE') {
            $info.note = 'RIFF/WAVE ではない'
            return [pscustomobject]$info
        }

        while (($fs.Position + 8) -le $fs.Length) {
            $id = [System.Text.Encoding]::ASCII.GetString($br.ReadBytes(4))
            $size = [int64]$br.ReadUInt32()
            $chunkStart = $fs.Position
            if ($size -lt 0) { break }

            if ($id -eq 'fmt ') {
                [void]$br.ReadUInt16()                       # wFormatTag
                $info.channels        = [int]$br.ReadUInt16()
                $info.sample_rate     = [int]$br.ReadUInt32()
                $info.byte_rate       = [int]$br.ReadUInt32()
                $info.block_align     = [int]$br.ReadUInt16()
                $info.bits_per_sample = [int]$br.ReadUInt16()
            } elseif ($id -eq 'data') {
                $info.data_offset = [int64]$chunkStart
                $remaining = $fs.Length - $chunkStart
                if ($size -gt $remaining) { $info.data_bytes = $remaining } else { $info.data_bytes = $size }
            }

            $next = $chunkStart + $size + ($size % 2)
            if ($next -le $chunkStart) { break }
            if ($next -ge $fs.Length) { break }
            $fs.Position = $next
        }

        if ($info.byte_rate -le 0 -and $info.sample_rate -gt 0) {
            $info.byte_rate = [int]($info.sample_rate * $info.channels * ($info.bits_per_sample / 8))
        }
        if ($info.byte_rate -gt 0 -and $info.data_bytes -gt 0) {
            $info.is_wav = $true
            $info.duration_sec = [math]::Round(($info.data_bytes / $info.byte_rate), 3)
        } else {
            $info.note = 'fmt / data チャンクを解釈できなかった'
        }
    } catch {
        $info.note = ('WAV の解析に失敗: {0}' -f $_.Exception.Message)
    } finally {
        if ($fs) { $fs.Dispose() }
    }
    return [pscustomobject]$info
}

function Get-OffrecoAudioDurationSeconds {
    <#
        .SYNOPSIS
        音声長（秒）を返す。WAV は自前で解析し、それ以外は Windows シェルのプロパティを使う。
        .NOTES
        いずれでも取得できない場合は 0 を返す。呼び出し側で -AudioSeconds による明示指定を促すこと。
    #>
    param([Parameter(Mandatory = $true)][string]$Path)

    $full = (Resolve-Path -LiteralPath $Path).Path
    if ([System.IO.Path]::GetExtension($full).ToLowerInvariant() -eq '.wav') {
        $info = Get-OffrecoWavInfo -Path $full
        if ($info.is_wav) { return [double]$info.duration_sec }
    }

    # Windows シェル（追加の依存なし）。System.Media.Duration は 100ns 単位。
    try {
        $shell  = New-Object -ComObject Shell.Application
        $folder = $shell.NameSpace((Split-Path -Parent $full))
        $item   = $folder.ParseName((Split-Path -Leaf $full))
        $ticks  = $item.ExtendedProperty('System.Media.Duration')
        if ($ticks) { return [math]::Round(([double]$ticks / 10000000.0), 3) }
    } catch {
        # 取得できない場合は 0 を返す
    }
    return 0.0
}

function Write-OffrecoWavFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][byte[]]$Pcm,
        [int]$SampleRate = 16000,
        [int]$Channels = 1,
        [int]$BitsPerSample = 16
    )
    $blockAlign = [int]($Channels * ($BitsPerSample / 8))
    $byteRate   = [int]($SampleRate * $blockAlign)
    $fs = $null
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        $bw = New-Object System.IO.BinaryWriter($fs)
        $bw.Write([System.Text.Encoding]::ASCII.GetBytes('RIFF'))
        $bw.Write([uint32](36 + $Pcm.Length))
        $bw.Write([System.Text.Encoding]::ASCII.GetBytes('WAVE'))
        $bw.Write([System.Text.Encoding]::ASCII.GetBytes('fmt '))
        $bw.Write([uint32]16)
        $bw.Write([uint16]1)                 # PCM
        $bw.Write([uint16]$Channels)
        $bw.Write([uint32]$SampleRate)
        $bw.Write([uint32]$byteRate)
        $bw.Write([uint16]$blockAlign)
        $bw.Write([uint16]$BitsPerSample)
        $bw.Write([System.Text.Encoding]::ASCII.GetBytes('data'))
        $bw.Write([uint32]$Pcm.Length)
        $bw.Write($Pcm)
        $bw.Flush()
    } finally {
        if ($fs) { $fs.Dispose() }
    }
}

function Set-OffrecoWavDuration {
    <#
        .SYNOPSIS
        WAV を指定秒数ちょうどに切り詰めて別ファイルへ書き出す。
        .NOTES
        速度測定用であり、話の途中で切れても構わない。元より短い場合は切り詰めずそのまま複製する。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath,
        [Parameter(Mandatory = $true)][double]$Seconds
    )
    $info = Get-OffrecoWavInfo -Path $SourcePath
    if (-not $info.is_wav) { throw ('WAV として解析できない: {0}' -f $SourcePath) }

    $wantBytes = [int64]([math]::Floor(($info.byte_rate * $Seconds) / $info.block_align) * $info.block_align)
    if ($wantBytes -gt $info.data_bytes) { $wantBytes = $info.data_bytes }

    $fs = $null
    try {
        $fs = [System.IO.File]::Open($SourcePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $fs.Position = $info.data_offset
        $buffer = New-Object byte[] $wantBytes
        $read = 0
        while ($read -lt $wantBytes) {
            $n = $fs.Read($buffer, $read, [int][math]::Min(1048576, ($wantBytes - $read)))
            if ($n -le 0) { break }
            $read += $n
        }
        if ($read -lt $wantBytes) { $buffer = $buffer[0..($read - 1)] }
    } finally {
        if ($fs) { $fs.Dispose() }
    }

    Write-OffrecoWavFile -Path $DestinationPath -Pcm $buffer -SampleRate $info.sample_rate -Channels $info.channels -BitsPerSample $info.bits_per_sample
    return (Get-OffrecoWavInfo -Path $DestinationPath)
}

# ---------------------------------------------------------------------------
# 外部プロセスの実行と計測
# ---------------------------------------------------------------------------

function Invoke-OffrecoProcess {
    <#
        .SYNOPSIS
        外部プロセスを実行し、経過時間とピークメモリ（近似）を測る。
        .NOTES
        ピークメモリは 150ms 間隔のサンプリングによる近似値である。
        標準出力・標準エラーは一時ファイルへ退避し、コンソール出力による測定の歪みを避ける。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory,
        [int]$TimeoutSec = 3600
    )

    $outFile = [System.IO.Path]::GetTempFileName()
    $errFile = [System.IO.Path]::GetTempFileName()

    $quoted = @()
    foreach ($a in $Arguments) {
        $s = [string]$a
        if ($s -match '\s' -and -not $s.StartsWith('"')) { $quoted += ('"' + $s + '"') } else { $quoted += $s }
    }

    $splat = @{
        FilePath               = $FilePath
        NoNewWindow            = $true
        PassThru               = $true
        RedirectStandardOutput = $outFile
        RedirectStandardError  = $errFile
    }
    if ($quoted.Count -gt 0) { $splat['ArgumentList'] = $quoted }
    if ($WorkingDirectory)   { $splat['WorkingDirectory'] = $WorkingDirectory }

    $result = [ordered]@{
        file_path        = $FilePath
        arguments        = ($quoted -join ' ')
        exit_code        = $null
        elapsed_sec      = 0.0
        peak_bytes       = 0
        timed_out        = $false
        stdout           = ''
        stderr           = ''
        error            = $null
    }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = $null
    try {
        $proc = Start-Process @splat
        $peak = 0
        while (-not $proc.HasExited) {
            try {
                $proc.Refresh()
                if ($proc.PeakWorkingSet64 -gt $peak) { $peak = $proc.PeakWorkingSet64 }
            } catch {
                # 終了直後は参照できないことがある
            }
            if ($sw.Elapsed.TotalSeconds -gt $TimeoutSec) {
                $result.timed_out = $true
                try { $proc.Kill() } catch { }
                break
            }
            Start-Sleep -Milliseconds 150
        }
        $proc.WaitForExit()
        $sw.Stop()
        try {
            $proc.Refresh()
            if ($proc.PeakWorkingSet64 -gt $peak) { $peak = $proc.PeakWorkingSet64 }
        } catch { }
        $result.peak_bytes  = $peak
        $result.exit_code   = $proc.ExitCode
        $result.elapsed_sec = [math]::Round($sw.Elapsed.TotalSeconds, 3)
    } catch {
        $sw.Stop()
        $result.error = $_.Exception.Message
        $result.elapsed_sec = [math]::Round($sw.Elapsed.TotalSeconds, 3)
    } finally {
        foreach ($pair in @(@('stdout', $outFile), @('stderr', $errFile))) {
            try {
                if (Test-Path -LiteralPath $pair[1]) {
                    $text = Get-Content -LiteralPath $pair[1] -Raw -ErrorAction SilentlyContinue
                    if ($text) { $result[$pair[0]] = $text.Trim() }
                    Remove-Item -LiteralPath $pair[1] -Force -ErrorAction SilentlyContinue
                }
            } catch { }
        }
    }
    return [pscustomobject]$result
}

# ---------------------------------------------------------------------------
# 判定（poc/README.md の基準）
# ---------------------------------------------------------------------------

function Get-OffrecoRealtimeVerdict {
    <#
        .SYNOPSIS
        実時間比から判定を返す。基準は poc/README.md「最優先：T-1」の表による。
        .NOTES
        性能の期待値ではなく、あらかじめ文書で定めた判定基準である。
    #>
    param([Parameter(Mandatory = $true)][double]$Ratio)

    if ($Ratio -le 0.5) {
        return [pscustomobject]@{ code = 'ok';         text = '成立（実時間の0.5倍以下）' }
    } elseif ($Ratio -lt 2.0) {
        return [pscustomobject]@{ code = 'workaround'; text = '運用の工夫が必要（実時間の1倍程度。60分の会議で計約75分）' }
    } else {
        return [pscustomobject]@{ code = 'broken';     text = '破綻（実時間の2倍以上。60分の会議で2時間超）' }
    }
}

# ---------------------------------------------------------------------------
# 表示
# ---------------------------------------------------------------------------

function Write-OffrecoHeading {
    param([string]$Text)
    Write-Host ''
    Write-Host ('=== ' + $Text + ' ===') -ForegroundColor Cyan
}

function Write-OffrecoLine {
    param([string]$Label, $Value)
    Write-Host ('  {0,-24} {1}' -f ($Label + ' :'), $Value)
}

function Write-OffrecoWarn {
    param([string]$Text)
    Write-Host ('  ! ' + $Text) -ForegroundColor Yellow
}

function Format-OffrecoGb {
    param([double]$Bytes)
    if ($Bytes -le 0) { return $null }
    return [math]::Round(($Bytes / 1GB), 2)
}

function Format-OffrecoValue {
    param($Value, [string]$Fallback = '（未取得）')
    if ($null -eq $Value) { return $Fallback }
    if ($Value -is [string] -and $Value.Trim() -eq '') { return $Fallback }
    return $Value
}
