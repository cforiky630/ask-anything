param([string]$OutputDirectory = 'dev')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = [IO.Path]::GetFullPath((Join-Path $root $OutputDirectory))
$exeOut = Join-Path $dist 'AskAnywhere.exe'
if (Get-Process AskAnywhere -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exeOut }) {
  throw "Close the running copy before rebuilding: $exeOut"
}
New-Item -ItemType Directory -Force -Path $dist | Out-Null
function Sync-File([string]$src, [string]$dstDir) {
  $item = Get-Item $src
  $dst = Join-Path $dstDir $item.Name
  if (-not (Test-Path $dst) -or (Get-Item $dst).Length -ne $item.Length -or (Get-Item $dst).LastWriteTimeUtc -lt $item.LastWriteTimeUtc) {
    try {
      Copy-Item $src $dst -Force
    } catch {
      $backupDirectory = Join-Path $root '.cache\build-backups'
      New-Item -ItemType Directory -Force -Path $backupDirectory | Out-Null
      $old = Join-Path $backupDirectory ($item.Name + '.old')
      Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
      Move-Item -LiteralPath $dst -Destination $old -Force -ErrorAction SilentlyContinue
      Copy-Item $src $dst -Force
    }
  }
}
$package = Join-Path $root 'vendor\tesseract.5.2.0.nupkg'
if (-not (Test-Path $package)) { throw "Missing bundled OCR package: $package" }
$unpacked = Join-Path $root '.cache\tesseract-unpacked'
if (-not (Test-Path $unpacked)) {
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  [IO.Compression.ZipFile]::ExtractToDirectory($package, $unpacked)
}
Sync-File (Join-Path $unpacked 'lib\net48\Tesseract.dll') $dist
New-Item -ItemType Directory -Force -Path (Join-Path $dist 'x64') | Out-Null
Get-ChildItem (Join-Path $unpacked 'x64\*.dll') | ForEach-Object { Sync-File $_.FullName (Join-Path $dist 'x64') }
New-Item -ItemType Directory -Force -Path (Join-Path $dist 'tessdata') | Out-Null
Get-ChildItem (Join-Path $root 'vendor\tessdata\*.traineddata') | ForEach-Object { Sync-File $_.FullName (Join-Path $dist 'tessdata') }
$paddle = Join-Path $root 'vendor\paddleocr'
$models = Join-Path $dist 'paddleocr'
New-Item -ItemType Directory -Force -Path $models | Out-Null
Sync-File (Join-Path $paddle 'rapidocrlite.dll') $dist
Get-ChildItem (Join-Path $paddle '*.onnx'), (Join-Path $paddle '*.txt'), (Join-Path $paddle '*.md') | ForEach-Object { Sync-File $_.FullName $models }
$vendorRoot = Join-Path $root 'vendor'
$translator = Join-Path $vendorRoot 'translator'
$englishModel = Join-Path $translator 'en-zh'
$englishOutput = Join-Path $dist 'translator\en-zh'
foreach ($name in @('encoder_model_quantized.onnx', 'decoder_model_quantized.onnx', 'source.spm', 'vocab.json')) {
  $file = Join-Path $englishModel $name
  if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing English-to-Chinese model asset: $file" }
}
foreach ($name in @('opustranslate.dll', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll')) {
  Sync-File (Join-Path $translator $name) $dist
}
New-Item -ItemType Directory -Force -Path $englishOutput | Out-Null
Get-ChildItem -LiteralPath $englishModel -File | ForEach-Object { Sync-File $_.FullName $englishOutput }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $compiler)) { throw "C# compiler unavailable: $compiler" }
$references = @(
  'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
  'System.Net.Http.dll', 'System.Security.dll', 'System.Web.Extensions.dll',
  (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationClient.dll'),
  (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationTypes.dll'),
  (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\WPF\WindowsBase.dll'),
  (Join-Path $dist 'Tesseract.dll')
)
if (Test-Path $exeOut) {
  try {
    [IO.File]::OpenWrite($exeOut).Close()
  } catch {
    $backupDirectory = Join-Path $root '.cache\build-backups'
    New-Item -ItemType Directory -Force -Path $backupDirectory | Out-Null
    $oldExe = Join-Path $backupDirectory 'AskAnywhere.exe.old'
    Remove-Item -LiteralPath $oldExe -Force -ErrorAction SilentlyContinue
    Move-Item -LiteralPath $exeOut -Destination $oldExe -Force -ErrorAction SilentlyContinue
  }
}
$icon = Join-Path $root 'assets\askanywhere.ico'
$trayIcon = Join-Path $root 'assets\askanywhere-tray.ico'
$args = @("/win32icon:$icon", "/resource:$icon,AskAnywhere.App.ico", "/resource:$trayIcon,AskAnywhere.Tray.ico") + @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/unsafe+', '/define:TRACE', "/out:$exeOut") +
  ($references | ForEach-Object { "/reference:$_" }) + @((Join-Path $root 'src\AssemblyInfo.cs'), (Join-Path $root 'src\Program.cs'), (Join-Path $root 'src\CapturePreviewForm.cs'), (Join-Path $root 'src\CaptureToolbar.cs'), (Join-Path $root 'src\QuestionBar.cs'), (Join-Path $root 'src\ResultCard.cs'), (Join-Path $root 'src\SettingsForm.cs'), (Join-Path $root 'src\VisualTheme.cs'), (Join-Path $root 'src\RegionPreselector.cs'), (Join-Path $root 'src\VisualBlockDetector.cs'), (Join-Path $root 'src\AppSettings.cs'), (Join-Path $root 'src\OcrEngine.cs'), (Join-Path $root 'src\InferenceWorker.cs'), (Join-Path $root 'src\PaddleOcr.cs'), (Join-Path $root 'src\OcrLineSpacing.cs'), (Join-Path $root 'src\LocalTranslator.cs'), (Join-Path $root 'src\CloudTranslation.cs'), (Join-Path $root 'src\TermMasker.cs'), (Join-Path $root 'src\ColorPalette.cs'), (Join-Path $root 'src\ImageBlur.cs'), (Join-Path $root 'src\DeepSeekClient.cs'), (Join-Path $root 'src\Glyphs.cs'), (Join-Path $root 'src\MarkdownView.cs'), (Join-Path $root 'src\TextCard.cs'), (Join-Path $root 'src\Scaler.cs'))
& $compiler @args
if ($LASTEXITCODE -ne 0) { throw "Compilation failed: $LASTEXITCODE" }

# Remove only verified copies from an older build. Keep vendor files and any
# unrelated data in the output tree.
$legacyOutput = Join-Path $dist 'translator\zh-en'
if (Test-Path -LiteralPath $legacyOutput -PathType Container) {
  $legacy = Get-Item -LiteralPath $legacyOutput -Force
  $insideOutput = $legacy.FullName.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) -and
    -not $legacy.FullName.StartsWith("$vendorRoot\", [StringComparison]::OrdinalIgnoreCase)
  for ($parent = $legacy; $insideOutput -and $parent.FullName -ne $root; $parent = $parent.Parent) {
    if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { $insideOutput = $false }
  }
  $legacySource = Join-Path $translator 'zh-en'
  if ($insideOutput -and (Test-Path -LiteralPath $legacySource -PathType Container)) {
    foreach ($source in Get-ChildItem -LiteralPath $legacySource -File) {
      $candidate = Get-Item -LiteralPath (Join-Path $legacy.FullName $source.Name) -ErrorAction SilentlyContinue
      if ($candidate -and -not $candidate.PSIsContainer -and
          -not ($candidate.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
          $candidate.Length -eq $source.Length -and
          (Get-FileHash -LiteralPath $candidate.FullName).Hash -eq (Get-FileHash -LiteralPath $source.FullName).Hash) {
        Remove-Item -LiteralPath $candidate.FullName
      }
    }
    if (-not (Get-ChildItem -LiteralPath $legacy.FullName -Force | Select-Object -First 1)) {
      Remove-Item -LiteralPath $legacy.FullName
    }
  }
  if (Test-Path -LiteralPath $legacyOutput) {
    Write-Warning "An older model directory contains unverified files: $legacyOutput. Use a fresh output directory for distribution."
  }
}
Write-Host "Built $(Join-Path $dist 'AskAnywhere.exe')"


