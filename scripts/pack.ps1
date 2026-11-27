# Packs a folder holding package.json (like packages/your-theme) into <publisher>.<name>-<version>.zip
# and prints the SHA-256 to put in index.json.
#   pwsh ./scripts/pack.ps1 packages/your-theme        (Windows PowerShell 5.1 works too)
param([Parameter(Mandatory)][string]$Folder, [string]$OutDir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
# Windows PowerShell leaves $PSScriptRoot empty in parameter defaults, and .NET resolves relative paths
# against its own current directory rather than PowerShell's: resolve both here.
if (-not $OutDir) { $OutDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist' }
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
$source = (Resolve-Path $Folder).Path
$pkg = Get-Content -Raw ([IO.Path]::Combine($source, 'package.json')) | ConvertFrom-Json
New-Item -ItemType Directory -Force $OutDir | Out-Null
$zip = [IO.Path]::GetFullPath([IO.Path]::Combine($OutDir, "$($pkg.publisher).$($pkg.name)-$($pkg.version).zip"))
Remove-Item $zip -ErrorAction SilentlyContinue

# Entries named with forward slashes, files in a stable order, so the same folder packs the same way.
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
  foreach ($file in Get-ChildItem $source -Recurse -File | Sort-Object FullName) {
    $name = $file.FullName.Substring($source.Length).TrimStart('\', '/').Replace('\', '/')
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Optimal')
  }
}
finally { $archive.Dispose() }

"package: $zip"
"sha256:  $((Get-FileHash $zip -Algorithm SHA256).Hash)"
