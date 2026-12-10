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
$interruptedFiles = @{}
Get-ChildItem -LiteralPath $destination -File -Recurse -Force | ForEach-Object {
    $interruptedFiles[$_.FullName] = (Get-FileHash -LiteralPath $_.FullName).Hash
}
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
# Run a non-elevated probe under two independent local Windows profiles.
$probeRoot = Join-Path $env:PUBLIC ('VaultProbe-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $probeRoot | Out-Null
$probeScript = Join-Path $probeRoot 'probe.ps1'
@"
`$ErrorActionPreference = 'Stop'
`$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (([Security.Principal.WindowsPrincipal]`$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { exit 10 }
`$profileRoot = [Environment]::GetFolderPath('UserProfile')
if ((`$identity.Name.Split('\')[-1]) -ne `$args[0]) { exit 11 }
`$registered = (Get-ItemProperty ("HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + `$identity.User.Value)).ProfileImagePath
if (!`$registered -or `$profileRoot -ne `$registered) { exit 14 }
`$info = New-Object Diagnostics.ProcessStartInfo
`$info.FileName = '$app'
`$info.UseShellExecute = `$false
try { [Diagnostics.Process]::Start(`$info) | Out-Null; exit 12 }
catch { if (`$_.Exception.GetBaseException().NativeErrorCode -ne 740) { exit 13 } }
exit 0
"@ | Set-Content -LiteralPath $probeScript
foreach ($name in 'VaultTestUser1','VaultTestUser2') {
    $secret = ConvertTo-SecureString ([guid]::NewGuid().ToString() + 'aA!7') -AsPlainText -Force
    New-LocalUser -Name $name -Password $secret | Out-Null
    try {
        Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $name -ErrorAction SilentlyContinue
        $credential = [pscredential]::new(".\$name", $secret)
        $probe = Start-Process powershell.exe -Credential $credential -LoadUserProfile -WorkingDirectory $probeRoot -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$probeScript`" $name" -Wait -PassThru
        if ($probe.ExitCode -ne 0) { throw "Standard-user elevation check failed ($($probe.ExitCode))" }
    } finally { Remove-LocalUser -Name $name }
}
$registration = @(Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' |
    Where-Object { $_.DisplayName -like 'Softcurse Vault Cleaner*' -and $_.InstallLocation.TrimEnd('\') -eq $destination })
if ($registration.Count -ne 1) { throw "Expected one registered install, found $($registration.Count)" }
$registration = $registration[0]
$uninstaller = $registration.UninstallString.Trim('"')
if ((Split-Path $uninstaller) -ne $destination) { throw 'Unexpected registered uninstall location' }
# Custom installation directories may already contain unrelated user files.
$sentinels = @{}
foreach ($folder in 'logs','cache','temp') {
    $parent = New-Item -Path (Join-Path $destination $folder) -ItemType Directory -Force
    $sentinel = Join-Path $parent.FullName 'user-owned.txt'
    [IO.File]::WriteAllText($sentinel, [guid]::NewGuid().ToString())
    $sentinels[$sentinel] = (Get-FileHash -LiteralPath $sentinel).Hash
}
$log = Join-Path $env:RUNNER_TEMP 'vault-uninstall.log'
$uninstall = Start-Process $uninstaller -ArgumentList "$silent /LOG=`"$log`"" -Wait -PassThru
if (Test-Path $log) { Get-Content $log -Tail 15 }
if ($uninstall.ExitCode -ne 0) { throw "Uninstall failed with code $($uninstall.ExitCode)" }
if (Test-Path -LiteralPath $registration.PSPath) { throw 'Uninstall registration remained' }
foreach ($sentinel in $sentinels.Keys) {
    if ((Get-FileHash -LiteralPath $sentinel).Hash -ne $sentinels[$sentinel]) { throw "User file damaged: $sentinel" }
}
if (Test-Path -LiteralPath $destination) {
    foreach ($file in Get-ChildItem -LiteralPath $destination -File -Force -Recurse) {
        if ($sentinels.ContainsKey($file.FullName)) { continue }
        Write-Host "Residual file $($file.Name) ($($file.Length) bytes)"
        if ($file.Name -notmatch '^(unins[0-9]{3}\.(exe|dat)|is-[A-Z0-9]+\.tmp)$' -or
            $interruptedFiles[$file.FullName] -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Unexpected file after uninstall: $($file.FullName)"
        }
        Write-Warning "Interrupted setup left its original extraction file: $($file.Name)"
    }
}
# A fresh installation must also remove the directory completely.
$clean = Join-Path $env:RUNNER_TEMP ('VaultClean-' + [guid]::NewGuid())
$setup = Start-Process $package.FullName -ArgumentList "$silent /DIR=`"$clean`"" -Wait -PassThru
if ($setup.ExitCode -ne 0) { throw 'Fresh installation failed' }
$remove = Start-Process (Join-Path $clean 'unins000.exe') -ArgumentList $silent -Wait -PassThru
if ($remove.ExitCode -ne 0 -or (Test-Path -LiteralPath $clean)) { throw 'Fresh uninstall incomplete' }
