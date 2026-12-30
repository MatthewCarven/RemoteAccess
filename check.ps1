# Builds everything and runs every check. Logs go to TestResults\.
#   .\check.ps1              everything
#   .\check.ps1 -NoWindows   only what opens no windows at all
# The window checks open small test windows behind whatever is already on screen, and never take focus.
param([switch]$NoWindows)

$root = $PSScriptRoot
$logs = Join-Path $root 'TestResults'
New-Item -ItemType Directory -Force $logs | Out-Null
$win = 'bin\Release\net10.0-windows10.0.19041.0'
$failed = @()

Push-Location -LiteralPath $root                # so global.json picks the SDK
try { dotnet build "$root\RemoteAccess.slnx" -c Release -nologo *> "$logs\build.log"; $code = $LASTEXITCODE } finally { Pop-Location }
if ($code -ne 0) {
    Get-Content "$logs\build.log" | Where-Object { $_ -match 'error' } | Sort-Object -Unique | Select-Object -First 30
    "BUILD FAILED"; exit 1
}

# None of these depends much on timing or on the others, so they share the wait.
$tests = Start-ThreadJob { param($r, $l) dotnet test "$r\tests\Cra.Tests\Cra.Tests.csproj" -c Release --no-build --nologo --logger 'console;verbosity=normal' *> "$l\tests.log"; $LASTEXITCODE } -ArgumentList $root, $logs
$clip = Start-ThreadJob { param($r, $l, $w) & "$r\tools\ClipboardCheck\$w\ClipboardCheck.exe" *> "$l\clipboard.log"; $LASTEXITCODE } -ArgumentList $root, $logs, $win
$view = Start-ThreadJob { param($r, $l, $w) & "$r\tools\ClipboardCheck\$w\ClipboardCheck.exe" --run "`"$r\tools\ViewerCheck\bin\Release\net10.0-windows\ViewerCheck.exe`"" *> "$l\viewer.log"; $LASTEXITCODE } -ArgumentList $root, $logs, $win
$apart = Start-ThreadJob { param($r, $l, $w) & "$r\tools\ClipboardCheck\$w\ClipboardCheck.exe" --run "`"$r\tools\ViewerCheck\bin\Release\net10.0-windows\ViewerCheck.exe`"" separate *> "$l\separate.log"; $LASTEXITCODE } -ArgumentList $root, $logs, $win
$raise = Start-ThreadJob { param($r, $l, $w) & "$r\tools\ClipboardCheck\$w\ClipboardCheck.exe" --run "`"$r\tools\OrdersCheck\$w\OrdersCheck.exe`"" --raise *> "$l\raise.log"; $LASTEXITCODE } -ArgumentList $root, $logs, $win
$bench = Start-ThreadJob { param($r, $l) & "$r\tools\ByteBench\bin\Release\net10.0-windows\ByteBench.exe" *> "$l\bytes.log"; $LASTEXITCODE } -ArgumentList $root, $logs
if ((Receive-Job $tests -Wait) -ne 0) { $failed += 'unit tests' }
if ((Receive-Job $bench -Wait) -ne 0) { $failed += 'byte benchmark' }
if ((Receive-Job $clip -Wait) -ne 0) { $failed += 'clipboard' }
if ((Receive-Job $view -Wait) -ne 0) { $failed += 'viewer' }
if ((Receive-Job $apart -Wait) -ne 0) { $failed += 'separate windows' }
if ((Receive-Job $raise -Wait) -ne 0) { $failed += 'raising windows' }
"== Unit tests"
Get-Content "$logs\tests.log" | Where-Object { $_ -cmatch '^\s+Failed |Assert|Expected:|Actual:|Total tests|^\s+Passed:|^\s+Failed:' }
"`n== Clipboard, in a hidden window station of its own"
Get-Content "$logs\clipboard.log"
"`n== The viewer's window, in a hidden window station too"
Get-Content "$logs\viewer.log"
"`n== Separate windows, the same way"
Get-Content "$logs\separate.log"
"`n== Bringing covered windows to the top, the same way"
Get-Content "$logs\raise.log"
"`n== Bytes sent"
Get-Content "$logs\bytes.log"

# These use real windows and real time, so they run alone.
if (-not $NoWindows) {
    foreach ($tool in 'LiveCheck', 'HiddenWindowProbe') {
        & "$root\tools\$tool\$win\$tool.exe" *> "$logs\$tool.log"
        $code = $LASTEXITCODE
        "`n== $tool"
        Get-Content "$logs\$tool.log"
        if ($code -eq 3) { "SKIPPED: $tool needs a window on screen to hide behind" } elseif ($code -ne 0) { $failed += $tool }
    }
}

""
if ($failed) { "FAILED: $($failed -join ', ')"; exit 1 }
"ALL PASSED"
