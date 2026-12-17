#Requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$runner = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\tools\Invoke-ScheduledScanner.ps1'))
$register = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\tools\Register-ScannerSchedule.ps1'))
foreach ($script in @($register, $runner)) {
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) { throw ($errors | Out-String) }
    # Import only pure production function definitions; no registration or runner body.
    $functions = $ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -in @('Get-ScannerExchangeZone','ConvertTo-ScannerExchangeTime','ConvertTo-ScannerExchangeStamp','Get-ScannerUtcTriggerTimes','Get-ScannerScheduleDecision')
    }, $true)
    foreach ($definition in $functions) { . ([scriptblock]::Create($definition.Extent.Text)) }
}
function Utc([string]$Text) { [datetime]::SpecifyKind([datetime]::ParseExact($Text,'yyyy-MM-dd HH:mm',[Globalization.CultureInfo]::InvariantCulture),[DateTimeKind]::Utc) }
$utcSlots = @((Get-ScannerUtcTriggerTimes -AtExchange @('04:15','16:15') -Year 2026) | ForEach-Object { $_.ToString('hh\:mm') }) -join ','
if ($utcSlots -ne '08:15,09:15,20:15,21:15') { throw "Unexpected UTC trigger candidates: $utcSlots" }
foreach ($case in @(
    @{ At='2026-06-15 08:15'; Expected='20260615-0415' },
    @{ At='2026-11-04 09:15'; Expected='20261104-0415' },
    @{ At='2026-03-09 08:15'; Expected='20260309-0415' },
    @{ At='2026-10-26 08:15'; Expected='20261026-0415' },
    @{ At='2026-11-02 09:15'; Expected='20261102-0415' },
    @{ At='2026-11-04 08:15'; Expected=$null },
    @{ At='2026-06-15 09:15'; Expected=$null },
    @{ At='2026-11-04 21:15'; Expected='20261104-1615' },
    @{ At='2026-11-04 09:19'; Expected='20261104-0415' },
    @{ At='2026-11-04 09:20'; Expected=$null }
)) {
    $decision = Get-ScannerScheduleDecision -UtcNow (Utc $case.At) -AtExchange @('04:15','16:15')
    if ($decision.SlotKey -ne $case.Expected) { throw "Exchange slot mismatch for $($case.At): $($decision.SlotKey)" }
}
$weekdays = @([DayOfWeek]::Monday,[DayOfWeek]::Tuesday,[DayOfWeek]::Wednesday,[DayOfWeek]::Thursday,[DayOfWeek]::Friday)
if ((Get-ScannerScheduleDecision -UtcNow (Utc '2026-11-07 09:15') -AtExchange @('04:15') -DaysOfWeek $weekdays).SlotKey) { throw 'Exchange Saturday passed weekday gate.' }
if ((Get-ScannerScheduleDecision -UtcNow (Utc '2026-11-07 04:30') -AtExchange @('23:30') -DaysOfWeek $weekdays).SlotKey -ne '20261106-2330') { throw 'Friday ET was lost because UTC/local calendar date is Saturday.' }
# Converting the same instant through different host zones must not change ET eligibility.
foreach ($id in @('FLE Standard Time','Pacific Standard Time','UTC')) {
    $instant = Utc '2026-11-04 09:15'
    $localView = [TimeZoneInfo]::ConvertTimeFromUtc($instant,[TimeZoneInfo]::FindSystemTimeZoneById($id))
    $roundTrip = [TimeZoneInfo]::ConvertTimeToUtc($localView,[TimeZoneInfo]::FindSystemTimeZoneById($id))
    if ((Get-ScannerScheduleDecision -UtcNow $roundTrip -AtExchange @('04:15')).SlotKey -ne '20261104-0415') { throw "Host-zone drift: $id" }
}
foreach ($case in @(
    @{ Utc='2026-01-21 01:15'; Exchange='2026-01-20 20:15 -05:00' },
    @{ Utc='2026-07-21 00:15'; Exchange='2026-07-20 20:15 -04:00' },
    @{ Utc='2026-11-01 05:30'; Exchange='2026-11-01 01:30 -04:00' },
    @{ Utc='2026-11-01 06:30'; Exchange='2026-11-01 01:30 -05:00' }
)) {
    $time = ConvertTo-ScannerExchangeStamp ([datetimeoffset](Utc $case.Utc))
    if ($time.ToString('yyyy-MM-dd HH:mm zzz') -ne $case.Exchange) {
        throw "Unexpected exchange stamp for $($case.Utc): $time"
    }
}

function Assert-WrapperStamps([string] $Journal) {
    $wrapperRows = @(Get-Content -LiteralPath $Journal | Where-Object { $_ -match '^[^ ]+ \[Wrapper\] ' })
    if ($wrapperRows.Count -eq 0) { throw "No wrapper event in $Journal" }
    foreach ($row in $wrapperRows) {
        if ($row -notmatch '^(?<Time>[^ ]+-(04|05):00) ') { throw "Missing exchange offset: $row" }
        $stamp = [datetimeoffset]::Parse($Matches.Time, [Globalization.CultureInfo]::InvariantCulture)
        $expected = ConvertTo-ScannerExchangeStamp $stamp
        if (-not $stamp.EqualsExact($expected)) { throw "Wrapper event is not in exchange time: $row" }
    }
}

$directory = Join-Path ([IO.Path]::GetTempPath()) ('scheduled-scanner-checks-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($directory) | Out-Null
try {
    $bootstrap = Join-Path $directory 'bootstrap.ps1'
    @'
param($Runner, $Root, $At, [int]$ScanExit, [int]$EvaluationExit, [int]$CrossMidnight, [int]$DisableEvaluation,
    [string]$ManualCommand, [switch]$HoldLock)
$ErrorActionPreference = 'Stop'
$global:scannerTestClock = [datetime]::SpecifyKind([datetime]::ParseExact($At, 'yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture),[DateTimeKind]::Utc)
$global:scannerTestScanResult = $ScanExit
$global:scannerTestEvaluationResult = $EvaluationExit
$global:scannerTestCrossesMidnight = $CrossMidnight
$global:scannerTestCallsFile = Join-Path $Root 'calls.txt'
$logs = Join-Path $Root 'logs'
$global:scannerTestLockFile = Join-Path $logs 'scanner.lock'
function Get-Date {
    param([string]$Format)
    if ($Format) { return $global:scannerTestClock.ToString($Format) }
    return $global:scannerTestClock
}
function Get-Process { param($Name, $ErrorAction) return @() }
function Start-Process {
    param($FilePath, $ArgumentList, $WorkingDirectory, [switch]$NoNewWindow, [switch]$Wait,
        [switch]$PassThru, $RedirectStandardOutput, $RedirectStandardError)
    if ($RedirectStandardOutput -or $RedirectStandardError) { throw 'Launcher redirected a console stream to a separate file.' }
    try {
        $unexpected = [IO.File]::Open($global:scannerTestLockFile, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $unexpected.Dispose()
        throw "$ArgumentList started without the shared lock."
    } catch [IO.IOException] {
        if (($_.Exception.GetBaseException().HResult -band 0xFFFF) -notin @(32, 33)) { throw }
    }
    Add-Content -LiteralPath $global:scannerTestCallsFile -Value $ArgumentList
    $journal = $env:IBSWINGTRADER_RUN_JOURNAL
    if (-not (Test-Path -LiteralPath $journal -PathType Leaf)) { throw 'Missing journal before command start.' }
    Add-Content -LiteralPath $journal -Value @(
        '2026-11-04T04:15:00.0000000-05:00 [CLI] Event=Started; ProcessId=1234',
        '2026-11-04T09:15:00.0000000+00:00 [Console] Mock output'
    )
    if ($ArgumentList -eq 'get-candidates') {
        if ($global:scannerTestCrossesMidnight) { $global:scannerTestClock = $global:scannerTestClock.Date.AddDays(1).AddHours(5.5) }
        return [pscustomobject]@{ ExitCode = $global:scannerTestScanResult }
    }
    return [pscustomobject]@{ ExitCode = $global:scannerTestEvaluationResult }
}
$exe = Join-Path $Root 'mock-scanner.exe'
[IO.File]::WriteAllText($exe, '')
[IO.File]::WriteAllText((Join-Path $Root 'agentsettings.json'), '{}')
$arguments = @{ ExePath = $exe; LogDirectory = $logs; SkipMorningEvaluation = [bool]$DisableEvaluation }
if ($ManualCommand) {
    $journal = Join-Path $Root 'run-manual.log'
    [IO.File]::WriteAllText($journal, "2026-11-04T04:15:00.0000000-05:00 [Wrapper] Event=Attempt; Command=$ManualCommand; Source=Manual; RunId=mock-manual`r`n")
    $arguments.ManualCommand = $ManualCommand
    $arguments.ManualJournalPath = $journal
}
$lock = $null
try {
    if ($HoldLock) {
        [IO.Directory]::CreateDirectory($logs) | Out-Null
        $lock = [IO.File]::Open($global:scannerTestLockFile, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }
    & $Runner @arguments
    exit $LASTEXITCODE
} finally {
    if ($lock) { $lock.Dispose() }
}
'@ | Set-Content -LiteralPath $bootstrap -Encoding UTF8
    $powershellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $cases = @(
        @{ Name='summer-morning'; At='2026-06-15 08:15'; Scan=0; Evaluation=0; Cross=0; Disable=0; Expected=0; Calls='get-candidates,evaluate-candidates' },
        @{ Name='winter-morning'; At='2026-11-04 09:15'; Scan=0; Evaluation=0; Cross=0; Disable=0; Expected=0; Calls='get-candidates,evaluate-candidates' },
        @{ Name='evening'; At='2026-11-04 21:15'; Scan=0; Evaluation=0; Cross=0; Disable=0; Expected=0; Calls='get-candidates' },
        @{ Name='midnight'; At='2026-11-04 21:15'; Scan=0; Evaluation=0; Cross=1; Disable=0; Expected=0; Calls='get-candidates' },
        @{ Name='scan-failure'; At='2026-11-04 09:15'; Scan=7; Evaluation=0; Cross=0; Disable=0; Expected=7; Calls='get-candidates' },
        @{ Name='evaluation-failure'; At='2026-11-04 09:15'; Scan=0; Evaluation=9; Cross=0; Disable=0; Expected=9; Calls='get-candidates,evaluate-candidates' },
        @{ Name='disabled'; At='2026-11-04 09:15'; Scan=0; Evaluation=0; Cross=0; Disable=1; Expected=0; Calls='get-candidates' },
        @{ Name='wrong-utc-candidate'; At='2026-11-04 08:15'; Scan=0; Evaluation=0; Cross=0; Disable=0; Expected=0; Calls='' }
    )
    foreach ($case in $cases) {
        $root = Join-Path $directory $case.Name
        [IO.Directory]::CreateDirectory($root) | Out-Null
        $invoke = @('-NoProfile','-NonInteractive','-File',$bootstrap,'-Runner',$runner,'-Root',$root,'-At',$case.At,'-ScanExit',$case.Scan,'-EvaluationExit',$case.Evaluation,'-CrossMidnight',$case.Cross,'-DisableEvaluation',$case.Disable)
        & $powershellExe @invoke
        if ($LASTEXITCODE -ne $case.Expected) { throw "$($case.Name): expected exit $($case.Expected), got $LASTEXITCODE" }
        $callsPath = Join-Path $root 'calls.txt'
        $calls = $(if (Test-Path -LiteralPath $callsPath) { (Get-Content -LiteralPath $callsPath) -join ',' } else { '' })
        if ($calls -ne $case.Calls) { throw "$($case.Name): unexpected command sequence $calls" }
        $journals = @(Get-ChildItem -LiteralPath (Join-Path $root 'logs') -File -Filter '*.log' -ErrorAction SilentlyContinue)
        $commands = @($case.Calls.Split(',') | Where-Object { $_ })
        if ($journals.Count -ne $commands.Count) { throw "$($case.Name): expected one journal per command." }
        foreach ($journalFile in $journals) {
            Assert-WrapperStamps $journalFile.FullName
            $exchange = ConvertTo-ScannerExchangeStamp ([datetimeoffset](Utc $case.At))
            $prefix = 'run-' + $exchange.ToString('yyyyMMdd-HHmmss') + '-'
            if (-not $journalFile.Name.StartsWith($prefix)) {
                throw "$($case.Name): scheduled journal filename does not use exchange time."
            }
        }
        foreach ($command in $commands) {
            $matching = @($journals | Where-Object {
                (Get-Content -LiteralPath $_.FullName -TotalCount 1) -like "*Command=$command; Source=Scheduled;*"
            })
            if ($matching.Count -ne 1) { throw "$($case.Name): missing journal for $command." }
            $content = Get-Content -LiteralPath $matching[0].FullName -Raw
            $expectedCode = if ($command -eq 'get-candidates') { $case.Scan } else { $case.Evaluation }
            if ($content -notmatch "(?s)Event=Attempt;.*Event=Started;.*\[Console\] Mock output.*Event=Completed;[^\r\n]*ExitCode=$expectedCode\b") {
                throw "$($case.Name): incomplete or unordered journal for $command."
            }
        }
        if ($case.Name -eq 'winter-morning') {
            & $powershellExe @invoke
            $repeatCalls = (Get-Content -LiteralPath $callsPath) -join ','
            if ($LASTEXITCODE -ne 0 -or $repeatCalls -ne $case.Calls) { throw 'Duplicate exchange slot launched a second scan.' }
            $skipped = @(Get-ChildItem -LiteralPath (Join-Path $root 'logs') -File -Filter '*.scan.log' |
                Where-Object { (Get-Content -LiteralPath $_.FullName -Raw) -match 'Event=Skipped; Reason=This exchange slot was already claimed' })
            if ($skipped.Count -ne 1 -or (Get-Content -LiteralPath $skipped[0].FullName -Raw) -match 'Event=Started') {
                throw 'Duplicate slot must have a skip record without a command start.'
            }
        }
    }
    foreach ($case in @(
        @{ Name='manual-scan'; At='2026-11-04 09:15'; Command='get-candidates'; Evaluation=0; Expected=0; Busy=$false },
        @{ Name='manual-evaluation'; At='2026-11-04 23:30'; Command='evaluate-candidates'; Evaluation=9; Expected=9; Busy=$false },
        @{ Name='manual-during-scheduled-chain'; At='2026-11-04 09:15'; Command='evaluate-candidates'; Evaluation=0; Expected=0; Busy=$true }
    )) {
        $root = Join-Path $directory $case.Name
        [IO.Directory]::CreateDirectory($root) | Out-Null
        $invoke = @('-NoProfile','-NonInteractive','-File',$bootstrap,'-Runner',$runner,'-Root',$root,'-At',$case.At,
            '-ScanExit',0,'-EvaluationExit',$case.Evaluation,'-CrossMidnight',0,'-DisableEvaluation',0,'-ManualCommand',$case.Command)
        if ($case.Busy) { $invoke += '-HoldLock' }
        & $powershellExe @invoke
        if ($LASTEXITCODE -ne $case.Expected) { throw "$($case.Name): unexpected exit code $LASTEXITCODE." }
        $manualPath = Join-Path $root 'run-manual.log'
        # The attempt is created by the caller. The wrapper owns subsequent events.
        $journal = Get-Content -LiteralPath $manualPath -Raw
        Assert-WrapperStamps $manualPath
        $callsFile = Join-Path $root 'calls.txt'
        if ($case.Busy) {
            if ((Test-Path -LiteralPath $callsFile) -or $journal -notmatch 'Event=Skipped; Reason=Another scanner run holds the shared lock') {
                throw 'Manual command started or lacked a skip record while the scheduled chain held the lock.'
            }
        } elseif (((Get-Content -LiteralPath $callsFile) -join ',') -ne $case.Command -or
            $journal -notmatch "(?s)Source=Manual;.*Event=Started;.*Event=Completed;[^\r\n]*ExitCode=$($case.Expected)\b") {
            throw "$($case.Name): manual command did not run alone or complete in its journal."
        }
        if (Test-Path -LiteralPath (Join-Path $root 'logs\exchange-slots')) {
            throw "$($case.Name): a manual command claimed a scheduled slot."
        }
    }

    # Exercise the terminal's registrar arguments with task cmdlets replaced in this scope.
    & {
        $global:ibstMockRegistration = $null
        $global:ibstMockDisabled = $null
        function New-ScheduledTaskTrigger { param([switch]$Daily, [datetime]$At) [pscustomobject]@{ StartBoundary = '' } }
        function New-ScheduledTaskAction {
            param($Execute, $Argument, $WorkingDirectory)
            [pscustomobject]@{ Execute = $Execute; Argument = $Argument; WorkingDirectory = $WorkingDirectory }
        }
        function New-ScheduledTaskPrincipal { param($UserId, $LogonType, $RunLevel) return $UserId }
        function New-ScheduledTaskSettingsSet {
            param($MultipleInstances, $ExecutionTimeLimit, [switch]$AllowStartIfOnBatteries,
                [switch]$DontStopIfGoingOnBatteries, [switch]$WakeToRun)
            [pscustomobject]@{ WakeToRun = $WakeToRun.IsPresent }
        }
        function Register-ScheduledTask {
            param($TaskName, $Action, $Trigger, $Principal, $Settings, $Description, [switch]$Force)
            $global:ibstMockRegistration = @{ Name = $TaskName; Action = $Action; Trigger = $Trigger; Settings = $Settings }
        }
        function Get-ScheduledTaskInfo { param($TaskName, $ErrorAction) }
        function Disable-ScheduledTask { param($TaskName, $TaskPath) $global:ibstMockDisabled = "$TaskPath$TaskName" }
        $fake = Join-Path $directory 'ibst-test-mock-only'
        [IO.Directory]::CreateDirectory($fake) | Out-Null
        $exe = Join-Path $fake 'IbSwingTrader.exe'
        [IO.File]::WriteAllText($exe, '')
        [IO.File]::WriteAllText((Join-Path $fake 'agentsettings.json'), '{}')
        $name = "IbSwingTrader-Mocked-$([guid]::NewGuid().ToString('N'))"
        $arguments = @{
            TaskName = $name; ExePath = $exe; LogDirectory = (Join-Path $fake 'logs')
            AtExchangeCsv = '04:30,16:30'; ExchangeDaysCsv = 'Monday,Friday'; WakeComputer = $true
            MorningStartExchange = '04:20'; MorningEndExchange = '09:30'; SkipMorningEvaluation = $true
        }
        & $register @arguments | Out-Null
        if ($global:ibstMockRegistration.Name -ne $name -or $global:ibstMockRegistration.Trigger.Count -ne 4 -or
            -not $global:ibstMockRegistration.Settings.WakeToRun) {
            throw "Unexpected mock registration: name=$($global:ibstMockRegistration.Name), triggers=$($global:ibstMockRegistration.Trigger.Count), wake=$($global:ibstMockRegistration.Settings.WakeToRun)."
        }
        $action = $global:ibstMockRegistration.Action.Argument
        foreach ($expected in @('-AtExchangeCsv "04:30,16:30"', '-ExchangeDaysCsv "Monday,Friday"',
            '-MorningStartExchange "04:20"', '-MorningEndExchange "09:30"', '-SkipMorningEvaluation',
            '-ScheduleRegisteredUtc ')) {
            if (-not $action.Contains($expected)) { throw "Missing registrar argument: $expected" }
        }
        & $register -TaskName $name -DisableSchedule -WhatIf | Out-Null
        if ($global:ibstMockDisabled) { throw 'WhatIf must leave the Windows task enabled.' }
        & $register -TaskName $name -DisableSchedule | Out-Null
        if ($global:ibstMockDisabled -ne ('\' + $name)) { throw 'Removing all slots must disable only the requested task.' }
    }
    Write-Host 'Passed exchange-time/DST decisions and journal stamps, UTC trigger candidates, host-zone independence, 8 mocked runner scenarios, manual commands, shared-lock exclusion, slot deduplication, mocked registration/disable, and PowerShell syntax checks.'
} finally {
    Remove-Item -LiteralPath $directory -Recurse -Force
}
