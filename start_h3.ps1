# start_h3.ps1 - one-click start/stop for ComfyUI + MiniMax-H3-Image OpenAI API
# Works both in the portable package layout and in the dev layout:
#   <base>\ComfyUI_windows_portable   <base>\models   <base>\api_server.py   <base>\workflows
#
#   start_h3.ps1                 start ComfyUI + API (idempotent), no browser - services stay in the background
#   start_h3.ps1 -OpenBrowser    also open the ComfyUI web UI (opt-in; the panel opens it on demand)
#   start_h3.ps1 -Restart        stop then start
#   start_h3.ps1 -Stop           stop both services
#   start_h3.ps1 -Status         show what is running
#   start_h3.ps1 -Portable PATH  point at another ComfyUI_windows_portable
#
# ComfyUI is always launched headless: its console window is hidden, --disable-auto-launch keeps it
# from opening a browser tab, and stdout/stderr go to logs\comfyui.*.log.  The services survive this
# script (and the panel) exiting, so they keep running in the background.
param(
    [switch]$Stop,
    [switch]$Restart,
    [switch]$OpenBrowser,
    [switch]$NoBrowser,          # kept for old shortcuts; no browser is now the default
    [switch]$Status,
    [switch]$Show,
    [string]$Portable = ""
)

$ErrorActionPreference = "Continue"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

function Find-Portable([string]$hint) {
    $cands = New-Object System.Collections.Generic.List[string]
    if ($hint -ne "") { $cands.Add($hint) }
    $cands.Add((Join-Path $ScriptDir "ComfyUI_windows_portable"))
    $cands.Add((Join-Path $ScriptDir "..\ComfyUI_windows_portable"))
    $cands.Add("F:\ComfyUI\ComfyUI_windows_portable")
    foreach ($c in $cands) {
        if (Test-Path (Join-Path $c "ComfyUI\main.py")) { return (Resolve-Path $c).Path }
    }
    return $null
}

$Root = Find-Portable $Portable
if ($null -eq $Root) {
    Write-Host "[H3] ComfyUI_windows_portable not found." -ForegroundColor Red
    Write-Host "     Put this script next to the ComfyUI_windows_portable folder," 
    Write-Host "     or run: start_h3.ps1 -Portable D:\path\to\ComfyUI_windows_portable"
    if ($Show) { Read-Host "Enter to close" }
    exit 1
}

$ApiDir    = $ScriptDir
$ComfyPy   = Join-Path $Root "python_embeded\python.exe"
$ComfyMain = Join-Path $Root "ComfyUI\main.py"
$ApiServer = Join-Path $ApiDir "api_server.py"
$EmbeddedPy = Join-Path $Root "python_embeded\python.exe"
$VenvPy    = Join-Path $ApiDir ".venv-api\Scripts\python.exe"
$LogDir    = Join-Path $ApiDir "logs"
$ComfyUrl  = "http://127.0.0.1:8188"
$ApiUrl    = "http://127.0.0.1:8000"
$ComfyPort = 8188
$ApiPort   = 8000

# ---- network config (h3_network.json next to this script) -------------------
#   { "bind": "0.0.0.0", "comfy_bind": "0.0.0.0", "api_key": "" }
#   bind: API listen address. "127.0.0.1" = local only, "0.0.0.0" = all NICs
#         (loopback + WLAN + EasyTier), or one specific adapter IP.
#   Exposing a port is not enough on Windows: inbound is dropped until a firewall
#   rule exists - run fix_firewall.ps1 once (as admin) after switching to 0.0.0.0.
$Bind      = "127.0.0.1"
$ComfyBind = "127.0.0.1"
$ApiKeyCfg = ""
$NetCfgFile = Join-Path $ApiDir "h3_network.json"
if (Test-Path $NetCfgFile) {
    try {
        $cfg = Get-Content $NetCfgFile -Raw | ConvertFrom-Json
        if ($cfg.bind)       { $Bind = [string]$cfg.bind }
        if ($cfg.comfy_bind) { $ComfyBind = [string]$cfg.comfy_bind }
        if ($cfg.api_key)    { $ApiKeyCfg = [string]$cfg.api_key }
    } catch { Write-Warning "h3_network.json is not valid JSON - using local-only defaults" }
}
$HealthHost = if ($Bind -eq "0.0.0.0") { "127.0.0.1" } else { $Bind }
$ApiUrl = "http://${HealthHost}:$ApiPort"

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

function Write-Step([string]$msg) { Write-Host ("[H3] " + $msg) }

function Get-PortPid([int]$port) {
    try {
        $conn = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($conn -and $conn.OwningProcess) { return [int]$conn.OwningProcess }
    } catch { }
    return 0
}
function Test-Port([int]$port) { return ((Get-PortPid $port) -gt 0) }

function Wait-Http([string]$url, [int]$timeoutSec, [string]$label) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    while ((Get-Date) -lt $deadline) {
        try {
            $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 3
            if ($r.StatusCode -ge 200 -and $r.StatusCode -lt 500) { return $true }
        } catch { }
        Start-Sleep -Seconds 2
    }
    Write-Warning ("$label did not become ready within $timeoutSec s (see $LogDir)")
    return $false
}

function Stop-Services {
    Write-Step "stopping services ..."
    $pids = @()
    foreach ($port in @($ComfyPort, $ApiPort)) {
        $p = Get-PortPid $port
        if ($p -gt 0) { $pids += $p }
    }
    try {
        Get-CimInstance Win32_Process -Filter "Name='python.exe'" -ErrorAction SilentlyContinue | ForEach-Object {
            $cmd = [string]$_.CommandLine
            if ($cmd -match 'ComfyUI\\main\.py' -or $cmd -match 'api_server\.py') { $pids += [int]$_.ProcessId }
        }
    } catch { }
    $pids = $pids | Sort-Object -Unique
    if ($pids.Count -eq 0) { Write-Step "nothing was running."; return }
    foreach ($p in $pids) {
        try { Stop-Process -Id $p -Force -ErrorAction SilentlyContinue; Write-Step "killed pid $p" } catch { }
    }
    for ($i = 0; $i -lt 20; $i++) {
        if (-not (Test-Port $ComfyPort) -and -not (Test-Port $ApiPort)) { break }
        Start-Sleep -Milliseconds 500
    }
    Remove-Item (Join-Path $LogDir "comfyui.pid"), (Join-Path $LogDir "api.pid") -ErrorAction SilentlyContinue
    Write-Step "stopped."
}

function Show-Status {
    $cp = Get-PortPid $ComfyPort
    $ap = Get-PortPid $ApiPort
    Write-Host ""
    Write-Host "  ComfyUI        $ComfyUrl    $(if ($cp -gt 0) { "running (pid $cp)" } else { "stopped" })"
    Write-Host "  H3 API         $ApiUrl      $(if ($ap -gt 0) { "running (pid $ap)" } else { "stopped" })"
    if ($cp -gt 0) { try { $null = Invoke-WebRequest -Uri "$ComfyUrl/system_stats" -UseBasicParsing -TimeoutSec 3; Write-Host "  ComfyUI health ok" } catch { Write-Host "  ComfyUI health: no response" } }
    if ($ap -gt 0)  { try { $null = Invoke-WebRequest -Uri "$ApiUrl/health" -UseBasicParsing -TimeoutSec 3; Write-Host "  API health ok" } catch { Write-Host "  API health: no response" } }
    $ips = @()
    try { $ips = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" } | ForEach-Object { "$($_.IPAddress)($($_.InterfaceAlias))" }) } catch { }
    $authNote = if ($ApiKeyCfg -ne "") { "auth: Bearer key required" } else { "no auth" }
    Write-Host "  API bind       ${Bind}:$ApiPort   ($authNote)"
    Write-Host "  ComfyUI bind   ${ComfyBind}:$ComfyPort"
    if ($Bind -ne "127.0.0.1" -or $ComfyBind -ne "127.0.0.1") {
        $fw = @()
        try { $fw = @(Get-NetFirewallRule -Group "MiniMax H3 (ComfyUI 8188 + API 8000)" -ErrorAction SilentlyContinue) } catch { }
        if ($fw.Count -ge 2) { Write-Host "  remote access  firewall rules ok (TCP 8000/8188, all profiles)" }
        else { Write-Host "  remote access  firewall rules MISSING - run fix_firewall.ps1 as admin" }
    }
    if ($ips.Count -gt 0) { Write-Host ("  addresses      " + ($ips -join ", ")) }
    Write-Host "  base           $ScriptDir"
    Write-Host "  comfyui dir    $Root"
    Write-Host "  logs           $LogDir"
    Write-Host ""
}

function Get-ApiPython {
    if (Test-Path $EmbeddedPy) {
        try {
            & $EmbeddedPy -c "import fastapi, uvicorn, httpx" 2>$null
            if ($LASTEXITCODE -eq 0) { return $EmbeddedPy }
        } catch { }
    }
    if (Test-Path $VenvPy) { return $VenvPy }
    return $null
}

function Start-Comfy {
    if (Test-Port $ComfyPort) { Write-Step "ComfyUI already running on $ComfyUrl"; return $true }
    Write-Step "starting ComfyUI from $Root ..."
    # UTF-8 stdout: several Chinese node packs print unicode banners at import time; with the
    # default GBK console code page that raises UnicodeEncodeError and kills the whole startup.
    $env:PYTHONUTF8 = "1"
    $env:PYTHONIOENCODING = "utf-8"
    $argList = @(
        "-s", $ComfyMain,
        "--windows-standalone-build",
        "--listen", $ComfyBind,
        "--port", "$ComfyPort",
        "--disable-auto-launch",
        "--reserve-vram", "1.0",
        "--vram-headroom", "1.0"
    )
    $p = Start-Process -FilePath $ComfyPy -ArgumentList $argList -WorkingDirectory $Root -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $LogDir "comfyui.out.log") `
        -RedirectStandardError  (Join-Path $LogDir "comfyui.err.log")
    $ok = Wait-Http "$ComfyUrl/system_stats" 240 "ComfyUI"
    $listener = Get-PortPid $ComfyPort
    Set-Content -Path (Join-Path $LogDir "comfyui.pid") -Value $(if ($listener -gt 0) { $listener } else { $p.Id })
    return $ok
}

function Start-Api {
    if (Test-Port $ApiPort) { Write-Step "API already running on $ApiUrl"; return $true }
    $ApiPy = Get-ApiPython
    if ($null -eq $ApiPy) {
        Write-Warning "No python with fastapi/uvicorn found. Run install_h3.ps1 first (installs into python_embeded)."
        return $false
    }
    Write-Step "starting H3 API on $ApiUrl ..."
    $env:COMFY_URL = $ComfyUrl
    if ($ApiKeyCfg -ne "") { $env:API_KEY = $ApiKeyCfg } else { Remove-Item Env:API_KEY -ErrorAction SilentlyContinue }
    if (-not $env:COMFY_MODELS_DIR) {
        $localModels = Join-Path $ApiDir "models"
        if (Test-Path $localModels) { $env:COMFY_MODELS_DIR = $localModels }
    }
    $env:PYTHONUTF8 = "1"
    $env:PYTHONIOENCODING = "utf-8"
    $argList = @($ApiServer, "--host", "$Bind", "--port", "$ApiPort")
    $p = Start-Process -FilePath $ApiPy -ArgumentList $argList -WorkingDirectory $ApiDir -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $LogDir "api.out.log") `
        -RedirectStandardError  (Join-Path $LogDir "api.err.log")
    $ok = Wait-Http "$ApiUrl/health" 120 "H3 API"
    $listener = Get-PortPid $ApiPort
    Set-Content -Path (Join-Path $LogDir "api.pid") -Value $(if ($listener -gt 0) { $listener } else { $p.Id })
    return $ok
}

# --------------------------------------------------------------------------
try {
    if ($Stop)     { Stop-Services; Show-Status; if ($Show) { Read-Host "Enter to close" }; exit 0 }
    if ($Status -and -not $Restart) { Show-Status; if ($Show) { Read-Host "Enter to close" }; exit 0 }
    if ($Restart)  { Stop-Services; Start-Sleep -Seconds 2 }

    $okComfy = Start-Comfy
    $okApi   = $false
    if ($okComfy) { $okApi = Start-Api }

    Show-Status
    if ($OpenBrowser -and $okComfy) { Start-Process $ComfyUrl }
    if (-not $okComfy -or -not $okApi) {
        Write-Warning "some service failed to start - check $LogDir\*.err.log"
        if ($Show) { Read-Host "Enter to close" }
        exit 1
    }
    Write-Step "all ready.  ComfyUI: $ComfyUrl   API: $ApiUrl"
} catch {
    Write-Warning $_.Exception.Message
    if ($Show) { Read-Host "Enter to close" }
    exit 1
}
