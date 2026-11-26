# Checks index.json the way Coder will use it. Run by CI on every pull request; run it locally too:
#   pwsh ./scripts/validate.ps1
# Every entry must: have the required fields, a unique publisher.name, an https download, and a
# SHA-256 that matches the package. The package must be a zip (or .vsix) holding a package.json whose
# publisher, name and version match the entry, contributing something Coder uses (color themes), with
# every file path staying inside the package, and at most 64 MB.
param([string]$Index = ([IO.Path]::Combine($PSScriptRoot, '..', 'index.json')))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$MaxBytes = 64MB
$problems = [System.Collections.Generic.List[string]]::new()
function Problem([string]$where, [string]$what) { $problems.Add("${where}: $what") }

$json = Get-Content -Raw $Index | ConvertFrom-Json
if ($null -eq $json.extensions) { throw 'index.json needs an "extensions" array.' }

$seen = @{}
$work = Join-Path ([IO.Path]::GetTempPath()) "coder-registry-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
  foreach ($entry in $json.extensions) {
    $id = "$($entry.publisher).$($entry.name)"
    foreach ($field in 'publisher', 'name', 'displayName', 'description', 'version', 'download', 'sha256') {
      if ([string]::IsNullOrWhiteSpace($entry.$field)) { Problem $id "missing `"$field`"" }
    }
    if ($entry.publisher -notmatch '^[a-z0-9][a-z0-9-]*$' -or $entry.name -notmatch '^[a-z0-9][a-z0-9-]*$') { Problem $id 'publisher and name use lowercase letters, digits and dashes' }
    if ($seen.ContainsKey($id)) { Problem $id 'listed twice' }
    $seen[$id] = $true
    if ($entry.version -notmatch '^\d+\.\d+\.\d+$') { Problem $id 'version must look like 1.2.3' }
    if ($entry.download -notmatch '^https://') { Problem $id 'download must be an https address' }
    if ($entry.sha256 -notmatch '^[0-9A-Fa-f]{64}$') { Problem $id 'sha256 must be 64 hex characters' }
    if ($problems.Count -gt 0 -and $problems[-1].StartsWith("${id}:")) { continue }

    $package = Join-Path $work "$id.zip"
    try { Invoke-WebRequest -Uri $entry.download -OutFile $package -UserAgent 'coder-registry-validate' -MaximumRedirection 5 }
    catch { Problem $id "download failed: $($_.Exception.Message)"; continue }
    if ((Get-Item $package).Length -gt $MaxBytes) { Problem $id 'package is larger than 64 MB'; continue }
    $hash = (Get-FileHash $package -Algorithm SHA256).Hash
    if ($hash -ne $entry.sha256.ToUpperInvariant()) { Problem $id "sha256 is $hash, the index says $($entry.sha256)"; continue }

    try { $zip = [IO.Compression.ZipFile]::OpenRead($package) } catch { Problem $id 'package is not a zip'; continue }
    try {
      $prefix = if ($zip.Entries | Where-Object FullName -eq 'extension/package.json') { 'extension/' } else { '' }
      foreach ($file in $zip.Entries) {
        $name = $file.FullName.Replace('\', '/')
        if ($name.StartsWith('/') -or $name -match '(^|/)\.\.(/|$)' -or $name -match '^[A-Za-z]:') { Problem $id "unsafe path in package: $name" }
      }
      $manifest = $zip.Entries | Where-Object FullName -eq "${prefix}package.json" | Select-Object -First 1
      if ($null -eq $manifest) { Problem $id 'package has no package.json (at its root or in extension/)'; continue }
      $reader = [IO.StreamReader]::new($manifest.Open())
      try { $pkg = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
      if ("$($pkg.publisher).$($pkg.name)" -ne $id) { Problem $id "package.json is $($pkg.publisher).$($pkg.name)" }
      if ($pkg.version -ne $entry.version) { Problem $id "package.json version is $($pkg.version), the index says $($entry.version)" }
      $themes = @($pkg.contributes.themes)
      if ($themes.Count -eq 0) { Problem $id 'contributes nothing Coder uses yet (contributes.themes)' }
      foreach ($theme in $themes) {
        $path = ($prefix + ($theme.path -replace '^\./', '')).Replace('\', '/')
        if (-not ($zip.Entries | Where-Object FullName -eq $path)) { Problem $id "theme file $($theme.path) is not in the package" }
      }
    }
    finally { $zip.Dispose() }
    Write-Output "ok  $id $($entry.version)"
  }
}
finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }

if ($problems.Count -gt 0) {
  $problems | ForEach-Object { Write-Output "FAIL $_" }
  exit 1
}
Write-Output "index.json is valid: $($json.extensions.Count) extension(s)."
