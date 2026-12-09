$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') { throw 'Requires a disposable GitHub-hosted Windows runner' }
$package = Get-Item 'artifacts/development-v1.0.0/SoftcurseVaultCleaner_Setup_v1.0.0.exe'
$destination = Join-Path $env:RUNNER_TEMP ('Vault Install ' + [guid]::NewGuid())
$silent = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
# Interrupt a real extraction, then verify the same installer repairs the partial copy.
$arguments = "$silent /DIR=`"$destination`""
$partial = Start-Process $package.FullName -ArgumentList $arguments -PassThru
$deadline = [DateTime]::UtcNow.AddSeconds(90)
while (!(Get-ChildItem -LiteralPath $destination -Filter '*.dll' -ErrorAction SilentlyContinue)) {
    if ($partial.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Missed extraction interruption point' }
    Start-Sleep -Milliseconds 30
}
taskkill.exe /PID $partial.Id /T /F | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not interrupt installer tree' }
$partial.WaitForExit()
$setup = Start-Process $package.FullName -ArgumentList "$silent /DIR=`"$destination`"" -Wait -PassThru
if ($setup.ExitCode -ne 0) { throw "Installation failed with code $($setup.ExitCode)" }
foreach ($name in 'Win11 Auto-Clean.exe','Softcurse.PrivilegedMaintenanceHelper.exe','unins000.exe') {
  if (!(Test-Path -LiteralPath (Join-Path $destination $name) -PathType Leaf)) { throw "Missing installed file $name" }
}
$app = Join-Path $destination 'Win11 Auto-Clean.exe'
if ((Get-Item $app).VersionInfo.FileVersion -ne '1.0.0.0') { throw 'Installed app version mismatch' }
$baseline = (Get-FileHash $app).Hash
# Exercise repair of a damaged installed file in this disposable setup.
[IO.File]::WriteAllBytes($app, [byte[]](0))
$repair = Start-Process $package.FullName -ArgumentList $arguments -Wait -PassThru
if ($repair.ExitCode -ne 0 -or (Get-FileHash $app).Hash -ne $baseline) { throw 'Repair failed to restore app' }
# Force a missing browser runtime directory and verify WPF still opens.
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = Join-Path $destination 'missing-runtime'
$gui = Start-Process $app -WorkingDirectory $destination -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 250
        $gui.Refresh()
        if ($gui.HasExited) { throw 'App exited during startup' }
    } until ($gui.MainWindowHandle -ne 0 -or [DateTime]::UtcNow -gt $deadline)
    if ($gui.MainWindowHandle -eq 0 -or !$gui.Responding) { throw 'Main window unavailable' }
} finally {
    if (!$gui.HasExited) { $gui.Kill(); $gui.WaitForExit() }
    Remove-Item Env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER
}
$uninstall = Start-Process (Join-Path $destination 'unins000.exe') -ArgumentList $silent -Wait -PassThru
if ($uninstall.ExitCode -ne 0) { throw "Uninstall failed with code $($uninstall.ExitCode)" }
if (Test-Path -LiteralPath $destination) { throw 'Install directory remained after uninstall' }
