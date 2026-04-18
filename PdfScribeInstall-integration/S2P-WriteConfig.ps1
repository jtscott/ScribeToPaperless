#
# S2P-WriteConfig.ps1
#
# Invoked by the MSI as a deferred custom action to write a machine-wide
# config.json. Runs elevated (LocalSystem) so it can write to ProgramData.
#
# Usage (from WiX CAQuietExec):
#   powershell.exe -ExecutionPolicy Bypass -File S2P-WriteConfig.ps1 -Url "<u>" -Token "<t>"
#
# Behaviour:
# - If -Url or -Token is blank, writes nothing and exits 0.
# - Otherwise writes %ProgramData%\ScribeToPaperless\config.json with the two values.
# - Per-user config (%APPDATA%) always wins over machine-wide, so any user who
#   later runs `ScribeToPaperless.exe --configure` can override these values.
#

param(
    [string]$Url   = "",
    [string]$Token = ""
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Url) -or [string]::IsNullOrWhiteSpace($Token)) {
    # User left the dialog blank. That's a valid choice. Exit clean.
    exit 0
}

$targetDir = Join-Path $env:ProgramData 'ScribeToPaperless'
$targetFile = Join-Path $targetDir 'config.json'

New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

# Build JSON by hand (no need for ConvertTo-Json's overhead for two keys).
$escape = {
    param($s)
    ($s -replace '\\','\\') -replace '"','\"'
}

$json = @"
{
  "url": "$(& $escape $Url)",
  "token": "$(& $escape $Token)"
}
"@

Set-Content -Path $targetFile -Value $json -Encoding UTF8 -Force

# Tighten permissions — this file contains a token.
# Allow SYSTEM and Administrators full control; remove inherited user ACEs.
try {
    $acl = Get-Acl $targetFile
    $acl.SetAccessRuleProtection($true, $false)
    $sysRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        'NT AUTHORITY\SYSTEM', 'FullControl', 'Allow')
    $admRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        'BUILTIN\Administrators', 'FullControl', 'Allow')
    # Grant Users read-only — they need to read the machine config at print time.
    $usrRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        'BUILTIN\Users', 'Read', 'Allow')
    $acl.SetAccessRule($sysRule)
    $acl.SetAccessRule($admRule)
    $acl.SetAccessRule($usrRule)
    Set-Acl $targetFile $acl
} catch {
    # ACL tightening is best-effort. The file itself is in place; don't fail
    # the install over permissions.
}

exit 0
