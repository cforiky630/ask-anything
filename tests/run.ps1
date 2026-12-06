param(
  [string[]]$Names = @('SettingsMigrationSmoke','SettingsSmoke','CloudTranslationSmoke','CloudModeUiSmoke','RapidInteractionSmoke','TranslationFeedbackSmoke','StreamSmoke','PayloadSmoke','AdjustSmoke','BlockSmoke','OcrSmoke','OcrSpacingSmoke','PreviewLifecycleSmoke','ZoomRangeSmoke','LayeredViewportSmoke','ClippedScalerSmoke','RenderQualitySmoke','PaintCostSmoke','TranslateSmoke','TranslationSafetySmoke','AuditFixRegressionSmoke','MemoryOptimizationSmoke'),
  [switch]$SkipBuild,
  [switch]$Interactive
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $PSScriptRoot '.artifacts'
$runtime = Join-Path $artifacts 'runtime'
$logs = Join-Path $artifacts 'logs'
New-Item -ItemType Directory -Force $logs | Out-Null
if (-not $SkipBuild) { & (Join-Path $root 'build.ps1') -OutputDirectory 'tests\.artifacts\runtime' }
if (-not (Test-Path (Join-Path $runtime 'AskAnywhere.exe'))) { throw 'Build the test runtime first.' }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not $Interactive) {
  $needsActiveDesktop = @('WindowBehaviorSmoke','PreviewLayoutSmoke','ZoomSmoke','TooltipShapeSmoke','RepaintSmoke','OverlayGhostSmoke','OcclusionSmoke','OverlaySmoke','RegionProbe','LiveAskSmoke','CardSmoke','MarkdownSmoke','HotkeySmoke')
  if (@($Names | Where-Object { $_ -in $needsActiveDesktop }).Count -gt 0) { throw 'These tests require the active desktop, screenshot, clipboard or input checks. Use -Interactive only when desktop interference is explicitly acceptable.' }
  $desktopRunner = Join-Path $runtime 'IsolatedDesktopRunner.exe'
  & $compiler /nologo /target:exe /platform:x64 "/out:$desktopRunner" (Join-Path $PSScriptRoot 'tools\IsolatedDesktopRunner.cs')
  if ($LASTEXITCODE -ne 0) { throw 'Cannot compile desktop isolation. No tests were launched.' }
}
$resultPath = Join-Path $logs 'results.json'
$results = @()
if (Test-Path $resultPath) {
  $existing = Get-Content $resultPath -Raw | ConvertFrom-Json
  $results = @(@($existing) | Where-Object { $_ -and $_.Name -and $_.Name -notin $Names })
}
$failed = $false
foreach ($name in $Names) {
  if ($name -notmatch '^[A-Za-z][A-Za-z0-9]*$') { throw "Invalid test name: $name" }
  $source = Join-Path $PSScriptRoot "smoke\$name.cs"
  if ($name -eq 'VisualPreview') { $source = Join-Path $PSScriptRoot 'tools\VisualPreview.cs' }
  if (-not (Test-Path $source)) { throw "Unknown current test: $name. Historical review probes are archived separately." }
  $exe = Join-Path $runtime "$name.exe"
  & $compiler /nologo /target:exe /platform:x64 /unsafe+ "/out:$exe" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Net.Http.dll /reference:System.Security.dll /reference:System.Web.Extensions.dll "/reference:$runtime\Tesseract.dll" $source
  if ($LASTEXITCODE -ne 0) { throw "Test compilation failed: $name" }
  # Each test gets its own data directory. No process reads or migrates real settings.
  $data = Join-Path $artifacts "settings\$name"
  New-Item -ItemType Directory -Force $data | Out-Null
  $settings = Join-Path $data 'settings.json'
  if (-not (Test-Path $settings)) { [IO.File]::WriteAllText($settings, '{}') }
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $process = New-Object Diagnostics.Process
  $process.StartInfo.FileName = $exe
  if (-not $Interactive) {
    $process.StartInfo.FileName = $desktopRunner
    $process.StartInfo.Arguments = '"' + $exe + '"'
  }
  $process.StartInfo.WorkingDirectory = $runtime
  $process.StartInfo.UseShellExecute = $false
  $process.StartInfo.CreateNoWindow = $true
  $process.StartInfo.RedirectStandardOutput = $true
  $process.StartInfo.RedirectStandardError = $true
  $process.StartInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
  $process.StartInfo.StandardErrorEncoding = [Text.Encoding]::UTF8
  $process.StartInfo.EnvironmentVariables['ASK_EVERYWHERE_DATA_DIR'] = $data
  $process.Start() | Out-Null
  $stdout = $process.StandardOutput.ReadToEndAsync()
  $stderr = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(45000)) { $process.Kill(); $process.WaitForExit(); $status = 'TIMEOUT' } else { $status = "EXIT_$($process.ExitCode)" }
  [IO.File]::WriteAllText((Join-Path $logs "$name.stdout.txt"), $stdout.Result)
  [IO.File]::WriteAllText((Join-Path $logs "$name.stderr.txt"), $stderr.Result)
  $item = [pscustomobject]@{Name=$name;Status=$status;ElapsedMs=$watch.ElapsedMilliseconds;Desktop=$(if ($Interactive) {'Interactive'} else {'Isolated'})}
  $results += $item
  $item | ConvertTo-Json -Compress
  $results | ConvertTo-Json -Depth 4 | Set-Content $resultPath -Encoding UTF8
  if ($status -ne 'EXIT_0') { $failed = $true }
  $process.Dispose()
}
if ($failed) { throw "One or more tests failed. See $resultPath" }
