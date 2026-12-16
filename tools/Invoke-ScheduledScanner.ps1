#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $ExePath,
    [Parameter(Mandatory = $true)] [string] $LogDirectory,
    [string] $ScheduleRegisteredUtc,
    [string] $AtExchangeCsv = '04:15,16:15',
    [string] $ExchangeDaysCsv = '',
    [ValidatePattern('^([01][0-9]|2[0-3]):[0-5][0-9]$')] [string] $MorningStartExchange = '04:00',
    [ValidatePattern('^([01][0-9]|2[0-3]):[0-5][0-9]$')] [string] $MorningEndExchange = '12:00',
    [switch] $SkipMorningEvaluation
)

$ErrorActionPreference = 'Stop'
function Get-ScannerExchangeZone {
    try { return [TimeZoneInfo]::FindSystemTimeZoneById('Eastern Standard Time') }
    catch { return [TimeZoneInfo]::FindSystemTimeZoneById('America/New_York') }
}

function ConvertTo-ScannerExchangeTime {
    param([datetime] $UtcNow)
    return [TimeZoneInfo]::ConvertTimeFromUtc([datetime]::SpecifyKind($UtcNow, [DateTimeKind]::Utc), (Get-ScannerExchangeZone))
}

function Get-ScannerScheduleDecision {
    param([datetime] $UtcNow, [string[]] $AtExchange,
        [string] $MorningStartExchange = '04:00', [string] $MorningEndExchange = '12:00',
        [System.DayOfWeek[]] $DaysOfWeek = @(), [int] $GraceMinutes = 5)
    $now = ConvertTo-ScannerExchangeTime $UtcNow
    $start = [TimeSpan]::ParseExact($MorningStartExchange, 'hh\:mm', [Globalization.CultureInfo]::InvariantCulture)
    $end = [TimeSpan]::ParseExact($MorningEndExchange, 'hh\:mm', [Globalization.CultureInfo]::InvariantCulture)
    if ($start -ge $end) { throw 'MorningStartExchange must be earlier than MorningEndExchange.' }
    $due = $null
    if ($DaysOfWeek.Count -eq 0 -or $DaysOfWeek -contains $now.DayOfWeek) {
        foreach ($text in ($AtExchange | Sort-Object -Descending -Unique)) {
            if ($text -notmatch '^([01][0-9]|2[0-3]):[0-5][0-9]$') { throw "Invalid exchange time '$text'; use HH:mm." }
            $slot = $now.Date.Add([TimeSpan]::ParseExact($text, 'hh\:mm', [Globalization.CultureInfo]::InvariantCulture))
            if ($now -ge $slot -and $now -lt $slot.AddMinutes($GraceMinutes)) { $due = $slot; break }
        }
    }
    return [pscustomobject]@{
        ExchangeNow = $now
        SlotKey = $(if ($null -ne $due) { $due.ToString('yyyyMMdd-HHmm', [Globalization.CultureInfo]::InvariantCulture) } else { $null })
        EvaluateAfterScan = ($now.TimeOfDay -ge $start -and $now.TimeOfDay -lt $end)
    }
}

$scanLock = $null
$runLog = $null
function Write-RunStatus([string] $Message) {
    $line = '{0} [Wrapper] {1}{2}' -f [datetimeoffset]::UtcNow.ToString('O'), $Message, [Environment]::NewLine
    [IO.File]::AppendAllText($runLog, $line)
}

function Invoke-JournaledCommand([string] $Command) {
    $previousJournal = $env:IBSWINGTRADER_RUN_JOURNAL
    try {
        $env:IBSWINGTRADER_RUN_JOURNAL = $runLog
        $process = Start-Process -FilePath $scannerExe -ArgumentList $Command -WorkingDirectory $scannerDirectory -NoNewWindow -Wait -PassThru
        $exitCode = $process.ExitCode
        if ($null -eq $exitCode) { throw "$Command did not return an exit code." }
        $status = if ($exitCode -eq 0) { 'Succeeded' } else { 'Failed' }
        Write-RunStatus "Event=Completed; Status=$status; ExitCode=$exitCode"
        return $exitCode
    } finally {
        $env:IBSWINGTRADER_RUN_JOURNAL = $previousJournal
    }
}

try {
    # Use invocation ET even if the scan later crosses midnight or a DST boundary.
    $invokedAtUtc = (Get-Date).ToUniversalTime()
    $exchangeDays = @(if ($ExchangeDaysCsv) { $ExchangeDaysCsv.Split(',') | ForEach-Object { [System.DayOfWeek]$_ } })
    $decision = Get-ScannerScheduleDecision -UtcNow $invokedAtUtc -AtExchange ($AtExchangeCsv.Split(',')) -DaysOfWeek $exchangeDays -MorningStartExchange $MorningStartExchange -MorningEndExchange $MorningEndExchange
    if (-not $decision.SlotKey) { Write-Verbose 'Skipped: not a scheduled America/New_York slot.'; exit 0 }
    $evaluateAfterScan = (-not $SkipMorningEvaluation.IsPresent) -and $decision.EvaluateAfterScan
    $resolvedLogs = [IO.Path]::GetFullPath($LogDirectory)
    [IO.Directory]::CreateDirectory($resolvedLogs) | Out-Null
    $chainId = [guid]::NewGuid().ToString('N')
    $runPrefix = Join-Path $resolvedLogs ('run-{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $chainId)
    $runLog = "$runPrefix.scan.log"
    Write-RunStatus "Event=Attempt; Command=get-candidates; Source=Scheduled; RunId=$chainId-scan; Slot=$($decision.SlotKey); ExchangeTime=$($decision.ExchangeNow.ToString('O')); TimeZone=America/New_York; WindowsTimeZone=$([TimeZoneInfo]::Local.Id); Executable=$ExePath; EvaluateAfterScan=$evaluateAfterScan; MorningWindow=$MorningStartExchange-$MorningEndExchange"

    $scannerExe = (Resolve-Path -LiteralPath $ExePath).ProviderPath
    $scannerDirectory = Split-Path -Parent $scannerExe
    if (-not (Test-Path -LiteralPath (Join-Path $scannerDirectory 'agentsettings.json') -PathType Leaf)) {
        throw "agentsettings.json not found beside $scannerExe"
    }
    try {
        # Shared file handle protects scheduled runners, including differently named tasks.
        $scanLock = [IO.File]::Open((Join-Path $resolvedLogs 'scanner.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        Write-RunStatus 'Event=Skipped; Reason=Another scheduled scanner wrapper holds the lock.'
        exit 0
    }
    $processName = [IO.Path]::GetFileNameWithoutExtension($scannerExe)
    $existing = @(Get-Process -Name $processName -ErrorAction SilentlyContinue)
    if ($existing.Count -gt 0) {
        Write-RunStatus "Event=Skipped; Reason=$processName is already running (process IDs: $($existing.Id -join ', '))."
        exit 0
    }
    $claimsDirectory = Join-Path $resolvedLogs 'exchange-slots'
    [IO.Directory]::CreateDirectory($claimsDirectory) | Out-Null
    $claimPath = Join-Path $claimsDirectory ($decision.SlotKey + '.claimed')
    if ([IO.File]::Exists($claimPath)) { Write-RunStatus 'Event=Skipped; Reason=This exchange slot was already claimed.'; exit 0 }
    # Claim under the shared lock before process start; failures do not auto-retry.
    $claim = [IO.File]::Open($claimPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $claim.Dispose()
    $scannerExitCode = Invoke-JournaledCommand 'get-candidates'
    if ($scannerExitCode -ne 0) {
        Write-RunStatus 'Event=EvaluationSkipped; Reason=Scanner failed.'
        exit $scannerExitCode
    }
    if ($evaluateAfterScan) {
        # Keep the wrapper lock through both commands.
        $runLog = "$runPrefix.evaluation.log"
        Write-RunStatus "Event=Attempt; Command=evaluate-candidates; Source=Scheduled; RunId=$chainId-evaluation; ScanRunId=$chainId-scan; Slot=$($decision.SlotKey)"
        $evaluationExitCode = Invoke-JournaledCommand 'evaluate-candidates'
        exit $evaluationExitCode
    }
    Write-RunStatus 'Event=EvaluationSkipped; Reason=Invocation is outside the morning window or evaluation is disabled.'
    exit 0
} catch {
    $failure = $_.Exception.Message
    if ($runLog) {
        try {
            $reason = $failure -replace '\r?\n', ' '
            Write-RunStatus "Event=WrapperFailed; Status=Failed; ExitCode=1; Reason=$reason"
        } catch { }
    }
    [Console]::Error.WriteLine("Scheduled scanner failed: $failure")
    exit 1
} finally {
    if ($null -ne $scanLock) { $scanLock.Dispose() }
}
