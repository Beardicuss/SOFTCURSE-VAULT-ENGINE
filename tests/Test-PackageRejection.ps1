$ErrorActionPreference = 'Stop'
$scan = Join-Path $PSScriptRoot '../scripts/Test-PackageContents.ps1'
$root = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('vault-package-' + [guid]::NewGuid()))
try {
    foreach ($required in 'Win11 Auto-Clean.exe','Win11 Auto-Clean.dll','Softcurse.PrivilegedMaintenanceHelper.exe','vault.ico','LICENSE','NOTICE','PRIVACY.md','SECURITY.md') {
        New-Item -ItemType File -Path (Join-Path $root.FullName $required) | Out-Null
    }
    & $scan -Path $root.FullName
    foreach ($name in 'profile.DB','data.sqlite3','data.sqlite-wal','Cookies','History','cache.ldb','settings.json','EBWebView','IndexedDB') {
        $kind = if ($name -in 'EBWebView','IndexedDB') { 'Directory' } else { 'File' }
        $item = New-Item -ItemType $kind -Path (Join-Path $root.FullName $name)
        try {
            & $scan -Path $root.FullName
            throw "Scanner accepted $name"
        } catch {
            if ($_.Exception.Message -notlike 'Forbidden package content detected*') { throw }
        } finally { Remove-Item -LiteralPath $item.FullName }
    }
} finally {
    if ($root.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $root.Name -match '^vault-package-[0-9a-f-]{36}$') {
        Remove-Item -LiteralPath $root.FullName -Recurse
    }
}
