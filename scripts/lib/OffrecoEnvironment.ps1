<#
    オフレコ 測定スクリプト — 環境情報の採取

    CPU / 物理コア数 / メモリ / OS とプロセスのアーキテクチャ / GPU /
    空きディスク容量 / OS ビルド / Ollama のバージョンと稼働状況 を集める。

    追加の依存を持たない（CIM とレジストリの読み取りのみ。書き込みは行わない）。
#>

function Get-OffrecoArchitectureInfo {
    $info = [ordered]@{
        os              = $null
        process         = $null
        is_emulated     = $false
        powershell      = ($PSVersionTable.PSVersion.ToString())
        note            = $null
    }
    try {
        $info.os      = [string][System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
        $info.process = [string][System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
    } catch {
        # .NET Framework が古い場合は環境変数で代替する
        $arch = $env:PROCESSOR_ARCHITEW6432
        if (-not $arch) { $arch = $env:PROCESSOR_ARCHITECTURE }
        $info.os      = $arch
        $info.process = $env:PROCESSOR_ARCHITECTURE
        $info.note    = 'RuntimeInformation が使えないため環境変数から判定した'
    }
    # 表記を x64 / ARM64 / x86 に揃える
    $map = @{ 'X64' = 'x64'; 'AMD64' = 'x64'; 'Arm64' = 'ARM64'; 'X86' = 'x86'; 'Arm' = 'ARM32' }
    foreach ($k in @('os', 'process')) {
        $v = [string]$info[$k]
        if ($v -and $map.ContainsKey($v)) { $info[$k] = $map[$v] }
    }
    if ($info.os -eq 'ARM64' -and ($info.process -eq 'x64' -or $info.process -eq 'x86')) {
        $info.is_emulated = $true
        if (-not $info.note) { $info.note = 'PowerShell 自体がエミュレーションで動作している' }
    }
    return $info
}

function Get-OffrecoOsInfo {
    $info = [ordered]@{
        caption         = $null
        version         = $null
        build           = $null
        display_version = $null
        edition         = $null
    }
    try {
        $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
        $info.caption = $os.Caption
        $info.version = $os.Version
        $info.build   = $os.BuildNumber
    } catch { }
    try {
        $cv = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop
        if ($cv.CurrentBuildNumber) {
            if ($null -ne $cv.UBR) {
                $info.build = ('{0}.{1}' -f $cv.CurrentBuildNumber, $cv.UBR)
            } else {
                $info.build = [string]$cv.CurrentBuildNumber
            }
        }
        $info.display_version = $cv.DisplayVersion
        $info.edition         = $cv.EditionID
    } catch { }
    return $info
}

function Get-OffrecoCpuInfo {
    $info = [ordered]@{
        name                = $null
        physical_cores      = 0
        logical_processors  = 0
        max_clock_mhz       = 0
        sockets             = 0
    }
    try {
        $cpus = @(Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop)
        if ($cpus.Count -gt 0) {
            $info.name    = $cpus[0].Name
            $info.sockets = $cpus.Count
            foreach ($c in $cpus) {
                if ($c.NumberOfCores)             { $info.physical_cores     += [int]$c.NumberOfCores }
                if ($c.NumberOfLogicalProcessors) { $info.logical_processors += [int]$c.NumberOfLogicalProcessors }
                if ([int]$c.MaxClockSpeed -gt $info.max_clock_mhz) { $info.max_clock_mhz = [int]$c.MaxClockSpeed }
            }
        }
    } catch { }
    if ($info.logical_processors -le 0) { $info.logical_processors = [int]$env:NUMBER_OF_PROCESSORS }
    if ($info.physical_cores -le 0)     { $info.physical_cores     = $info.logical_processors }
    if ($info.name) { $info.name = ($info.name -replace '\s+', ' ').Trim() }
    return $info
}

function Get-OffrecoMemoryInfo {
    <#
        .NOTES
        「搭載」と「OS が認識している量」は一致しない（16GB 搭載機で 15.6GB と表示される）。
        動作要件（16GB 以上）の判定は搭載量側で行う。
    #>
    $info = [ordered]@{
        visible_gb        = 0.0
        installed_gb      = 0.0
        meets_16gb        = $false
        requirement_note  = 'docs/02_運用要件定義書.md 3.1（メモリ 16GB 以上）'
    }
    try {
        $cs = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $info.visible_gb = [math]::Round(($cs.TotalPhysicalMemory / 1GB), 2)
    } catch { }
    try {
        $sum = 0
        foreach ($m in @(Get-CimInstance -ClassName Win32_PhysicalMemory -ErrorAction Stop)) { $sum += [double]$m.Capacity }
        if ($sum -gt 0) { $info.installed_gb = [math]::Round(($sum / 1GB), 2) }
    } catch { }

    $judge = $info.installed_gb
    if ($judge -le 0) { $judge = [math]::Round($info.visible_gb) }
    $info.meets_16gb = ($judge -ge 16)
    return $info
}

function Get-OffrecoGpuInfo {
    <#
        .NOTES
        列挙されたアダプタが文字起こし段で使えるとは限らない（ビルド構成に依存する）。
        本スクリプトは名前を記録するのみで、利用可否の判断は行わない。
    #>
    $adapters = New-Object System.Collections.ArrayList
    try {
        foreach ($v in @(Get-CimInstance -ClassName Win32_VideoController -ErrorAction Stop)) {
            [void]$adapters.Add([ordered]@{
                name              = $v.Name
                driver_version    = $v.DriverVersion
                adapter_ram_gb    = (Format-OffrecoGb ([double]$v.AdapterRAM))
                video_processor   = $v.VideoProcessor
            })
        }
    } catch { }
    $basicPattern = 'Microsoft Basic Display|Remote Display|Microsoft Remote|Hyper-V Video'
    $real = @($adapters | Where-Object { $_.name -and ($_.name -notmatch $basicPattern) })
    return [ordered]@{
        adapters          = @($adapters)
        adapter_count     = $adapters.Count
        discrete_or_igpu  = ($real.Count -gt 0)
        note              = '列挙されたアダプタが文字起こし段で利用できるとは限らない（GPU バックエンドのビルドが必要。docs/02 3.4・T-4）'
    }
}

function Get-OffrecoDiskInfo {
    <#
        .NOTES
        導入時 15GB / 処理実行時 2GB（docs/02_運用要件定義書.md 3.1）。
        両者を混同しないこと。2回目以降の処理で 15GB を要求してはならない。
    #>
    param([string]$Path)

    if (-not $Path) { $Path = (Get-OffrecoRepoRoot) }
    $info = [ordered]@{
        checked_path        = $Path
        drive               = $null
        free_gb             = 0.0
        total_gb            = 0.0
        meets_install_15gb  = $false
        meets_run_2gb       = $false
        requirement_note    = 'docs/02_運用要件定義書.md 3.1（導入時 15GB 以上／処理実行時 2GB 以上）'
    }
    try {
        $root = [System.IO.Path]::GetPathRoot((Resolve-Path -LiteralPath $Path).Path)
        $deviceId = $root.TrimEnd('\')
        $info.drive = $deviceId
        $ld = Get-CimInstance -ClassName Win32_LogicalDisk -Filter ("DeviceID='{0}'" -f $deviceId) -ErrorAction Stop
        if ($ld) {
            $info.free_gb  = [math]::Round(($ld.FreeSpace / 1GB), 2)
            $info.total_gb = [math]::Round(($ld.Size / 1GB), 2)
        }
    } catch { }
    $info.meets_install_15gb = ($info.free_gb -ge 15)
    $info.meets_run_2gb      = ($info.free_gb -ge 2)
    return $info
}

function Get-OffrecoEnvironment {
    <#
        .SYNOPSIS
        測定条件として記録すべき環境情報を一括で採取する。
        .PARAMETER OllamaHost
        省略時は環境変数 OLLAMA_HOST、それも無ければ 127.0.0.1:11434 を使う。
    #>
    param(
        [string]$OllamaHost,
        [string]$DiskCheckPath
    )

    $env0 = [ordered]@{
        measured_at   = (Get-Date).ToString('yyyy-MM-ddTHH:mm:sszzz')
        hostname      = $env:COMPUTERNAME
        os            = (Get-OffrecoOsInfo)
        cpu           = (Get-OffrecoCpuInfo)
        memory        = (Get-OffrecoMemoryInfo)
        architecture  = (Get-OffrecoArchitectureInfo)
        gpu           = (Get-OffrecoGpuInfo)
        disk          = (Get-OffrecoDiskInfo -Path $DiskCheckPath)
        ollama        = $null
    }
    $env0.ollama = Get-OffrecoOllamaStatus -BaseUrl (Get-OffrecoOllamaBaseUrl -OllamaHost $OllamaHost)
    return $env0
}

function Write-OffrecoEnvironmentReport {
    param([Parameter(Mandatory = $true)]$Environment)

    Write-OffrecoHeading '環境情報（測定条件）'
    Write-OffrecoLine 'CPU'            (Format-OffrecoValue $Environment.cpu.name)
    Write-OffrecoLine '物理コア数'     ('{0}（論理 {1}）' -f $Environment.cpu.physical_cores, $Environment.cpu.logical_processors)
    Write-OffrecoLine 'メモリ'         ('OS 認識 {0} GB / 搭載 {1} GB' -f $Environment.memory.visible_gb, (Format-OffrecoValue $Environment.memory.installed_gb '不明'))
    Write-OffrecoLine 'OS'             ('{0} build {1} {2}' -f (Format-OffrecoValue $Environment.os.caption), (Format-OffrecoValue $Environment.os.build), (Format-OffrecoValue $Environment.os.display_version ''))
    Write-OffrecoLine 'アーキテクチャ' ('OS={0} / プロセス={1}{2}' -f $Environment.architecture.os, $Environment.architecture.process, $(if ($Environment.architecture.is_emulated) { '（エミュレーション）' } else { '' }))
    if ($Environment.gpu.adapter_count -gt 0) {
        foreach ($a in $Environment.gpu.adapters) {
            Write-OffrecoLine 'GPU' ('{0}（driver {1}）' -f $a.name, (Format-OffrecoValue $a.driver_version '不明'))
        }
    } else {
        Write-OffrecoLine 'GPU' 'なし（アダプタを検出できず）'
    }
    Write-OffrecoLine '空きディスク'   ('{0} GB / {1} GB（{2}）' -f $Environment.disk.free_gb, $Environment.disk.total_gb, $Environment.disk.drive)
    Write-OffrecoLine 'Ollama'         (Format-OffrecoValue $Environment.ollama.version '未検出')
    Write-OffrecoLine 'Ollama 稼働'    $(if ($Environment.ollama.reachable) { ('稼働中（{0}）' -f $Environment.ollama.base_url) } else { ('未稼働または未導入（{0}）' -f $Environment.ollama.base_url) })

    if (-not $Environment.memory.meets_16gb) {
        Write-OffrecoWarn 'メモリが 16GB 未満である。docs/02 3.1 の必須要件を満たさない（対象外環境）'
    }
    if (-not $Environment.disk.meets_run_2gb) {
        Write-OffrecoWarn '空きディスク容量が 2GB 未満である。処理実行時の必須要件を満たさない'
    } elseif (-not $Environment.disk.meets_install_15gb) {
        Write-OffrecoWarn '空きディスク容量が 15GB 未満である。導入時（モデル取得を含む）の要件は満たさない。導入済みであれば処理実行時の要件 2GB のみを見ること'
    }
    if ($Environment.gpu.adapter_count -gt 0) {
        Write-OffrecoWarn $Environment.gpu.note
    }
}
