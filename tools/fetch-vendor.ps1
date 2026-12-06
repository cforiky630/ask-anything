param(
  [string]$Repo = 'cforiky630/ask-anything',
  [string]$Tag = 'v1.0.0',
  [string]$Asset = 'vendor-runtime-win-x64.zip',
  [string]$ExpectedSha256 = '60312c3e828a550d598b3749cc0a5f91429c85f29caaa2665094c295675a1cb6',
  [string]$CacheDir = '.cache\vendor-downloads',
  [switch]$Force
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $root 'vendor'

$required = @(
  'tesseract.5.2.0.nupkg',
  'tessdata\eng.traineddata',
  'tessdata\chi_sim.traineddata',
  'paddleocr\rapidocrlite.dll',
  'paddleocr\PP-OCRv6_det_small.onnx',
  'paddleocr\PP-OCRv6_rec_small.onnx',
  'paddleocr\PP-OCRv6_small_dict.txt',
  'translator\onnxruntime.dll',
  'translator\onnxruntime_providers_shared.dll',
  'translator\opustranslate.dll',
  'translator\en-zh\encoder_model_quantized.onnx',
  'translator\en-zh\decoder_model_quantized.onnx',
  'translator\en-zh\source.spm',
  'translator\en-zh\vocab.json'
)

$hydrated = $true
foreach ($rel in $required) {
  if (-not (Test-Path -LiteralPath (Join-Path $vendor $rel) -PathType Leaf)) {
    $hydrated = $false
    break
  }
}
if ($hydrated -and -not $Force) {
  Write-Host "Vendor assets already present in $vendor"
  return
}

$cacheRoot = if ([IO.Path]::IsPathRooted($CacheDir)) { $CacheDir } else { Join-Path $root $CacheDir }
New-Item -ItemType Directory -Force -Path $cacheRoot | Out-Null
$zipPath = Join-Path $cacheRoot "$Tag-$Asset"

function Test-Sha256([string]$Path, [string]$Expected) {
  if ([string]::IsNullOrWhiteSpace($Expected)) { return $true }
  $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
  return $actual -eq $Expected.Trim().ToLowerInvariant()
}

$needDownload = $Force -or -not (Test-Path -LiteralPath $zipPath -PathType Leaf)
if (-not $needDownload -and -not (Test-Sha256 $zipPath $ExpectedSha256)) {
  Write-Warning "Cached archive checksum mismatch; re-downloading $Asset"
  $needDownload = $true
}

if ($needDownload) {
  [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
  $url = "https://github.com/$Repo/releases/download/$Tag/$Asset"
  $tmpZip = "$zipPath.tmp"
  $downloaded = $false
  for ($attempt = 1; $attempt -le 3; $attempt++) {
    Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
    try {
      Write-Host "Downloading $url (attempt $attempt/3)..."
      Invoke-WebRequest -Uri $url -OutFile $tmpZip -UseBasicParsing -TimeoutSec 300
      $downloaded = $true
      break
    } catch {
      Write-Warning "Direct download attempt $attempt failed: $($_.Exception.Message)"
      $gh = Get-Command gh -ErrorAction SilentlyContinue
      if ($gh -and ($env:GH_TOKEN -or $env:GITHUB_TOKEN)) {
        try {
          & $gh.Source release download $Tag --repo $Repo --pattern $Asset --dir $cacheRoot --clobber
          if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath (Join-Path $cacheRoot $Asset))) {
            Move-Item -LiteralPath (Join-Path $cacheRoot $Asset) -Destination $tmpZip -Force
            $downloaded = $true
            break
          }
        } catch {
          Write-Warning "gh fallback failed: $($_.Exception.Message)"
        }
      }
      if ($attempt -lt 3) { Start-Sleep -Seconds ($attempt * 3) }
    }
  }
  if (-not $downloaded -or -not (Test-Path -LiteralPath $tmpZip -PathType Leaf)) {
    throw "Unable to download $Asset from $Repo ($Tag)."
  }
  if (-not (Test-Sha256 $tmpZip $ExpectedSha256)) {
    $actual = (Get-FileHash -LiteralPath $tmpZip -Algorithm SHA256).Hash.ToLowerInvariant()
    Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
    throw "SHA-256 mismatch for ${Asset}: expected $ExpectedSha256, got $actual"
  }
  Move-Item -LiteralPath $tmpZip -Destination $zipPath -Force
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
New-Item -ItemType Directory -Force -Path $vendor | Out-Null
$vendorFull = [IO.Path]::GetFullPath($vendor).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar

$archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
  foreach ($entry in $archive.Entries) {
    if ([string]::IsNullOrEmpty($entry.Name)) { continue }
    $relEntry = $entry.FullName -replace '/', '\'
    $destPath = [IO.Path]::GetFullPath((Join-Path $vendor $relEntry))
    if (-not $destPath.StartsWith($vendorFull, [StringComparison]::OrdinalIgnoreCase)) {
      throw "Blocked unsafe archive entry: $($entry.FullName)"
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destPath) | Out-Null
    $inStream = $entry.Open()
    try {
      $outStream = [IO.File]::Create($destPath)
      try { $inStream.CopyTo($outStream) }
      finally { $outStream.Dispose() }
    }
    finally { $inStream.Dispose() }
  }
}
finally { $archive.Dispose() }

foreach ($rel in $required) {
  if (-not (Test-Path -LiteralPath (Join-Path $vendor $rel) -PathType Leaf)) {
    throw "Missing expected vendor file after extraction: $rel"
  }
}
Write-Host "Hydrated vendor runtime in $vendor"
