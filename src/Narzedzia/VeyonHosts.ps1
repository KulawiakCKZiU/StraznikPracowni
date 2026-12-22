#Requires -Version 5.1
<#
  Adresy stanowisk Veyon
  ----------------------
  - odczytuje stanowiska (nazwa, adres hosta, adres MAC) z Veyona,
  - pozwala dodawac, usuwac i edytowac stanowiska oraz ich adresy MAC,
  - opcjonalnie zapisuje zmiany z powrotem w Veyonie (z kopia zapasowa konfiguracji),
  - co 3 minuty wyszukuje stanowiska w sieci po adresie MAC i wpisuje ich aktualny
    adres IP do pliku hosts, zeby Veyon Master zawsze rozpoznawal ich nazwy.

  Tryby:
    VeyonHosts.ps1              okno programu
    VeyonHosts.ps1 -Install     instalacja (skroty, zadanie harmonogramu) + okno programu
    VeyonHosts.ps1 -Uninstall   odinstalowanie
    VeyonHosts.ps1 -Worker      jedno wyszukiwanie w tle (uruchamiane przez harmonogram)
#>
param(
    [switch]$Worker,
    [switch]$Install,
    [switch]$Uninstall
)

$AppName         = 'Adresy stanowisk Veyon'
$AppVersion      = '1.0'
$Dir             = Join-Path $env:ProgramData 'VeyonHosts'
$InstalledScript = Join-Path $Dir 'VeyonHosts.ps1'
$StationsFile    = Join-Path $Dir 'stations.json'
$StateFile       = Join-Path $Dir 'state.json'
$LogPath         = Join-Path $Dir 'log.txt'
$BackupDir       = Join-Path $Dir 'kopie-konfiguracji-veyon'
$TaskName        = 'Veyon - aktualizacja adresow stanowisk'
$HostsPath       = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$Marker          = '# veyon-auto'
$ShortcutName    = "$AppName.lnk"

# ============================================================================
#  Narzedzia ogolne
# ============================================================================

function Write-Log([string]$msg) {
    $line = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $msg
    try {
        if (-not (Test-Path $Dir)) { New-Item -ItemType Directory -Path $Dir -Force | Out-Null }
        Add-Content -Path $LogPath -Value $line -Encoding UTF8
        $all = @(Get-Content $LogPath -ErrorAction SilentlyContinue)
        if ($all.Count -gt 3000) { $all | Select-Object -Last 1500 | Set-Content $LogPath -Encoding UTF8 }
    } catch {}
}

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-IsSystem { [Security.Principal.WindowsIdentity]::GetCurrent().IsSystem }

function Test-IsIp([string]$s) { $s -match '^\d{1,3}(\.\d{1,3}){3}$' }

function ConvertTo-NormalMac([string]$mac) {
    if (-not $mac) { return '' }
    $hex = ($mac -replace '[^0-9A-Fa-f]', '').ToUpper()
    if ($hex.Length -ne 12) { return $mac.Trim().ToUpper() }
    (0..5 | ForEach-Object { $hex.Substring($_ * 2, 2) }) -join '-'
}

function Test-Mac([string]$mac) { $mac -match '^([0-9A-F]{2}-){5}[0-9A-F]{2}$' }

function ConvertTo-UInt32([string]$ip) {
    $b = [Net.IPAddress]::Parse($ip).GetAddressBytes()
    [Array]::Reverse($b)
    [BitConverter]::ToUInt32($b, 0)
}

function ConvertTo-IPString([uint32]$n) {
    $b = [BitConverter]::GetBytes($n)
    [Array]::Reverse($b)
    [Net.IPAddress]::new($b).ToString()
}

# ============================================================================
#  Lista stanowisk i stan (pliki w C:\ProgramData\VeyonHosts)
# ============================================================================

function Get-Stations {
    if (-not (Test-Path $StationsFile)) { return @() }
    try {
        $raw = Get-Content $StationsFile -Raw -Encoding UTF8
        if (-not $raw.Trim()) { return @() }
        $data = $raw | ConvertFrom-Json
        foreach ($x in @($data)) {
            if ($null -eq $x) { continue }
            [pscustomobject]@{
                Auto     = [bool]$x.Auto
                Location = [string]$x.Location
                Name     = [string]$x.Name
                Host     = [string]$x.Host
                Mac      = ConvertTo-NormalMac ([string]$x.Mac)
            }
        }
    } catch {
        Write-Log "Blad odczytu ${StationsFile}: $($_.Exception.Message)"
        @()
    }
}

function Save-Stations($stations) {
    if (-not (Test-Path $Dir)) { New-Item -ItemType Directory -Path $Dir -Force | Out-Null }
    $arr = @(@($stations) | Where-Object { $_ } | ForEach-Object {
        [pscustomobject]@{ Auto = [bool]$_.Auto; Location = $_.Location; Name = $_.Name; Host = $_.Host; Mac = $_.Mac }
    })
    ConvertTo-Json -InputObject $arr -Depth 3 | Set-Content -Path $StationsFile -Encoding UTF8
}

function Get-State {
    $h = @{}
    if (Test-Path $StateFile) {
        try {
            $o = Get-Content $StateFile -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($p in $o.PSObject.Properties) { $h[$p.Name] = $p.Value }
        } catch {}
    }
    $h
}

function Save-State($h) {
    if (-not (Test-Path $Dir)) { New-Item -ItemType Directory -Path $Dir -Force | Out-Null }
    ConvertTo-Json -InputObject $h -Depth 4 | Set-Content -Path $StateFile -Encoding UTF8
}

# ============================================================================
#  Wyszukiwanie stanowisk w sieci po adresie MAC
# ============================================================================

function Get-LocalSubnets {
    Get-NetIPConfiguration -ErrorAction SilentlyContinue |
        Where-Object { $_.IPv4DefaultGateway -and $_.NetAdapter.Status -eq 'Up' } |
        ForEach-Object { $_.IPv4Address } |
        Where-Object { $_.IPAddress -notlike '169.254.*' } |
        ForEach-Object { [pscustomobject]@{ IP = $_.IPAddress; Prefix = [int]$_.PrefixLength } }
}

# "Ping" calej podsieci wypelnia tablice ARP - dziala nawet, gdy stanowisko blokuje ping.
function Invoke-Sweep($subnet) {
    $prefix  = [Math]::Max($subnet.Prefix, 22)          # maksymalnie 1022 adresy
    $size    = [uint32][Math]::Pow(2, 32 - $prefix)
    $ipN     = ConvertTo-UInt32 $subnet.IP
    $network = [uint32]($ipN - ($ipN % $size))
    $tasks   = New-Object 'System.Collections.Generic.List[System.Threading.Tasks.Task]'
    for ($i = 1; $i -lt ($size - 1); $i++) {
        $addr = ConvertTo-IPString ([uint32]($network + $i))
        if ($addr -eq $subnet.IP) { continue }
        $p = New-Object System.Net.NetworkInformation.Ping
        $tasks.Add($p.SendPingAsync($addr, 700))
    }
    try { [System.Threading.Tasks.Task]::WaitAll($tasks.ToArray()) } catch {}
}

function Get-NeighborMap {
    $map = @{}
    foreach ($n in @(Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue)) {
        if ("$($n.State)" -in @('Unreachable', 'Incomplete')) { continue }
        $mac = "$($n.LinkLayerAddress)".ToUpper()
        if (-not $mac -or $mac -eq '00-00-00-00-00-00' -or $mac -eq 'FF-FF-FF-FF-FF-FF') { continue }
        if (-not $map.ContainsKey($mac) -or "$($n.State)" -eq 'Reachable') { $map[$mac] = $n.IPAddress }
    }
    $map
}

function Get-ManagedHostsEntries {
    $h = @{}
    if (Test-Path $HostsPath) {
        foreach ($l in @(Get-Content $HostsPath)) {
            if ($l -match ('^\s*(\S+)\s+(\S+)\s+' + [regex]::Escape($Marker))) { $h[$Matches[2]] = $Matches[1] }
        }
    }
    $h
}

# Ustawia w pliku hosts dokladnie te wpisy programu, ktore sa w $desired (host -> IP).
function Update-HostsFile($desired) {
    $lines = @()
    if (Test-Path $HostsPath) { $lines = @(Get-Content $HostsPath) }
    $new = New-Object 'System.Collections.Generic.List[string]'
    foreach ($l in $lines) {
        if ($l -match [regex]::Escape($Marker)) { continue }
        $drop = $false
        foreach ($h in $desired.Keys) {
            if ($l -match ('^\s*[0-9a-fA-F\.:]+\s+' + [regex]::Escape($h) + '(\s|$)')) { $drop = $true; break }
        }
        if (-not $drop) { $new.Add($l) }
    }
    foreach ($h in $desired.Keys) { $new.Add(("{0}`t{1}`t{2}" -f $desired[$h], $h, $Marker)) }

    if (($lines -join "`n") -eq ($new.ToArray() -join "`n")) { return $false }

    for ($try = 1; $try -le 5; $try++) {
        try {
            [IO.File]::WriteAllLines($HostsPath, $new.ToArray(), (New-Object Text.ASCIIEncoding))
            Clear-DnsClientCache -ErrorAction SilentlyContinue
            return $true
        } catch {
            if ($try -eq 5) { throw }
            Start-Sleep -Seconds 2
        }
    }
}

# Jedno pelne wyszukiwanie: znajduje IP wszystkich stanowisk, aktualizuje hosts dla tych z "Auto".
function Invoke-Discovery {
    $stations = @(Get-Stations)
    $state    = Get-State
    $now      = (Get-Date).ToString('yyyy-MM-dd HH:mm')

    if ($stations.Count -gt 0) {
        $subnets = @(Get-LocalSubnets)
        if ($subnets.Count -eq 0) { Write-Log 'Brak aktywnego polaczenia sieciowego.'; return }
        foreach ($s in $subnets) { Invoke-Sweep $s }
        Start-Sleep -Milliseconds 500
    }
    $nb       = Get-NeighborMap
    $existing = Get-ManagedHostsEntries
    $desired  = [ordered]@{}

    foreach ($st in $stations) {
        if (-not (Test-Mac $st.Mac)) { continue }
        $ip = $nb[$st.Mac]
        $prev = $state[$st.Mac]
        if ($ip) {
            $state[$st.Mac] = [pscustomobject]@{ Ip = $ip; Seen = $now; Online = $true; Checked = $now }
        } else {
            $state[$st.Mac] = [pscustomobject]@{
                Ip = $(if ($prev) { $prev.Ip } else { '' })
                Seen = $(if ($prev) { $prev.Seen } else { '' })
                Online = $false; Checked = $now
            }
        }
        if ($st.Auto -and $st.Host -and -not (Test-IsIp $st.Host)) {
            if ($ip) { $desired[$st.Host] = $ip }
            elseif ($existing[$st.Host]) { $desired[$st.Host] = $existing[$st.Host] }   # zostaw ostatni znany
        }
    }

    try {
        if (Update-HostsFile $desired) {
            Write-Log ('Zaktualizowano hosts: ' + (($desired.Keys | ForEach-Object { "$_=$($desired[$_])" }) -join ', '))
        }
    } catch {
        Write-Log "Blad zapisu pliku hosts: $($_.Exception.Message)"
        throw
    }
    Save-State $state
}

# ============================================================================
#  Veyon (veyon-cli)
# ============================================================================

function Find-VeyonCli {
    $candidates = @(
        (Join-Path $env:ProgramFiles 'Veyon\veyon-cli.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Veyon\veyon-cli.exe')
    )
    $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}

function Invoke-VeyonCli([string[]]$Arguments) {
    $cli = Find-VeyonCli
    if (-not $cli) { throw 'Nie znaleziono programu veyon-cli.exe (czy Veyon jest zainstalowany w C:\Program Files\Veyon?).' }
    $out = & $cli @Arguments 2>&1 | Out-String
    [pscustomobject]@{ Code = $LASTEXITCODE; Output = $out.Trim() }
}

function Get-VeyonComputersFromJson {
    $tmp = Join-Path $env:TEMP ("veyon-config-{0}.json" -f [guid]::NewGuid())
    try {
        Invoke-VeyonCli @('config', 'export', $tmp) | Out-Null
        if (-not (Test-Path $tmp)) { return @() }
        $json = Get-Content $tmp -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch { return @() } finally { Remove-Item $tmp -ErrorAction SilentlyContinue }

    $objs = New-Object System.Collections.ArrayList
    $walk = {
        param($o)
        if ($null -eq $o) { return }
        if ($o -is [array]) { foreach ($x in $o) { & $walk $x }; return }
        if ($o -is [pscustomobject]) {
            $names = @($o.PSObject.Properties.Name)
            if ($names -contains 'Type' -and $names -contains 'Uid' -and $names -contains 'Name') { [void]$objs.Add($o) }
            foreach ($p in $o.PSObject.Properties) { & $walk $p.Value }
        }
    }
    & $walk $json

    $locs = @{}
    foreach ($o in $objs) { if ([int]$o.Type -eq 2) { $locs["$($o.Uid)"] = "$($o.Name)" } }
    @($objs | Where-Object { [int]$_.Type -eq 3 } | ForEach-Object {
        [pscustomobject]@{
            Location = "$($locs["$($_.ParentUid)"])"
            Name     = "$($_.Name)"
            Host     = "$($_.HostAddress)"
            Mac      = ConvertTo-NormalMac "$($_.MacAddress)"
        }
    })
}

function Get-VeyonComputers {
    $tmp = Join-Path $env:TEMP ("veyon-export-{0}.txt" -f [guid]::NewGuid())
    $list = New-Object System.Collections.ArrayList
    $r = Invoke-VeyonCli @('networkobjects', 'export', $tmp, 'format', '%type%;%location%;%name%;%host%;%mac%')
    if (Test-Path $tmp) {
        foreach ($line in @(Get-Content $tmp -Encoding UTF8)) {
            if (-not $line.Trim() -or $line.Contains('%')) { continue }
            $p = $line.Split(';')
            if ($p.Count -lt 5) { continue }
            if ($p[0] -match 'loc') { continue }
            if (-not $p[3].Trim() -and -not $p[4].Trim()) { continue }
            [void]$list.Add([pscustomobject]@{
                Location = $p[1].Trim(); Name = $p[2].Trim(); Host = $p[3].Trim(); Mac = ConvertTo-NormalMac $p[4]
            })
        }
        Remove-Item $tmp -ErrorAction SilentlyContinue
    }
    if ($list.Count -eq 0) { foreach ($c in @(Get-VeyonComputersFromJson)) { [void]$list.Add($c) } }
    if ($list.Count -eq 0) { throw "Nie udalo sie odczytac stanowisk z Veyona.`n`n$($r.Output)" }
    $list.ToArray()
}

function Backup-VeyonConfig {
    if (-not (Test-Path $BackupDir)) { New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null }
    $file = Join-Path $BackupDir ("veyon-{0:yyyyMMdd-HHmmss}.json" -f (Get-Date))
    $r = Invoke-VeyonCli @('config', 'export', $file)
    if (-not (Test-Path $file)) { throw "Nie udalo sie zrobic kopii zapasowej konfiguracji Veyona.`n`n$($r.Output)" }
    $file
}

# ============================================================================
#  Instalacja / zadanie harmonogramu / skroty
# ============================================================================

function Test-TaskInstalled { [bool](Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) }

function Copy-SelfToInstallDir {
    if (-not (Test-Path $Dir)) { New-Item -ItemType Directory -Path $Dir -Force | Out-Null }
    if ($PSCommandPath -and ((Resolve-Path $PSCommandPath).Path -ne $InstalledScript)) {
        Copy-Item -Path $PSCommandPath -Destination $InstalledScript -Force
    }
}

function Register-DiscoveryTask {
    Copy-SelfToInstallDir
    $action    = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$InstalledScript`" -Worker"
    $atStartup = New-ScheduledTaskTrigger -AtStartup
    $repeat    = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 3) -RepetitionDuration (New-TimeSpan -Days 3650)
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 2)
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger @($atStartup, $repeat) -Settings $settings -Principal $principal -Force | Out-Null
}

function Unregister-DiscoveryTask {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Update-HostsFile ([ordered]@{}) | Out-Null     # usun wpisy programu z hosts
}

function New-Shortcuts {
    $shell = New-Object -ComObject WScript.Shell
    $targets = @(
        (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) $ShortcutName),
        (Join-Path ([Environment]::GetFolderPath('CommonPrograms')) $ShortcutName)
    )
    $icon = Join-Path $env:ProgramFiles 'Veyon\veyon-configurator.exe'
    foreach ($t in $targets) {
        $lnk = $shell.CreateShortcut($t)
        $lnk.TargetPath = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
        $lnk.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$InstalledScript`""
        $lnk.WorkingDirectory = $Dir
        $lnk.Description = $AppName
        if (Test-Path $icon) { $lnk.IconLocation = "$icon,0" }
        $lnk.Save()
    }
}

function Remove-Shortcuts {
    foreach ($f in @('CommonDesktopDirectory', 'CommonPrograms')) {
        Remove-Item (Join-Path ([Environment]::GetFolderPath($f)) $ShortcutName) -ErrorAction SilentlyContinue
    }
}

# Pierwsze uruchomienie: zaimportuj stanowiska z Veyona. "Auto" dostaja te,
# ktore juz maja wpis w hosts (np. Stanowisko14 z poprzedniej wersji skryptu).
function Initialize-Stations {
    if (Test-Path $StationsFile) { return }
    try {
        $managed = Get-ManagedHostsEntries
        $list = @(Get-VeyonComputers | ForEach-Object {
            [pscustomobject]@{ Auto = $managed.ContainsKey($_.Host); Location = $_.Location; Name = $_.Name; Host = $_.Host; Mac = $_.Mac }
        })
        if ($list.Count -gt 0) { Save-Stations $list; Write-Log "Zaimportowano $($list.Count) stanowisk z Veyona." }
    } catch { Write-Log "Import z Veyona przy pierwszym uruchomieniu nie powiodl sie: $($_.Exception.Message)" }
}

# ============================================================================
#  Okno programu
# ============================================================================

function Show-Gui {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [Windows.Forms.Application]::EnableVisualStyles()

    $script:Dirty = $false

    $form = New-Object Windows.Forms.Form
    $form.Text = "$AppName $AppVersion"
    $form.Size = New-Object Drawing.Size(1100, 640)
    $form.MinimumSize = New-Object Drawing.Size(900, 400)
    $form.StartPosition = 'CenterScreen'
    $form.Font = New-Object Drawing.Font('Segoe UI', 9.5)
    $icon = Join-Path $env:ProgramFiles 'Veyon\veyon-configurator.exe'
    if (Test-Path $icon) { try { $form.Icon = [Drawing.Icon]::ExtractAssociatedIcon($icon) } catch {} }

    # --- tabela ---
    $grid = New-Object Windows.Forms.DataGridView
    $grid.Dock = 'Fill'
    $grid.AllowUserToAddRows = $false
    $grid.AllowUserToDeleteRows = $false
    $grid.SelectionMode = 'FullRowSelect'
    $grid.MultiSelect = $true
    $grid.RowHeadersVisible = $false
    $grid.AutoSizeColumnsMode = 'Fill'
    $grid.BackgroundColor = [Drawing.SystemColors]::Window
    $grid.BorderStyle = 'None'

    $colAuto = New-Object Windows.Forms.DataGridViewCheckBoxColumn
    $colAuto.Name = 'Auto'; $colAuto.HeaderText = 'Auto IP'; $colAuto.FillWeight = 45
    $colAuto.ToolTipText = 'Automatycznie wpisuj aktualny adres IP tego stanowiska do pliku hosts'
    [void]$grid.Columns.Add($colAuto)
    foreach ($c in @(
        @('Location', 'Sala', 80, $false),
        @('Name', 'Nazwa w Veyonie', 110, $false),
        @('Host', 'Adres hosta', 100, $false),
        @('Mac', 'Adres MAC', 120, $false),
        @('Ip', 'Ostatni adres IP', 100, $true),
        @('Seen', 'Ostatnio widziany', 110, $true),
        @('Status', 'Status', 90, $true)
    )) {
        $col = New-Object Windows.Forms.DataGridViewTextBoxColumn
        $col.Name = $c[0]; $col.HeaderText = $c[1]; $col.FillWeight = $c[2]; $col.ReadOnly = $c[3]
        if ($c[3]) { $col.DefaultCellStyle.ForeColor = [Drawing.Color]::DimGray }
        [void]$grid.Columns.Add($col)
    }

    # --- pasek stanu ---
    $status = New-Object Windows.Forms.StatusStrip
    $statusLabel = New-Object Windows.Forms.ToolStripStatusLabel
    $statusLabel.Spring = $true; $statusLabel.TextAlign = 'MiddleLeft'
    [void]$status.Items.Add($statusLabel)

    # --- przyciski ---
    $bar = New-Object Windows.Forms.FlowLayoutPanel
    $bar.Dock = 'Top'; $bar.AutoSize = $true; $bar.Padding = New-Object Windows.Forms.Padding(6)
    $bar.WrapContents = $true

    function New-Btn([string]$text, [string]$tip) {
        $b = New-Object Windows.Forms.Button
        $b.Text = $text; $b.AutoSize = $true; $b.Height = 32
        $b.Margin = New-Object Windows.Forms.Padding(3)
        if ($tip) { $toolTip.SetToolTip($b, $tip) }
        [void]$bar.Controls.Add($b)
        $b
    }
    $toolTip = New-Object Windows.Forms.ToolTip

    $btnImport = New-Btn 'Pobierz z Veyona'       'Odczytaj stanowiska i adresy MAC zapisane w Veyonie'
    $btnAdd    = New-Btn 'Dodaj'                  'Dodaj nowe stanowisko'
    $btnDel    = New-Btn 'Usuń'                   'Usuń zaznaczone stanowiska z listy'
    $btnAll    = New-Btn 'Auto IP: wszystkie'     'Zaznacz lub odznacz Auto IP dla wszystkich stanowisk'
    $btnSave   = New-Btn 'Zapisz'                 'Zapisz listę w programie'
    $btnFind   = New-Btn 'Znajdź teraz'           'Wyszukaj stanowiska w sieci i zaktualizuj plik hosts'
    $btnVeyon  = New-Btn 'Zapisz w Veyonie…'      'Przenieś dodane, zmienione i usunięte stanowiska do konfiguracji Veyona'
    $btnTask   = New-Btn ''                       'Wyszukiwanie co 3 minuty i przy starcie komputera'
    $btnLog    = New-Btn 'Dziennik'               'Otwórz dziennik zdarzeń'

    # --- funkcje pomocnicze okna ---
    $setStatus = { param($t) $statusLabel.Text = $t; $form.Refresh() }

    $refreshTaskButton = {
        if (Test-TaskInstalled) { $btnTask.Text = 'Automatyczne wyszukiwanie: WŁ.' ; $btnTask.ForeColor = [Drawing.Color]::DarkGreen }
        else { $btnTask.Text = 'Automatyczne wyszukiwanie: WYŁ.'; $btnTask.ForeColor = [Drawing.Color]::DarkRed }
    }

    $fillGrid = {
        param($stations)
        $state = Get-State
        $grid.Rows.Clear()
        foreach ($s in @($stations)) {
            $st = $state[$s.Mac]
            $ip = ''; $seen = ''; $stText = 'nie sprawdzano'
            if ($st) {
                $ip = $st.Ip; $seen = $st.Seen
                if ($st.Online) { $stText = 'w sieci' } else { $stText = 'nie znaleziono' }
            }
            $i = $grid.Rows.Add([bool]$s.Auto, $s.Location, $s.Name, $s.Host, $s.Mac, $ip, $seen, $stText)
            if ($st -and -not $st.Online) { $grid.Rows[$i].DefaultCellStyle.BackColor = [Drawing.Color]::FromArgb(250, 240, 240) }
        }
    }

    $collect = {
        $list = New-Object System.Collections.ArrayList
        foreach ($r in $grid.Rows) {
            [void]$list.Add([pscustomobject]@{
                Auto     = [bool]$r.Cells['Auto'].Value
                Location = ("$($r.Cells['Location'].Value)").Trim()
                Name     = ("$($r.Cells['Name'].Value)").Trim()
                Host     = ("$($r.Cells['Host'].Value)").Trim()
                Mac      = ConvertTo-NormalMac ("$($r.Cells['Mac'].Value)")
            })
        }
        $list.ToArray()
    }

    $validate = {
        $grid.EndEdit() | Out-Null
        $errors = New-Object System.Collections.ArrayList
        $macs = @{}
        foreach ($r in $grid.Rows) {
            foreach ($cn in @('Location', 'Name', 'Host', 'Mac')) { $r.Cells[$cn].Style.BackColor = [Drawing.Color]::Empty }
            $n = "$($r.Cells['Name'].Value)".Trim()
            $label = $(if ($n) { $n } else { "wiersz $($r.Index + 1)" })
            if (-not $n) { $r.Cells['Name'].Style.BackColor = [Drawing.Color]::MistyRose; [void]$errors.Add("${label}: brak nazwy") }
            if (-not "$($r.Cells['Location'].Value)".Trim()) { $r.Cells['Location'].Style.BackColor = [Drawing.Color]::MistyRose; [void]$errors.Add("${label}: brak sali") }
            if (-not "$($r.Cells['Host'].Value)".Trim()) { $r.Cells['Host'].Style.BackColor = [Drawing.Color]::MistyRose; [void]$errors.Add("${label}: brak adresu hosta") }
            $m = ConvertTo-NormalMac "$($r.Cells['Mac'].Value)"
            if (-not (Test-Mac $m)) {
                $r.Cells['Mac'].Style.BackColor = [Drawing.Color]::MistyRose; [void]$errors.Add("${label}: nieprawidłowy adres MAC")
            } elseif ($macs.ContainsKey($m)) {
                $r.Cells['Mac'].Style.BackColor = [Drawing.Color]::MistyRose; [void]$errors.Add("${label}: adres MAC powtarza się ($($macs[$m]))")
            } else { $macs[$m] = $label }
        }
        if ($errors.Count -gt 0) {
            [Windows.Forms.MessageBox]::Show(("Popraw zaznaczone pola:`n`n" + (($errors | Select-Object -First 15) -join "`n")), $AppName, 'OK', 'Warning') | Out-Null
            return $false
        }
        $true
    }

    $saveAll = {
        if (-not (& $validate)) { return $false }
        Save-Stations (& $collect)
        $script:Dirty = $false
        & $setStatus "Zapisano listę ($($grid.Rows.Count) stanowisk)."
        $true
    }

    # --- zdarzenia ---
    $grid.Add_CurrentCellDirtyStateChanged({ if ($grid.IsCurrentCellDirty) { $grid.CommitEdit('CurrentCellChange') | Out-Null } })
    $grid.Add_CellValueChanged({ $script:Dirty = $true })
    $grid.Add_CellEndEdit({
        param($s, $e)
        if ($grid.Columns[$e.ColumnIndex].Name -eq 'Mac') {
            $cell = $grid.Rows[$e.RowIndex].Cells['Mac']
            $norm = ConvertTo-NormalMac "$($cell.Value)"
            if ("$($cell.Value)" -ne $norm) { $cell.Value = $norm }
        }
    })

    $btnImport.Add_Click({
        try {
            $form.Cursor = [Windows.Forms.Cursors]::WaitCursor; & $setStatus 'Odczytywanie stanowisk z Veyona…'
            $veyon = @(Get-VeyonComputers)
            $current = @(& $collect)
            $managed = Get-ManagedHostsEntries
            $added = 0; $updated = 0
            $result = New-Object System.Collections.ArrayList
            foreach ($c in $current) { [void]$result.Add($c) }
            foreach ($v in $veyon) {
                $match = $result | Where-Object { $_.Name -eq $v.Name -and $_.Location -eq $v.Location } | Select-Object -First 1
                if ($match) {
                    if ($match.Host -ne $v.Host -or $match.Mac -ne $v.Mac) { $match.Host = $v.Host; $match.Mac = $v.Mac; $updated++ }
                } else {
                    [void]$result.Add([pscustomobject]@{ Auto = $managed.ContainsKey($v.Host); Location = $v.Location; Name = $v.Name; Host = $v.Host; Mac = $v.Mac })
                    $added++
                }
            }
            & $fillGrid $result
            if ($added -or $updated) { $script:Dirty = $true }
            & $setStatus "Veyon: $($veyon.Count) stanowisk. Nowe na liście: $added, zaktualizowane: $updated. Kliknij Zapisz, aby zachować."
        } catch {
            [Windows.Forms.MessageBox]::Show($_.Exception.Message, $AppName, 'OK', 'Error') | Out-Null
            & $setStatus 'Nie udało się odczytać danych z Veyona.'
        } finally { $form.Cursor = [Windows.Forms.Cursors]::Default }
    })

    $btnAdd.Add_Click({
        $loc = ''
        if ($grid.Rows.Count -gt 0) { $loc = "$($grid.Rows[$grid.Rows.Count - 1].Cells['Location'].Value)" }
        $i = $grid.Rows.Add($true, $loc, '', '', '', '', '', 'nowe')
        $grid.ClearSelection()
        $grid.CurrentCell = $grid.Rows[$i].Cells['Name']
        $grid.BeginEdit($true) | Out-Null
        $script:Dirty = $true
    })

    $btnDel.Add_Click({
        $rows = @($grid.SelectedRows)
        if ($rows.Count -eq 0) { return }
        $names = ($rows | ForEach-Object { "$($_.Cells['Name'].Value)" }) -join ', '
        $ans = [Windows.Forms.MessageBox]::Show("Usunąć z listy: $names?`n`n(W Veyonie zmiana pojawi się dopiero po kliknięciu 'Zapisz w Veyonie…'.)", $AppName, 'YesNo', 'Question')
        if ($ans -ne 'Yes') { return }
        foreach ($r in $rows) { $grid.Rows.Remove($r) }
        $script:Dirty = $true
    })

    $btnAll.Add_Click({
        $grid.EndEdit() | Out-Null
        $allOn = $true
        foreach ($r in $grid.Rows) { if (-not [bool]$r.Cells['Auto'].Value) { $allOn = $false; break } }
        foreach ($r in $grid.Rows) { $r.Cells['Auto'].Value = -not $allOn }
        $script:Dirty = $true
    })

    $btnSave.Add_Click({ & $saveAll | Out-Null })

    $btnFind.Add_Click({
        if (-not (& $saveAll)) { return }
        try {
            $form.Cursor = [Windows.Forms.Cursors]::WaitCursor; & $setStatus 'Wyszukiwanie stanowisk w sieci… (kilka sekund)'
            Invoke-Discovery
            & $fillGrid (Get-Stations)
            $state = Get-State
            $online = @(Get-Stations | Where-Object { $state[$_.Mac] -and $state[$_.Mac].Online }).Count
            & $setStatus "Znaleziono w sieci: $online z $($grid.Rows.Count). Plik hosts zaktualizowany dla stanowisk z Auto IP."
        } catch {
            [Windows.Forms.MessageBox]::Show($_.Exception.Message, $AppName, 'OK', 'Error') | Out-Null
        } finally { $form.Cursor = [Windows.Forms.Cursors]::Default }
    })

    $btnVeyon.Add_Click({
        if (-not (& $validate)) { return }
        try {
            $form.Cursor = [Windows.Forms.Cursors]::WaitCursor; & $setStatus 'Porównywanie z konfiguracją Veyona…'
            $mine  = @(& $collect)
            $veyon = @(Get-VeyonComputers)
            $key = { param($o) "$($o.Location)|$($o.Name)".ToLower() }
            $vMap = @{}; foreach ($v in $veyon) { $vMap[(& $key $v)] = $v }
            $mMap = @{}; foreach ($m in $mine)  { $mMap[(& $key $m)] = $m }
            $toAdd    = @($mine  | Where-Object { -not $vMap.ContainsKey((& $key $_)) })
            $toRemove = @($veyon | Where-Object { -not $mMap.ContainsKey((& $key $_)) })
            $toChange = @($mine  | Where-Object { $vMap.ContainsKey((& $key $_)) } | Where-Object {
                $v = $vMap[(& $key $_)]; ($v.Host -ne $_.Host) -or ($v.Mac -ne $_.Mac) })

            if (($toAdd.Count + $toRemove.Count + $toChange.Count) -eq 0) {
                [Windows.Forms.MessageBox]::Show('Konfiguracja Veyona jest już zgodna z listą — nie ma czego zmieniać.', $AppName, 'OK', 'Information') | Out-Null
                return
            }
            $msg = "W Veyonie zostaną wprowadzone zmiany:`n"
            if ($toAdd.Count)    { $msg += "`nDodane ($($toAdd.Count)): "     + (($toAdd    | ForEach-Object { $_.Name }) -join ', ') }
            if ($toChange.Count) { $msg += "`nZmienione ($($toChange.Count)): " + (($toChange | ForEach-Object { $_.Name }) -join ', ') }
            if ($toRemove.Count) { $msg += "`nUSUNIĘTE ($($toRemove.Count)): "  + (($toRemove | ForEach-Object { $_.Name }) -join ', ') }
            $msg += "`n`nPrzedtem zostanie zrobiona kopia zapasowa konfiguracji Veyona. Kontynuować?"
            if ([Windows.Forms.MessageBox]::Show($msg, $AppName, 'YesNo', 'Warning') -ne 'Yes') { return }

            & $setStatus 'Kopia zapasowa konfiguracji Veyona…'
            $backup = Backup-VeyonConfig
            $log = New-Object System.Collections.ArrayList
            $existingLocs = @{}; foreach ($v in $veyon) { $existingLocs[$v.Location.ToLower()] = $true }

            foreach ($c in $toChange) {
                $r = Invoke-VeyonCli @('networkobjects', 'remove', $c.Name)
                [void]$log.Add("usuń $($c.Name): $($r.Output)")
            }
            foreach ($c in $toRemove) {
                $r = Invoke-VeyonCli @('networkobjects', 'remove', $c.Name)
                [void]$log.Add("usuń $($c.Name): $($r.Output)")
            }
            foreach ($c in @($toChange + $toAdd)) {
                if (-not $existingLocs.ContainsKey($c.Location.ToLower())) {
                    $r = Invoke-VeyonCli @('networkobjects', 'add', 'location', $c.Location)
                    [void]$log.Add("dodaj salę $($c.Location): $($r.Output)")
                    $existingLocs[$c.Location.ToLower()] = $true
                }
                $r = Invoke-VeyonCli @('networkobjects', 'add', 'computer', $c.Name, $c.Host, $c.Mac, $c.Location)
                [void]$log.Add("dodaj $($c.Name): $($r.Output)")
            }
            Write-Log ("Zapis w Veyonie (kopia: $backup): " + ($log -join ' | '))
            Save-Stations $mine
            $script:Dirty = $false

            # sprawdzenie
            $after = @(Get-VeyonComputers)
            $aMap = @{}; foreach ($a in $after) { $aMap[(& $key $a)] = $a }
            $bad = @($mine | Where-Object { $a = $aMap[(& $key $_)]; -not $a -or $a.Host -ne $_.Host -or $a.Mac -ne $_.Mac })
            if ($bad.Count -eq 0) {
                [Windows.Forms.MessageBox]::Show("Zapisano zmiany w Veyonie.`n`nUruchom ponownie Veyon Master, żeby zobaczył zmiany.`n`nKopia poprzedniej konfiguracji:`n$backup", $AppName, 'OK', 'Information') | Out-Null
            } else {
                [Windows.Forms.MessageBox]::Show(("Nie wszystkie zmiany się udały: " + (($bad | ForEach-Object { $_.Name }) -join ', ') + "`n`nSzczegóły w dzienniku. Kopia poprzedniej konfiguracji:`n$backup`n(przywrócenie: veyon-cli config import <plik>)"), $AppName, 'OK', 'Warning') | Out-Null
            }
            & $setStatus 'Zapisano w Veyonie.'
        } catch {
            [Windows.Forms.MessageBox]::Show($_.Exception.Message, $AppName, 'OK', 'Error') | Out-Null
        } finally { $form.Cursor = [Windows.Forms.Cursors]::Default }
    })

    $btnTask.Add_Click({
        try {
            if (Test-TaskInstalled) {
                $ans = [Windows.Forms.MessageBox]::Show("Wyłączyć automatyczne wyszukiwanie?`n`nWpisy programu zostaną usunięte z pliku hosts, a Veyon wróci do zwykłego rozpoznawania nazw.", $AppName, 'YesNo', 'Question')
                if ($ans -ne 'Yes') { return }
                Unregister-DiscoveryTask
                Write-Log 'Wylaczono automatyczne wyszukiwanie.'
                & $setStatus 'Automatyczne wyszukiwanie wyłączone.'
            } else {
                if (-not (& $saveAll)) { return }
                Register-DiscoveryTask
                Write-Log 'Wlaczono automatyczne wyszukiwanie.'
                & $setStatus 'Automatyczne wyszukiwanie włączone (co 3 minuty i przy starcie komputera).'
            }
        } catch {
            [Windows.Forms.MessageBox]::Show($_.Exception.Message, $AppName, 'OK', 'Error') | Out-Null
        }
        & $refreshTaskButton
    })

    $btnLog.Add_Click({
        if (-not (Test-Path $LogPath)) { Write-Log 'Utworzono dziennik.' }
        Start-Process notepad.exe -ArgumentList "`"$LogPath`""
    })

    $form.Add_FormClosing({
        param($s, $e)
        if ($script:Dirty) {
            $ans = [Windows.Forms.MessageBox]::Show('Masz niezapisane zmiany. Zapisać przed zamknięciem?', $AppName, 'YesNoCancel', 'Question')
            if ($ans -eq 'Cancel') { $e.Cancel = $true; return }
            if ($ans -eq 'Yes' -and -not (& $saveAll)) { $e.Cancel = $true }
        }
    })

    $form.Controls.Add($grid)
    $form.Controls.Add($bar)
    $form.Controls.Add($status)

    & $fillGrid (Get-Stations)
    & $refreshTaskButton
    $script:Dirty = $false
    if ($grid.Rows.Count -eq 0) { $statusLabel.Text = "Lista jest pusta — kliknij 'Pobierz z Veyona'." }
    else { $statusLabel.Text = "Stanowisk na liście: $($grid.Rows.Count). Dane: $StationsFile" }

    [void]$form.ShowDialog()
}

# ============================================================================
#  Start
# ============================================================================

# Zadanie harmonogramu dziala jako SYSTEM - wtedy zawsze tylko wyszukiwanie w tle.
if ($Worker -or (Test-IsSystem)) {
    try { Invoke-Discovery } catch { exit 1 }
    exit 0
}

# Okno, instalacja i odinstalowanie wymagaja uprawnien administratora (plik hosts, Veyon, harmonogram).
if (-not (Test-Admin)) {
    $a = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSCommandPath`""
    if ($Install)   { $a += ' -Install' }
    if ($Uninstall) { $a += ' -Uninstall' }
    try { Start-Process powershell.exe -Verb RunAs -ArgumentList $a } catch {}
    exit
}

Add-Type -AssemblyName System.Windows.Forms

if ($Uninstall) {
    $ans = [Windows.Forms.MessageBox]::Show("Odinstalować '$AppName'?`n`nZostanie usunięte zadanie harmonogramu, skróty i wpisy programu z pliku hosts. Konfiguracja Veyona nie zostanie zmieniona.", $AppName, 'YesNo', 'Question')
    if ($ans -ne 'Yes') { exit }
    Unregister-DiscoveryTask
    Remove-Shortcuts
    Get-ChildItem $Dir -ErrorAction SilentlyContinue | Where-Object { $_.FullName -ne $BackupDir } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    $extra = ''
    if (Test-Path $BackupDir) { $extra = "`n`nKopie zapasowe konfiguracji Veyona zostały w:`n$BackupDir" }
    [Windows.Forms.MessageBox]::Show("Odinstalowano.$extra", $AppName, 'OK', 'Information') | Out-Null
    exit
}

try {
    if ($Install) {
        Copy-SelfToInstallDir
        New-Shortcuts
        Initialize-Stations
        Register-DiscoveryTask
        Write-Log "Zainstalowano wersje $AppVersion."
        try { Invoke-Discovery } catch {}
    } else {
        # Uruchomienie z innego miejsca przy zainstalowanym programie - odswiez kopie i zadanie.
        if (Test-TaskInstalled) { Register-DiscoveryTask }
        Initialize-Stations
    }
    Show-Gui
} catch {
    [Windows.Forms.MessageBox]::Show("Wystąpił błąd:`n`n$($_.Exception.Message)", $AppName, 'OK', 'Error') | Out-Null
}
