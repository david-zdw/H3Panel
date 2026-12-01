# fix_firewall.ps1 - allow inbound TCP 8000 (H3 API) and 8188 (ComfyUI) through Windows Firewall.
#
# Binding a service to 0.0.0.0 is not enough on Windows: inbound traffic on the EasyTier /
# WLAN adapters is dropped unless a firewall rule allows it.  Loopback (127.0.0.1) is never
# filtered, which is why "works locally, refused from the other machine" looks like a bind bug.
#
# Needs Administrator.  Double-click (or right-click -> Run with PowerShell) and accept the UAC
# prompt; the script re-launches itself elevated if it is not already.
#
#   .\fix_firewall.ps1            add/refresh the rules (Private + Public + Domain)
#   .\fix_firewall.ps1 -Status    show whether the rules exist
#   .\fix_firewall.ps1 -Remove    delete the rules
param(
    [switch]$Status,
    [switch]$Remove
)

$ErrorActionPreference = "Stop"
$RuleTag = "MiniMax H3 (ComfyUI 8188 + API 8000)"

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Show-Rules {
    Write-Host ""
    Write-Host "  firewall rules matching '$RuleTag':"
    $rules = Get-NetFirewallRule -Group $RuleTag -ErrorAction SilentlyContinue
    if (-not $rules) {
        Write-Host "    (none)  -> inbound 8000/8188 are blocked from other machines"
    } else {
        foreach ($r in $rules) {
            $pf = $r | Get-NetFirewallPortFilter
            Write-Host ("    {0}  {1}  {2}  {3}  enabled={4}" -f $r.DisplayName, $r.Direction, $r.Action, $pf.LocalPort, $r.Enabled)
        }
    }
    Write-Host ""
}

if ($Status) { Show-Rules; exit 0 }

if (-not (Test-Admin)) {
    Write-Host "[H3] not elevated - asking for Administrator (UAC) ..."
    $args = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"")
    if ($Remove) { $args += "-Remove" }
    try {
        Start-Process -FilePath "powershell.exe" -ArgumentList $args -Verb RunAs -Wait
    } catch {
        Write-Host "[H3] elevation cancelled - nothing changed." -ForegroundColor Yellow
        Write-Host "     Run it again from an Administrator PowerShell if you want the rules."
        exit 1
    }
    Show-Rules
    exit 0
}

if ($Remove) {
    Get-NetFirewallRule -Group $RuleTag -ErrorAction SilentlyContinue |
        ForEach-Object { Write-Host "removing: $($_.DisplayName)"; Remove-NetFirewallRule -Name $_.Name }
    Show-Rules
    exit 0
}

foreach ($port in 8000, 8188) {
    foreach ($proto in "TCP") {
        $name = "MiniMax H3 $proto $port (ComfyUI 8188 + API 8000)"
        Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
        New-NetFirewallRule -DisplayName $name -Direction Inbound -Action Allow -Protocol $proto `
            -LocalPort $port -Profile Any -Group $RuleTag -Description "MiniMax H3 local stack" | Out-Null
        Write-Host "[H3] allowed inbound $proto $port (all profiles)"
    }
}

Show-Rules
Write-Host "  done.  Remote clients can now use http://<this-machine-ip>:$8000"