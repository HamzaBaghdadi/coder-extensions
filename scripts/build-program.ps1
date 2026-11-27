# Builds an extension that includes a program: publishes the program for each platform (one trimmed,
# self-contained file, no .NET needed) and packs <publisher>.<name>-<version>-<platform>.zip for each,
# printing the "platforms" entry to put in index.json.
#   pwsh ./scripts/build-program.ps1 -Package packages/claude-code -Project programs/claude-code/ClaudeCode.csproj
#   (Windows PowerShell 5.1 works too.) Default platforms: win-x64; pass -Platforms win-x64,linux-x64,osx-arm64 for more.
param(
  [Parameter(Mandatory)][string]$Package,
  [Parameter(Mandatory)][string]$Project,
  [string[]]$Platforms = @('win-x64'),
  [string]$OutDir,
  # A .NET runtime patch to bundle (e.g. 10.0.7) instead of the SDK's latest; only for offline builds.
  [string]$RuntimeVersion
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $repo 'dist' }
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
$packageDir = (Resolve-Path $Package).Path
$projectPath = (Resolve-Path $Project).Path
$pkg = Get-Content -Raw (Join-Path $packageDir 'package.json') | ConvertFrom-Json
New-Item -ItemType Directory -Force $OutDir | Out-Null
$entries = [ordered]@{}

foreach ($rid in $Platforms) {
  $program = $pkg.coder.program.$rid
  if (-not $program) { throw "package.json has no coder.program for $rid" }

  $work = Join-Path ([IO.Path]::GetTempPath()) "coder-program-$rid-$([guid]::NewGuid().ToString('N'))"
  try {
    $publish = Join-Path $work 'publish'
    [string[]]$runtime = @()
    if ($RuntimeVersion) { $runtime += "-p:RuntimeFrameworkVersion=$RuntimeVersion" }
    & dotnet publish $projectPath -c Release -r $rid --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true `
      -p:DebugType=none -p:EnableCompressionInSingleFile=true @runtime -o $publish --artifacts-path (Join-Path $work 'artifacts') -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid" }
    $built = Get-ChildItem $publish -File | Where-Object { $_.Name -notlike '*.pdb' -and $_.Name -notlike '*.dbg' } | Select-Object -First 1
    if (-not $built) { throw "dotnet publish produced nothing for $rid" }

    # The package's own files (not a bin/ left from an earlier build), plus this platform's program.
    $zip = Join-Path $OutDir "$($pkg.publisher).$($pkg.name)-$($pkg.version)-$rid.zip"
    Remove-Item $zip -ErrorAction SilentlyContinue
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
    try {
      foreach ($file in Get-ChildItem $packageDir -Recurse -File | Where-Object { $_.FullName -notlike (Join-Path $packageDir 'bin*') } | Sort-Object FullName) {
        $name = $file.FullName.Substring($packageDir.Length).TrimStart('\', '/').Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Optimal')
      }
      $entry = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $built.FullName, $program.Replace('\', '/'), 'Optimal')
      $entry.ExternalAttributes = [Convert]::ToInt32('100755', 8) -shl 16 # executable on Linux and macOS
    }
    finally { $archive.Dispose() }

    $sha = (Get-FileHash $zip -Algorithm SHA256).Hash
    $entries[$rid] = [ordered]@{ download = "https://github.com/HamzaBaghdadi/coder-extensions/releases/download/$($pkg.publisher).$($pkg.name)-$($pkg.version)/$(Split-Path -Leaf $zip)"; sha256 = $sha }
    "{0,-12} {1} ({2:N1} MB)  sha256 {3}" -f $rid, $zip, ((Get-Item $zip).Length / 1MB), $sha
  }
  finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
}

''
'"platforms" for index.json:'
$entries | ConvertTo-Json -Depth 3
