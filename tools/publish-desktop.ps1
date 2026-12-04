[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$manifest = Join-Path $repository 'desktop/SecretChats/native/Cargo.toml'
$target = 'x86_64-pc-windows-msvc'
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ((Test-Path -LiteralPath $destination) -and (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1)) {
    throw "Choose an empty output directory: $destination"
}

$metadataJson = cargo metadata --locked --format-version 1 --filter-platform $target --manifest-path $manifest
if ($LASTEXITCODE -ne 0) { throw 'Cargo metadata failed.' }
$metadata = $metadataJson | ConvertFrom-Json

cargo build --locked --release --target $target --manifest-path $manifest
if ($LASTEXITCODE -ne 0) { throw 'Secret Chat native build failed.' }
$library = Join-Path $metadata.target_directory "$target/release/messenger_secret.dll"

$project = Join-Path $repository 'desktop/MessengerDesktop.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained false --nologo -o $destination "-p:SecretChatNativeLibrary=$library"
if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }

$licenseDirectory = Join-Path $destination 'SecretChatLicenses'
New-Item -ItemType Directory -Path $licenseDirectory | Out-Null
Copy-Item -LiteralPath (Join-Path $repository 'LICENSE') -Destination $destination
$notices = foreach ($package in ($metadata.packages | Where-Object source | Sort-Object name, version)) {
    $packageFolder = Split-Path -Parent $package.manifest_path
    $licenseFiles = @(Get-ChildItem -LiteralPath $packageFolder -File | Where-Object Name -Match '^(LICENSE|COPYING|NOTICE)([-._]|$)')
    if ($package.license_file) {
        $explicitLicense = Get-Item -LiteralPath (Join-Path $packageFolder $package.license_file)
        $licenseFiles = @($licenseFiles + $explicitLicense | Sort-Object FullName -Unique)
    }
    if ($licenseFiles.Count -eq 0 -and $package.name -in @('matrix-pickle','matrix-pickle-derive') -and $package.version -eq '0.2.3') {
        # Both published crates omit the repository-level license from their crates.io archives.
        $licenseFiles = @(Get-Item -LiteralPath (Join-Path (Split-Path -Parent $manifest) 'licenses/matrix-pickle-0.2.3-LICENSE'))
    }
    if ($licenseFiles.Count -eq 0) { throw "No license text was found for $($package.name) $($package.version)." }
    $name = "$($package.name)-$($package.version)"
    $packageDestination = Join-Path $licenseDirectory $name
    New-Item -ItemType Directory -Path $packageDestination | Out-Null
    Copy-Item -LiteralPath $licenseFiles.FullName -Destination $packageDestination
    "$name | $($package.license)"
}
$notices | Set-Content -LiteralPath (Join-Path $licenseDirectory 'DEPENDENCIES.txt') -Encoding utf8

dotnet (Join-Path $destination 'MessengerDesktop.dll') --check-secret-native
if ($LASTEXITCODE -ne 0) { throw 'The packaged Secret Chat library could not be loaded.' }
Write-Output "Published Desktop x64 to $destination"
