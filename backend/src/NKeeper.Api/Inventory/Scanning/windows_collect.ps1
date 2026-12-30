# NKeeper's internal scan of a Windows host from inside it: read-only local queries (WMI and the
# registry) that make one JSON document, the same shape as wmi_scan.py's. Nothing is installed or
# changed, and nothing on the network is probed. Two ways in (__MODE__):
#
#   rdp     NKeeper uploads this script to its redirected drive (\\tsclient\NKeeper) and starts it
#           from the Run box. The results go into the drive's Download folder (which hands them to
#           NKeeper); then the script deletes itself and signs out.
#   stdout  NKeeper logs in over SSH (OpenSSH for Windows) and sends this script to PowerShell's
#           stdin. The results are printed between "@@nkeeper-json" and "@@end" lines.
#
# __ID__ is replaced with the run's id. Windows PowerShell 2.0 and later (no ConvertTo-Json there).

$ErrorActionPreference = 'Stop'
$mode = '__MODE__'
$id = '__ID__'
$drive = '\\tsclient\NKeeper'
$download = Join-Path $drive 'Download'
$started = Get-Date

function Write-Drive([string]$name, [string]$text) {
    if (-not (Test-Path $download)) { [void](New-Item -ItemType Directory -Path $download -Force) }
    # One write and one close: the drive hands a file over when it is closed.
    [IO.File]::WriteAllText((Join-Path $download $name), $text, (New-Object Text.UTF8Encoding $false))
}

function ConvertTo-JsonText($value) {
    if ($null -eq $value) { return 'null' }
    if ($value -is [string] -or $value -is [char]) {
        $b = New-Object Text.StringBuilder
        [void]$b.Append('"')
        foreach ($c in ([string]$value).ToCharArray()) {
            $n = [int]$c
            if ($n -eq 34) { [void]$b.Append('\"') }
            elseif ($n -eq 92) { [void]$b.Append('\\') }
            elseif ($n -lt 32) { [void]$b.Append(('\u{0:x4}' -f $n)) }
            else { [void]$b.Append($c) }
        }
        [void]$b.Append('"')
        return $b.ToString()
    }
    if ($value -is [bool]) { if ($value) { return 'true' } else { return 'false' } }
    if ($value -is [byte] -or $value -is [int16] -or $value -is [uint16] -or $value -is [int32] -or $value -is [uint32] -or $value -is [int64] -or $value -is [uint64]) {
        return ([IFormattable]$value).ToString($null, [Globalization.CultureInfo]::InvariantCulture)
    }
    if ($value -is [Collections.IDictionary]) {
        $parts = @(foreach ($key in $value.Keys) { (ConvertTo-JsonText ([string]$key)) + ':' + (ConvertTo-JsonText $value[$key]) })
        return '{' + ($parts -join ',') + '}'
    }
    if ($value -is [Collections.IEnumerable]) {
        $parts = @(foreach ($item in $value) { ConvertTo-JsonText $item })
        return '[' + ($parts -join ',') + ']'
    }
    return ConvertTo-JsonText ([string]$value)
}

# A WMI query's rows, each as property name -> value (only the selected properties).
function Get-Rows([string]$namespace, [string]$query) {
    $rows = New-Object Collections.ArrayList
    foreach ($item in @(Get-WmiObject -Namespace $namespace -Query $query)) {
        $row = @{}
        foreach ($property in $item.Properties) { $row[$property.Name] = $property.Value }
        [void]$rows.Add($row)
    }
    return , $rows
}

# SQL Server's instances from its registry (read only): each name and its TCP settings.
function Get-SqlInstances {
    $machine = [Microsoft.Win32.Registry]::LocalMachine
    $root = 'SOFTWARE\Microsoft\Microsoft SQL Server'
    $instances = New-Object Collections.ArrayList
    $names = $machine.OpenSubKey("$root\Instance Names\SQL")
    if ($null -eq $names) { return , $instances }
    foreach ($name in $names.GetValueNames()) {
        $instanceId = [string]$names.GetValue($name)
        if (-not $instanceId) { continue }
        $tcp = $machine.OpenSubKey("$root\$instanceId\MSSQLServer\SuperSocketNetLib\Tcp")
        $all = $machine.OpenSubKey("$root\$instanceId\MSSQLServer\SuperSocketNetLib\Tcp\IPAll")
        [void]$instances.Add(@{
            name = $name
            enabled = $(if ($tcp) { $tcp.GetValue('Enabled') } else { $null })
            tcpPort = $(if ($all) { [string]$all.GetValue('TcpPort') } else { $null })
            dynamicPort = $(if ($all) { [string]$all.GetValue('TcpDynamicPorts') } else { $null })
        })
    }
    return , $instances
}

$ownSession = $true
if ($mode -eq 'rdp') {
    # Signing out ends this session. A session the account already had (RDP reconnects to it) may
    # hold someone's work, so that one is only disconnected.
    $sessionId = (Get-Process -Id $PID).SessionId
    $shell = @(Get-Process explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $sessionId } | Sort-Object StartTime)
    $ownSession = $shell.Count -eq 0 -or ($started - $shell[0].StartTime).TotalMinutes -lt 10
    Write-Drive "started-$id.txt" 'started'
}

try {
    $notes = New-Object Collections.ArrayList
    $result = @{}
    $result['system'] = Get-Rows 'root\cimv2' 'SELECT DNSHostName, Name, Manufacturer, Model, NumberOfLogicalProcessors, TotalPhysicalMemory FROM Win32_ComputerSystem'
    $result['os'] = Get-Rows 'root\cimv2' 'SELECT Caption, Version FROM Win32_OperatingSystem'
    $result['adapters'] = Get-Rows 'root\cimv2' 'SELECT InterfaceIndex, IPAddress, IPSubnet, DefaultIPGateway, MACAddress, Description FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE'
    # The adapters' own names ("Ethernet 2") and VLANs; needs Windows 8 / Server 2012 or later.
    try { $result['netAdapters'] = Get-Rows 'root\StandardCimv2' 'SELECT InterfaceIndex, Name, VlanID FROM MSFT_NetAdapter' } catch { $result['netAdapters'] = @() }
    # The neighbour (ARP) table Windows already has, for the default gateways' MAC addresses.
    try { $result['netNeighbors'] = Get-Rows 'root\StandardCimv2' 'SELECT InterfaceIndex, IPAddress, LinkLayerAddress FROM MSFT_NetNeighbor WHERE AddressFamily = 2' } catch { $result['netNeighbors'] = @() }
    $result['users'] = Get-Rows 'root\cimv2' 'SELECT Name, FullName, SID FROM Win32_UserAccount WHERE LocalAccount = TRUE AND Disabled = FALSE AND Lockout = FALSE'
    try { $result['bios'] = Get-Rows 'root\cimv2' 'SELECT SerialNumber FROM Win32_BIOS' } catch { $result['bios'] = @() }
    try { $result['memory'] = Get-Rows 'root\cimv2' 'SELECT Capacity FROM Win32_PhysicalMemory' } catch { $result['memory'] = @() }
    try {
        # State 2 is "Listen"; needs Windows 8 / Server 2012 or later.
        $result['ports'] = Get-Rows 'root\StandardCimv2' 'SELECT LocalAddress, LocalPort FROM MSFT_NetTCPConnection WHERE State = 2'
    } catch {
        [void]$notes.Add("The listening ports couldn't be read (this needs Windows 8 or Server 2012 or later).")
        $result['ports'] = @()
    }
    try { $result['sqlInstances'] = Get-SqlInstances } catch {
        [void]$notes.Add("SQL Server instances couldn't be read from the registry ($($_.Exception.Message)).")
        $result['sqlInstances'] = @()
    }
    if (-not $ownSession) {
        [void]$notes.Add('The account already had a session on this server, so NKeeper disconnected from it instead of signing out.')
    }
    $result['notes'] = $notes
    $json = ConvertTo-JsonText $result
} catch {
    $json = ConvertTo-JsonText @{ error = "The collection script failed on the server: $($_.Exception.Message)"; kind = 'error' }
}

if ($mode -ne 'rdp') {
    # Markers, so a profile's or the shell's own output around it doesn't matter.
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
    [Console]::Out.Write("`n@@nkeeper-json`n" + $json + "`n@@end`n")
    [Console]::Out.Flush()
    return
}

Write-Drive "results-$id.json" $json
Remove-Item -LiteralPath (Join-Path $drive "collect-$id.ps1") -Force -ErrorAction SilentlyContinue
# Give the drive time to hand the results over before the session (and the drive) goes away.
Start-Sleep -Seconds 5
if ($ownSession) { logoff.exe } else { tsdiscon.exe }
