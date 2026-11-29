# Checks index.json the way Coder will use it. Run by CI on every pull request; run it locally too:
#   pwsh ./scripts/validate.ps1        (Windows PowerShell 5.1 works too)
# Every entry must: have the required fields, a unique publisher.name, an https download, and a
# SHA-256 that matches the package. The package must be a zip (or .vsix) holding a package.json whose
# publisher, name and version match the entry, contributing something Coder uses (color themes,
# snippets or a program), with every file path staying inside the package, and at most 64 MB. An
# extension with a program must be verified and list one package per platform ("platforms").
param([string]$Index)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
if (-not $Index) { $Index = Join-Path (Split-Path -Parent $PSScriptRoot) 'index.json' } # $PSScriptRoot is empty in 5.1 parameter defaults

$MaxBytes = 64MB
$problems = [System.Collections.Generic.List[string]]::new()
function Problem([string]$where, [string]$what) { $problems.Add("${where}: $what") }

# JSON with // and /* */ comments and trailing commas (VS Code's snippet files), in any PowerShell.
function ConvertFrom-Jsonc([string]$text) {
  $out = [Text.StringBuilder]::new()
  $i = 0
  while ($i -lt $text.Length) {
    $c = $text[$i]
    if ($c -eq '"') {
      $end = $i + 1
      while ($end -lt $text.Length -and $text[$end] -ne '"') { if ($text[$end] -eq '\') { $end++ }; $end++ }
      [void]$out.Append($text, $i, [Math]::Min($end + 1, $text.Length) - $i); $i = $end + 1
    }
    elseif ($c -eq '/' -and $i + 1 -lt $text.Length -and $text[$i + 1] -eq '/') { while ($i -lt $text.Length -and $text[$i] -ne "`n") { $i++ } }
    elseif ($c -eq '/' -and $i + 1 -lt $text.Length -and $text[$i + 1] -eq '*') { $close = $text.IndexOf('*/', $i + 2); $i = if ($close -lt 0) { $text.Length } else { $close + 2 } }
    else { [void]$out.Append($c); $i++ }
  }
  # A comma followed only by whitespace and a closing bracket. Strings were copied as is, so check outside them.
  $clean = [Text.StringBuilder]::new()
  $s = $out.ToString(); $i = 0
  while ($i -lt $s.Length) {
    $c = $s[$i]
    if ($c -eq '"') {
      $end = $i + 1
      while ($end -lt $s.Length -and $s[$end] -ne '"') { if ($s[$end] -eq '\') { $end++ }; $end++ }
      [void]$clean.Append($s, $i, [Math]::Min($end + 1, $s.Length) - $i); $i = $end + 1; continue
    }
    if ($c -eq ',') {
      $next = $i + 1
      while ($next -lt $s.Length -and [char]::IsWhiteSpace($s[$next])) { $next++ }
      if ($next -lt $s.Length -and ($s[$next] -eq '}' -or $s[$next] -eq ']')) { $i++; continue }
    }
    [void]$clean.Append($c); $i++
  }
  $clean.ToString() | ConvertFrom-Json
}

# Checks one package (the entry's, or one platform's): download, checksum, safe paths, the manifest, and
# every file the manifest points to.
function Test-Package($id, $entry, [string]$rid, [string]$download, [string]$sha256) {
  $label = if ($rid) { "$id ($rid)" } else { $id }
  if ($download -notmatch '^https://') { Problem $label 'download must be an https address'; return }
  if ($sha256 -notmatch '^[0-9A-Fa-f]{64}$') { Problem $label 'sha256 must be 64 hex characters'; return }

  $package = Join-Path $work "$id-$rid.zip"
  try { Invoke-WebRequest -Uri $download -OutFile $package -UserAgent 'coder-registry-validate' -MaximumRedirection 5 -UseBasicParsing }
  catch { Problem $label "download failed: $($_.Exception.Message)"; return }
  if ((Get-Item $package).Length -gt $MaxBytes) { Problem $label 'package is larger than 64 MB'; return }
  $hash = (Get-FileHash $package -Algorithm SHA256).Hash
  if ($hash -ne $sha256.ToUpperInvariant()) { Problem $label "sha256 is $hash, the index says $sha256"; return }

  try { $zip = [IO.Compression.ZipFile]::OpenRead($package) } catch { Problem $label 'package is not a zip'; return }
  try {
    $prefix = if ($zip.Entries | Where-Object FullName -eq 'extension/package.json') { 'extension/' } else { '' }
    foreach ($file in $zip.Entries) {
      $name = $file.FullName.Replace('\', '/')
      if ($name.StartsWith('/') -or $name -match '(^|/)\.\.(/|$)' -or $name -match '^[A-Za-z]:') { Problem $label "unsafe path in package: $name" }
    }
    $manifest = $zip.Entries | Where-Object FullName -eq "${prefix}package.json" | Select-Object -First 1
    if ($null -eq $manifest) { Problem $label 'package has no package.json (at its root or in extension/)'; return }
    $reader = [IO.StreamReader]::new($manifest.Open())
    try { $pkg = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    if ("$($pkg.publisher).$($pkg.name)" -ne $id) { Problem $label "package.json is $($pkg.publisher).$($pkg.name)" }
    if ($pkg.version -ne $entry.version) { Problem $label "package.json version is $($pkg.version), the index says $($entry.version)" }

    $entries = $zip.Entries
    $has = { param([string]$relative) $null -ne ($entries | Where-Object FullName -eq ($prefix + ($relative -replace '^\./', '')).Replace('\', '/') | Select-Object -First 1) }
    $themes = @($pkg.contributes.themes | Where-Object { $_ })
    $snippets = @($pkg.contributes.snippets | Where-Object { $_ })
    $program = $pkg.coder.program
    $servers = @($pkg.coder.languageServers | Where-Object { $_ })
    if ($themes.Count -eq 0 -and $snippets.Count -eq 0 -and $null -eq $program -and $servers.Count -eq 0) { Problem $label 'contributes nothing Coder uses yet (contributes.themes, contributes.snippets, coder.program or coder.languageServers)' }

    # A language server runs code too (Coder installs its npm packages and runs them with Node.js): only
    # verified entries may bring one, every package at an exact version, and its script inside them.
    foreach ($server in $servers) {
      if (-not $entry.verified) { Problem $label 'only verified entries may include a language server' }
      if ($server.program -eq $true) {
        # It runs the extension's own program (checked with coder.program above), not an npm package.
        if ([string]::IsNullOrWhiteSpace($server.name)) { Problem $label 'a language server has no "name"' }
        if (@($server.languages).Count -eq 0) { Problem $label "language server $($server.name) has no languages" }
        if ($null -eq $program) { Problem $label "language server $($server.name) runs the extension's program, but there is no coder.program" }
        continue
      }
      foreach ($field in 'name', 'script') { if ([string]::IsNullOrWhiteSpace($server.$field)) { Problem $label "a language server has no `"$field`"" } }
      if (@($server.languages).Count -eq 0) { Problem $label "language server $($server.name) has no languages" }
      if (@($server.npm).Count -eq 0) { Problem $label "language server $($server.name) has no npm packages" }
      foreach ($npm in @($server.npm)) {
        if ($npm -notmatch '^(@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*@\d+\.\d+\.\d+$') { Problem $label "npm package $npm must be name@x.y.z (an exact version)" }
      }
      if ("$($server.script)" -match '\.\.' -or "$($server.script)" -match '^[\\/]|^[A-Za-z]:') { Problem $label "language server script $($server.script) must be a path inside node_modules" }
      elseif (@($server.npm | ForEach-Object { ($_ -replace '@\d+\.\d+\.\d+$', '') }) -notcontains (($server.script -split '/')[0..($(if ($server.script.StartsWith('@')) { 1 } else { 0 }))] -join '/')) {
        Problem $label "language server script $($server.script) is not in one of its npm packages"
      }
    }
    foreach ($theme in $themes) {
      if (-not (& $has $theme.path)) { Problem $label "theme file $($theme.path) is not in the package" }
    }
    foreach ($snippet in $snippets) {
      $path = ($prefix + ("$($snippet.path)" -replace '^\./', '')).Replace('\', '/')
      $file = $zip.Entries | Where-Object FullName -eq $path | Select-Object -First 1
      if (-not $file) { Problem $label "snippet file $($snippet.path) is not in the package"; continue }
      # Snippet files may have comments and trailing commas, as in VS Code: parse them the way Coder does.
      $reader = [IO.StreamReader]::new($file.Open())
      try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
      try {
        $snippetJson = ConvertFrom-Jsonc $text
        $usable = @($snippetJson.PSObject.Properties | Where-Object { $_.Value -is [pscustomobject] -and $null -ne $_.Value.prefix -and $null -ne $_.Value.body })
        if ($usable.Count -eq 0) { Problem $label "snippet file $($snippet.path) has no snippet with a prefix and a body" }
      }
      catch { Problem $label "snippet file $($snippet.path) is not valid JSON: $($_.Exception.Message)" }
    }

    # A program runs on users' machines: only verified entries, built per platform, may ship one.
    if ($null -ne $program) {
      if (-not $entry.program) { Problem $label 'the package has a program (coder.program): the entry needs "program": true' }
      if (-not $entry.verified) { Problem $label 'only verified entries may include a program' }
      if (-not $rid) { Problem $label 'an extension with a program lists its packages per platform ("platforms")' }
      elseif (-not $program.$rid) { Problem $label "coder.program has no program for $rid" }
      elseif (-not (& $has $program.$rid)) { Problem $label "the program $($program.$rid) is not in the package" }
    }
    elseif ($entry.program) { Problem $label '"program": true, but the package has no coder.program' }
  }
  finally { $zip.Dispose() }
  Write-Output "ok  $label $($entry.version)"
}

$json = Get-Content -Raw $Index | ConvertFrom-Json
if ($null -eq $json.extensions) { throw 'index.json needs an "extensions" array.' }

$seen = @{}
$work = Join-Path ([IO.Path]::GetTempPath()) "coder-registry-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
  foreach ($entry in $json.extensions) {
    $id = "$($entry.publisher).$($entry.name)"
    $before = $problems.Count
    foreach ($field in 'publisher', 'name', 'displayName', 'description', 'version') {
      if ([string]::IsNullOrWhiteSpace($entry.$field)) { Problem $id "missing `"$field`"" }
    }
    if ($entry.publisher -notmatch '^[a-z0-9][a-z0-9-]*$' -or $entry.name -notmatch '^[a-z0-9][a-z0-9-]*$') { Problem $id 'publisher and name use lowercase letters, digits and dashes' }
    if ($seen.ContainsKey($id)) { Problem $id 'listed twice' }
    $seen[$id] = $true
    if ($entry.version -notmatch '^\d+\.\d+\.\d+$') { Problem $id 'version must look like 1.2.3' }

    # Coder shows the README on the extension's page before it is installed, from this address.
    if ([string]::IsNullOrWhiteSpace($entry.readme)) { Problem $id 'missing "readme" (the https address of its README.md, shown before installing)' }
    elseif ($entry.readme -notmatch '^https://') { Problem $id 'readme must be an https address' }
    else {
      try { Invoke-WebRequest -Uri $entry.readme -Method Head -UserAgent 'coder-registry-validate' -MaximumRedirection 5 -UseBasicParsing | Out-Null }
      catch { Problem $id "readme can't be read: $($_.Exception.Message)" }
    }

    $platforms = @(if ($entry.platforms) { $entry.platforms.PSObject.Properties })
    if ($platforms.Count -eq 0) {
      foreach ($field in 'download', 'sha256') {
        if ([string]::IsNullOrWhiteSpace($entry.$field)) { Problem $id "missing `"$field`" (or `"platforms`")" }
      }
    }
    if ($problems.Count -gt $before) { continue }

    if ($platforms.Count -gt 0) {
      foreach ($platform in $platforms) {
        if ($platform.Name -notmatch '^(win|linux|osx)-(x64|arm64|x86)$') { Problem $id "unknown platform $($platform.Name)"; continue }
        Test-Package $id $entry $platform.Name $platform.Value.download $platform.Value.sha256
      }
    }
    else {
      Test-Package $id $entry '' $entry.download $entry.sha256
    }
  }
}
finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }

if ($problems.Count -gt 0) {
  $problems | ForEach-Object { Write-Output "FAIL $_" }
  exit 1
}
Write-Output "index.json is valid: $(@($json.extensions).Count) extension(s)."
