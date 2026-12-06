$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Add-Type -Path (Join-Path $PSScriptRoot 'IconArtwork.cs') -ReferencedAssemblies System.Drawing
[IconArtwork]::Generate((Join-Path $root 'assets'))
Write-Host 'Generated application and tray icons.'
