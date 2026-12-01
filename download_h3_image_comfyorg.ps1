# download_h3_image_comfyorg.ps1
# Download Comfy-Org/MiniMax-H3-Image weights from ModelScope (China) or HuggingFace mirror.
# ASCII only on purpose: works with PowerShell 5.1 default code page.
#
# Usage (PowerShell):
#   powershell -ExecutionPolicy Bypass -File .\download_h3_image_comfyorg.ps1 -DryRun
#   powershell -ExecutionPolicy Bypass -File .\download_h3_image_comfyorg.ps1
#   powershell -ExecutionPolicy Bypass -File .\download_h3_image_comfyorg.ps1 -DestRoot "E:\ComfyUI\models" -WithPromptEnhancer
#
# Default set (RTX 3090 / 24GB, ~49.3 GB):
#   diffusion_models/minimax_h3_image_pruned_int8_convrot.safetensors   20.98 GB
#   text_encoders/qwen3vl_32b_minimax_h3_int8_convrot.safetensors       27.14 GB
#   vae/minimax_h3_image_vae_fp16.safetensors                            1.17 GB

param(
    [string]$DestRoot = "F:\ComfyUI\models",
    [switch]$WithPromptEnhancer,
    [switch]$WithBF16DiT,
    [switch]$UseCurl,
    [switch]$Quiet,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$Repo   = "Comfy-Org/MiniMax-H3-Image"
$Src    = "https://modelscope.cn/models/$Repo/resolve/master"
$SrcAlt = "https://hf-mirror.com/$Repo/resolve/main"

# repo-relative path -> exact byte size and sha256 (from the ModelScope/HF file API)
$Manifest = [ordered]@{
    "diffusion_models/minimax_h3_image_pruned_int8_convrot.safetensors" = @{ Size = 20979314802; Sha = "83eb140f1ff95c068f8a6886e6d3f3d0d4ab2e07bb2fe6d2ef992a51146ee622" }
    "text_encoders/qwen3vl_32b_minimax_h3_int8_convrot.safetensors"     = @{ Size = 27141342152; Sha = "bc2ced0fbea64757fa9acddccfc0b3f4819d1dcf1da6c124d690d368be283923" }
    "vae/minimax_h3_image_vae_fp16.safetensors"                         = @{ Size = 1168505312;  Sha = "d80e9c2e5cfc9844869961ff5a58c9a9e52182df6bfb30b26018dd7f348721af" }
    "text_encoders/qwen3.5_9b_w4a8_gptq.safetensors"                    = @{ Size = 7343591088;  Sha = "4cc6a1543ad2061806da46f35f90cadb4801dcba246c44782cf42ec0feb6407c" }
    "diffusion_models/minimax_h3_image_pruned_bf16.safetensors"         = @{ Size = 40234657162; Sha = "a767f5325db019588b3491a93d80288d336c826a7aeb87bec67675e554367222" }
}

$Wanted = [System.Collections.Generic.List[string]]::new()
$Wanted.Add("diffusion_models/minimax_h3_image_pruned_int8_convrot.safetensors")
$Wanted.Add("text_encoders/qwen3vl_32b_minimax_h3_int8_convrot.safetensors")
$Wanted.Add("vae/minimax_h3_image_vae_fp16.safetensors")
if ($WithPromptEnhancer) { $Wanted.Add("text_encoders/qwen3.5_9b_w4a8_gptq.safetensors") }
if ($WithBF16DiT)       { $Wanted.Add("diffusion_models/minimax_h3_image_pruned_bf16.safetensors") }

function Get-LocalPath([string]$rel) { Join-Path $DestRoot ($rel -replace '/', '\') }

function Test-Complete([string]$rel) {
    $p = Get-LocalPath $rel
    if (-not (Test-Path $p)) { return $false }
    return ((Get-Item $p).Length -eq $Manifest[$rel].Size)
}

# ---- disk space check -------------------------------------------------------
$totalBytes = 0
foreach ($rel in $Wanted) { if (-not (Test-Complete $rel)) { $totalBytes += $Manifest[$rel].Size } }
$needGB = [math]::Round($totalBytes / 1e9, 1)
Write-Host ("Target : {0}" -f $DestRoot)
Write-Host ("Needed : {0} GB ({1} files)" -f $needGB, $Wanted.Count)

$drive = (Get-Item $DestRoot -ErrorAction SilentlyContinue)
$driveRoot = if ($drive) { $drive.PSDrive.Root } else { (Split-Path -Qualifier $DestRoot) + "\" }
if ($driveRoot) {
    $free = (Get-PSDrive -Name ($driveRoot.TrimEnd('\', ':')) -ErrorAction SilentlyContinue).Free
    if ($free) {
        Write-Host ("Free   : {0} GB on {1}" -f [math]::Round($free / 1e9, 1), $driveRoot)
        if ($free -lt ($totalBytes + 5e9)) { Write-Warning "Not enough free space (need $needGB GB + 5 GB headroom)." }
    }
}
Write-Host ""

# ---- pick downloader --------------------------------------------------------
$Cli = $null
if (-not $UseCurl) {
    if (Get-Command modelscope -ErrorAction SilentlyContinue) { $Cli = "modelscope" }
    elseif (Get-Command python -ErrorAction SilentlyContinue) {
        $prev = $ErrorActionPreference
        try {
            $ErrorActionPreference = "Continue"
            & python -c "import modelscope" 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { $Cli = "python -m modelscope" }
        } finally { $ErrorActionPreference = $prev }
    }
    if (-not $Cli) {
        Write-Warning "modelscope CLI not found. Falling back to curl."
        Write-Host  "  (install it with:  pip install -U modelscope)"
    }
}

if (-not $DryRun) { New-Item -ItemType Directory -Force -Path $DestRoot | Out-Null }

foreach ($rel in $Wanted) {
    $out = Get-LocalPath $rel
    $exp = $Manifest[$rel]
    if (Test-Complete $rel) {
        Write-Host ("SKIP  {0} (already complete, {1} GB)" -f $rel, [math]::Round($exp.Size / 1e9, 2))
        continue
    }
    if ($DryRun) {
        Write-Host ("PLAN  {0}  ->  {1}  ({2} GB)" -f $rel, $out, [math]::Round($exp.Size / 1e9, 2))
        continue
    }

    New-Item -ItemType Directory -Force -Path (Split-Path $out) | Out-Null
    if ($Cli) {
        Write-Host ("GET   {0}  via {1}" -f $rel, $Cli)
        if ($Cli -eq "modelscope") {
            & modelscope download --model $Repo --include $rel --local_dir $DestRoot
        } else {
            & python -m modelscope download --model $Repo --include $rel --local_dir $DestRoot
        }
        if ($LASTEXITCODE -ne 0) { Write-Warning "modelscope CLI failed for $rel; retrying with curl." }
    }

    if ((-not $Cli) -or (-not (Test-Complete $rel))) {
        $url = "$Src/$rel"
        Write-Host ("GET   {0}  via curl.exe" -f $rel)
        Write-Host ("      {0}" -f $url)
        $curlArgs = @("-L", "--retry", "20", "--retry-delay", "5", "--retry-all-errors", "-o", $out)
        if ($Quiet) { $curlArgs = @("-sS", "--no-progress-meter") + $curlArgs }
        if (Test-Path $out) { $curlArgs = @("-C", "-") + $curlArgs }
        & curl.exe @curlArgs $url
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "curl failed; try the HuggingFace mirror URL manually: $SrcAlt/$rel"
            continue
        }
    }
}

# ---- verify ----------------------------------------------------------------
Write-Host ""
Write-Host "---- verification ----"
$bad = 0
foreach ($rel in $Wanted) {
    $out = Get-LocalPath $rel
    if (-not (Test-Path $out)) { Write-Warning ("MISSING {0}" -f $rel); $bad++; continue }
    $len = (Get-Item $out).Length
    if ($len -eq $Manifest[$rel].Size) {
        Write-Host ("OK    {0,8:N2} GB  {1}" -f ($len / 1GB), $rel)
    } else {
        Write-Warning ("SIZE  {0}  expected {1} bytes, got {2} bytes (resume this one)" -f $rel, $Manifest[$rel].Size, $len)
        $bad++
    }
}
Write-Host ""
if ($bad -eq 0) {
    Write-Host "All files complete. ComfyUI layout (already matches repo paths):"
    Write-Host ("  {0}\diffusion_models  {0}\text_encoders  {0}\vae" -f $DestRoot)
    Write-Host ""
    Write-Host "Optional sha256 check (slow, reads the whole file):"
    Write-Host '  Get-FileHash -Algorithm SHA256 "<file>"'
} else {
    Write-Host "Some files incomplete - re-run this script to resume."
}
