param([Parameter(Mandatory)][string]$Lab)
$ErrorActionPreference = 'Stop'
$file = (Resolve-Path -LiteralPath (Join-Path $Lab 'bin/Archive-ForwardedEvents-test.evtx')).Path
if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne '098a5130841df80a01b0343ca24d4a63a9c5f8423b346e3c0b94eda1e41da6ce') {
    throw 'Unexpected EVTX fixture'
}
$query = [System.Diagnostics.Eventing.Reader.EventLogQuery]::new(
    $file, [System.Diagnostics.Eventing.Reader.PathType]::FilePath)
$reader = [System.Diagnostics.Eventing.Reader.EventLogReader]::new($query)
$counts = @{}
$n = 0
$min = [long]::MaxValue
$max = 0L
try {
    while ($null -ne ($record = $reader.ReadEvent())) {
        try {
            $n++
            $counts[[string]$record.Id]++
            $tick = $record.TimeCreated.ToUniversalTime().Ticks
            $min = [Math]::Min($min, $tick)
            $max = [Math]::Max($max, $tick)
        } finally {
            $record.Dispose()
        }
    }
} finally {
    $reader.Dispose()
}
if ($n -eq 0) { throw 'Empty fixture' }
@{count=$n; ids=$counts; first=$min; last=$max} | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $Lab 'reference.json') -Encoding utf8
Write-Output "$n events $($counts.Count) IDs"
