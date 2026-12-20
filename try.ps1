# Shares this desktop with a viewer on this same computer, until the viewer is closed. View-only.
param(
    [string]$Viewer = "$PSScriptRoot\src\Cra.Viewer\bin\Release\net10.0-windows\cra-view.exe",
    [int]$Port = 47800
)

$hostExe = "$PSScriptRoot\src\Cra.HostApp\bin\Release\net10.0-windows10.0.19041.0\cra-host.exe"
foreach ($exe in $hostExe, $Viewer) {
    if (-not (Test-Path -LiteralPath $exe)) { "Not built yet: $exe`nRun .\check.ps1 -NoWindows first."; exit 1 }
}

$info = [Diagnostics.ProcessStartInfo]::new($hostExe)
$info.ArgumentList.Add('--port'); $info.ArgumentList.Add("$Port")
$info.RedirectStandardOutput = $true
$info.CreateNoWindow = $true
$sharing = [Diagnostics.Process]::Start($info)
try {
    $token = $null
    while (-not $token -and $null -ne ($line = $sharing.StandardOutput.ReadLine())) {
        if ($line -match 'cra-view ([0-9A-F]{32}) ') { $token = $Matches[1] } else { $line }
    }
    if (-not $token) { "The host didn't start."; exit 1 }
    "Sharing. Close the viewer window to stop."
    (Start-Process -FilePath $Viewer -ArgumentList $token, $Port -PassThru).WaitForExit()
}
finally {
    if (-not $sharing.HasExited) { $sharing.Kill(); $sharing.WaitForExit() }
    "Stopped sharing."
}
