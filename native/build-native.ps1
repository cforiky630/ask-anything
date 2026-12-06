<#
Rebuilds the C++ bridge that drives ONNX Runtime from the C# side.

The built DLL is checked in (vendor\translator\opustranslate.dll), so this only has
to run when src\native\opustranslate.cpp changes. It never assumes a particular
machine layout: the compiler is taken from -Cxx, then PATH, then the usual install
locations, and the ONNX Runtime header is looked up in the repository first.

  powershell -ExecutionPolicy Bypass -File .\native\build-native.ps1
  powershell -ExecutionPolicy Bypass -File .\native\build-native.ps1 -Cxx 'D:\llvm-mingw\bin\g++.exe'

Requires an x64 MinGW-w64 g++ (any recent version) and the ONNX Runtime C API
header, bundled in native\include, or point ONNXRUNTIME_INCLUDE at the
folder that contains it. The DLL links the C++ runtime statically and loads
onnxruntime.dll at run time, so the same file works with any runtime from 1.10 on.
#>
param(
  [string]$OutputDirectory = 'vendor\translator',
  [string]$Cxx = '',
  [string]$OnnxInclude = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$source = Join-Path $root 'src\native\opustranslate.cpp'
if (-not (Test-Path $source)) { throw "Missing native source: $source" }

function Resolve-Compiler([string]$Explicit) {
  if ($Explicit) {
    if (-not (Test-Path $Explicit)) { throw "Compiler not found: $Explicit" }
    return (Get-Item $Explicit).FullName
  }
  $onPath = Get-Command g++ -ErrorAction SilentlyContinue
  if ($onPath) { return $onPath.Source }
  $candidates = @()
  foreach ($base in @('C:\msys64\mingw64\bin', 'C:\mingw64\bin', 'C:\tools\mingw64\bin',
                      (Join-Path $env:ProgramFiles 'mingw64\bin'),
                      (Join-Path $env:ProgramFiles 'LLVM\mingw64\bin'),
                      (Join-Path $env:USERPROFILE 'scoop\apps\mingw\current\bin'),
                      'C:\ProgramData\chocolatey\lib\mingw\tools\install\mingw64\bin')) {
    if ($base) { $candidates += (Join-Path $base 'g++.exe') }
  }
  foreach ($candidate in $candidates) {
    if (Test-Path $candidate) { return (Get-Item $candidate).FullName }
  }
  throw "No MinGW-w64 g++ found. Install one, add it to PATH, or pass -Cxx <path to g++.exe>."
}

function Resolve-Header([string]$Explicit) {
  $names = @('onnxruntime_c_api.h')
  $folders = @()
  if ($Explicit) { $folders += $Explicit }
  if ($env:ONNXRUNTIME_INCLUDE) { $folders += $env:ONNXRUNTIME_INCLUDE }
  $folders += @(
    (Join-Path $root 'native\include'),
    (Join-Path $root '.cache'),
    (Join-Path $root 'vendor'),
    (Join-Path $root 'vendor\onnxruntime'),
    (Join-Path $root 'src\native')
  )
  foreach ($folder in $folders) {
    foreach ($name in $names) {
      $candidate = Join-Path $folder $name
      if (Test-Path $candidate) { return (Split-Path -Parent $candidate) }
    }
  }
  throw "onnxruntime_c_api.h not found. Restore native\include or pass -OnnxInclude <folder>."
}

$compiler = Resolve-Compiler $Cxx
$include = Resolve-Header $OnnxInclude

# The C# side runs in a 64 bit process and P/Invokes the DLL directly, so a 32 bit
# build would fail at the first call rather than at build time.
$target = (& $compiler -dumpmachine)
if ($LASTEXITCODE -ne 0) { throw "g++ could not report its target machine: $compiler" }
if ($target -notmatch 'x86_64|amd64') {
  throw "This compiler targets '$target'. An x64 MinGW-w64 g++ is required."
}

$outputDir = Join-Path $root $OutputDirectory
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
$output = Join-Path $outputDir 'opustranslate.dll'
$staging = Join-Path $env:TEMP ('opustranslate-' + [guid]::NewGuid().ToString('N') + '.dll')

$arguments = @(
  '-D_stdcall=__stdcall', '-DNOMINMAX', '-O3', '-std=c++17', '-shared',
  '-static', '-static-libgcc', '-static-libstdc++',
  "-I$include", '-o', $staging, $source
)
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "Compilation failed: $LASTEXITCODE" }

# Replace the checked-in copy last, so a failed build never leaves a half written DLL.
if (Test-Path $output) {
  $backupDir = Join-Path $root '.cache\build-backups'
  New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
  Copy-Item -LiteralPath $output -Destination (Join-Path $backupDir 'native-opustranslate.dll.old') -Force
}
Copy-Item $staging $output -Force
Remove-Item $staging -Force -ErrorAction SilentlyContinue
Write-Host "Built $output with $compiler (target $target)"
Write-Host 'Rebuild the app afterwards so dev\ picks up the new bridge: powershell -ExecutionPolicy Bypass -File .\build.ps1'
