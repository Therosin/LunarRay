param(
    [Parameter(Mandatory = $true)][string]$ClientDir,
    [Parameter(Mandatory = $true)][string]$ServerDir,
    [Parameter(Mandatory = $true)][string]$OutputDir,
    [Parameter(Mandatory = $true)][string]$ArchivePath,
    [Parameter(Mandatory = $true)][string]$RepositoryRoot,
    [Parameter(Mandatory = $true)][string]$RuntimeIdentifier,
    [Parameter(Mandatory = $true)][string]$ClientExecutable,
    [Parameter(Mandatory = $true)][string]$ServerExecutable
)

$ErrorActionPreference = 'Stop'

function Get-RelativePath([string]$Root, [string]$FullName) {
    return $FullName.Substring($Root.Length).TrimStart('\', '/')
}

function Test-ArchiveFile($File) {
    return $File.Extension -notin '.pdb', '.xml'
}

function Copy-Tree([string]$Source, [string]$Destination) {
    $sourceRoot = (Resolve-Path -LiteralPath $Source).Path
    foreach ($file in Get-ChildItem -LiteralPath $sourceRoot -Recurse -File) {
        if (-not (Test-ArchiveFile $file)) { continue }
        $relative = Get-RelativePath $sourceRoot $file.FullName
        $target = Join-Path $Destination $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    }
}

function Copy-PackageDirectory([string]$Name) {
    $source = Join-Path $RepositoryRoot (Join-Path 'package' $Name)
    if (-not (Test-Path -LiteralPath $source)) { return }
    $target = Join-Path (Join-Path $OutputDir 'package') $Name
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    # Use LiteralPath: repository roots can contain wildcard metacharacters such as [ ].
    Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $target -Recurse -Force
    }
}

if (Test-Path -LiteralPath $OutputDir) { Remove-Item -LiteralPath $OutputDir -Recurse -Force }
if (Test-Path -LiteralPath $ArchivePath) { Remove-Item -LiteralPath $ArchivePath -Force }

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
Copy-Tree $ClientDir $OutputDir

$serverRoot = (Resolve-Path -LiteralPath $ServerDir).Path
foreach ($file in Get-ChildItem -LiteralPath $serverRoot -Recurse -File) {
    if (-not (Test-ArchiveFile $file)) { continue }
    $relative = Get-RelativePath $serverRoot $file.FullName
    $target = Join-Path $OutputDir $relative
    if (Test-Path -LiteralPath $target) {
        $clientHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        $serverHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        if ($clientHash -ne $serverHash) {
            throw "Conflicting publish output for '$relative': client and server produced different files. Refusing to overwrite."
        }
        continue
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
}

Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'engine.toml') -Destination (Join-Path $OutputDir 'engine.toml') -Force
foreach ($packageDirectory in @('Assets', 'Scripts')) {
    Copy-PackageDirectory $packageDirectory
}

# Ship an empty writable data root; never package local worlds, logs or player identity.
$dataTarget = Join-Path (Join-Path $OutputDir 'package') 'data'
New-Item -ItemType Directory -Force -Path $dataTarget | Out-Null
$dataKeep = Join-Path $RepositoryRoot 'package/data/.gitkeep'
if (Test-Path -LiteralPath $dataKeep) {
    Copy-Item -LiteralPath $dataKeep -Destination (Join-Path $dataTarget '.gitkeep') -Force
}

# Framework-dependent publish carries all RID folders; keep only the target native set.
$runtimeRoot = Join-Path $OutputDir 'runtimes'
if (Test-Path -LiteralPath $runtimeRoot) {
    Get-ChildItem -LiteralPath $runtimeRoot -Directory |
        Where-Object { $_.Name -ne $RuntimeIdentifier } |
        Remove-Item -Recurse -Force
}

foreach ($required in @($ClientExecutable, $ServerExecutable, 'LunarRay.dll', 'LunarRay.Server.dll',
        'engine.toml', 'package/Assets', 'package/Scripts', 'package/data')) {
    $path = Join-Path $OutputDir $required
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Distribution is missing required path: $required"
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $OutputDir,
    $ArchivePath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
Write-Host "Assembled $ArchivePath"
