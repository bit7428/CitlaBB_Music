<#
.SYNOPSIS
Sample the combined private working set of Windows processes and their live descendants.
.EXAMPLE
.\scripts\Measure-Memory.ps1 -RootProcessId 1200 -Scenario online |
    Export-Csv online.csv -NoTypeInformation
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][int[]] $RootProcessId,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Scenario,
    [ValidateRange(1, 3600)][int] $Samples = 15,
    [ValidateRange(1, 3600)][int] $IntervalSeconds = 2
)

$ErrorActionPreference = 'Stop'
$rootStarts = @{}
foreach ($root in $RootProcessId) {
    $rootStarts[$root] = (Get-Process -Id $root).StartTime
}

for ($sample = 0; $sample -lt $Samples; $sample++) {
    if ($sample -gt 0) { Start-Sleep -Seconds $IntervalSeconds }
    $rows = Get-CimInstance -ClassName Win32_PerfFormattedData_PerfProc_Process -Property IDProcess,CreatingProcessID,WorkingSetPrivate
    $processes = @{}
    $children = @{}
    foreach ($row in $rows) {
        $processId = [int]$row.IDProcess
        if ($processId -le 0) { continue }
        $processes[$processId] = $row
        $parent = [int]$row.CreatingProcessID
        if (-not $children.ContainsKey($parent)) {
            $children[$parent] = [Collections.Generic.List[int]]::new()
        }
        $children[$parent].Add($processId)
    }

    $pending = [Collections.Generic.Queue[int]]::new()
    foreach ($root in $RootProcessId) {
        if (-not $processes.ContainsKey($root) -or (Get-Process -Id $root).StartTime -ne $rootStarts[$root]) {
            throw "Root process $root exited or was replaced. Restart the measurement."
        }
        $pending.Enqueue($root)
    }

    $seen = [Collections.Generic.HashSet[int]]::new()
    [long]$bytes = 0
    while ($pending.Count -gt 0) {
        $processId = $pending.Dequeue()
        if (-not $seen.Add($processId)) { continue }
        $bytes += [long]$processes[$processId].WorkingSetPrivate
        foreach ($child in $children[$processId]) { $pending.Enqueue($child) }
    }
    [pscustomobject]@{
        Time = (Get-Date).ToString('o')
        Scenario = $Scenario
        RootProcessIds = $RootProcessId -join ','
        ProcessCount = $seen.Count
        PrivateWorkingSetBytes = $bytes
        MB = [Math]::Round($bytes / 1000000, 2)
        MiB = [Math]::Round($bytes / 1MB, 2)
    }
}
