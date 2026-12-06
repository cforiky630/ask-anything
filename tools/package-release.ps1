param(
  [string]$Version = 'v1.0.0',
  [string]$SourceDirectory = 'dev',
  [string]$OutputDirectory = 'dist',
  [switch]$SkipBuild,
  [switch]$IncludeVendorPack
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $SkipBuild) {
  & (Join-Path $root 'build.ps1') -OutputDirectory $SourceDirectory
}

$source = if ([IO.Path]::IsPathRooted($SourceDirectory)) { $SourceDirectory } else { Join-Path $root $SourceDirectory }
$dist = if ([IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory } else { Join-Path $root $OutputDirectory }
if (-not (Test-Path -LiteralPath $source -PathType Container)) { throw "Missing source directory: $source" }
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$required = @(
  'AskAnywhere.exe',
  'Tesseract.dll',
  'onnxruntime.dll',
  'onnxruntime_providers_shared.dll',
  'opustranslate.dll',
  'rapidocrlite.dll',
  'x64\tesseract50.dll',
  'x64\leptonica-1.82.0.dll',
  'tessdata\eng.traineddata',
  'tessdata\chi_sim.traineddata',
  'paddleocr\PP-OCRv6_det_small.onnx',
  'paddleocr\PP-OCRv6_rec_small.onnx',
  'paddleocr\PP-OCRv6_small_dict.txt',
  'translator\en-zh\encoder_model_quantized.onnx',
  'translator\en-zh\decoder_model_quantized.onnx',
  'translator\en-zh\source.spm',
  'translator\en-zh\vocab.json'
)
foreach ($rel in $required) {
  if (-not (Test-Path -LiteralPath (Join-Path $source $rel) -PathType Leaf)) {
    throw "Incomplete build output ($rel missing in $source)"
  }
}

$safeVersion = ($Version -replace '[^A-Za-z0-9._-]', '-')
if ([string]::IsNullOrWhiteSpace($safeVersion)) { $safeVersion = 'dev' }
$appZip = Join-Path $dist "AskAnywhere-$safeVersion-win-x64.zip"
$vendorZip = Join-Path $dist 'vendor-runtime-win-x64.zip'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$stage = Join-Path $root ('.cache\package-stage-' + [guid]::NewGuid().ToString('N'))
try {
  New-Item -ItemType Directory -Force -Path $stage | Out-Null
  $srcFull = [IO.Path]::GetFullPath($source).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
  Get-ChildItem -LiteralPath $source -Recurse -File | Where-Object {
    $_.Name -ne 'settings.json' -and
    $_.Name -notlike '*.old' -and
    $_.Name -notlike '*.tmp' -and
    $_.Name -notlike '*.pdb' -and
    $_.Name -notlike '*.log' -and
    $_.Name -notlike '*Smoke.exe' -and
    $_.Name -ne 'IsolatedDesktopRunner.exe'
  } | ForEach-Object {
    $rel = $_.FullName.Substring($srcFull.Length)
    $dst = Join-Path $stage $rel
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
    Copy-Item -LiteralPath $_.FullName -Destination $dst -Force
  }
  Remove-Item -LiteralPath $appZip -Force -ErrorAction SilentlyContinue
  [IO.Compression.ZipFile]::CreateFromDirectory($stage, $appZip, [IO.Compression.CompressionLevel]::Optimal, $false)
  Write-Host "Packaged $appZip"
}
finally {
  Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
}

$outputs = @($appZip)
if ($IncludeVendorPack) {
  $vendorDir = Join-Path $root 'vendor'
  $vendorStage = Join-Path $root ('.cache\vendor-stage-' + [guid]::NewGuid().ToString('N'))
  try {
    New-Item -ItemType Directory -Force -Path $vendorStage | Out-Null
    $vFull = [IO.Path]::GetFullPath($vendorDir).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    Get-ChildItem -LiteralPath $vendorDir -Recurse -File | Where-Object {
      $_.Name -notlike '*.old' -and $_.Name -notlike '*.tmp'
    } | ForEach-Object {
      $rel = $_.FullName.Substring($vFull.Length)
      $dst = Join-Path $vendorStage $rel
      New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
      Copy-Item -LiteralPath $_.FullName -Destination $dst -Force
    }
    Remove-Item -LiteralPath $vendorZip -Force -ErrorAction SilentlyContinue
    [IO.Compression.ZipFile]::CreateFromDirectory($vendorStage, $vendorZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "Packaged $vendorZip"
    $outputs += $vendorZip
  }
  finally {
    Remove-Item -LiteralPath $vendorStage -Recurse -Force -ErrorAction SilentlyContinue
  }
}

$sums = foreach ($path in $outputs) {
  $h = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
  "$h  $([IO.Path]::GetFileName($path))"
}
$sumPath = Join-Path $dist 'SHA256SUMS.txt'
[IO.File]::WriteAllLines($sumPath, $sums, [Text.UTF8Encoding]::new($false))
Write-Host "Wrote $sumPath"
