# Compile le plugin et cree dist/mangarr_<version>.zip
# Avec -Repository, cree aussi dist/manifest.json, le catalogue que lit Jellyfin.
param([string]$Tag, [string]$Repository, [string]$Changelog = '', [string]$Previous)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$version = "$(([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version)"
if ($Tag -and $Tag -ne "v$version") { throw "Le tag $Tag ne correspond pas a la version $version" }
$build = 'dist/build'
if (Test-Path dist) { Remove-Item -Recurse -Force dist }
dotnet build src/Jellyfin.Plugin.Mangarr -c Release -o $build
if ($LASTEXITCODE -ne 0) { exit 1 }

$folder = "dist/Mangarr_$version"
New-Item -ItemType Directory $folder | Out-Null
Copy-Item "$build/Jellyfin.Plugin.Mangarr.dll" $folder
$plugin = [ordered]@{
    guid        = '6d0f4c9e-3a57-4b0e-9d5c-2f1b8e7a64c3'
    name        = 'Mangarr'
    description = 'Rechercher et demander des mangas depuis Jellyfin.'
    overview    = 'Demandes de mangas'
    owner       = 'Tristan BARON'
    category    = 'General'
}
$release = [ordered]@{
    version   = $version
    changelog = $Changelog
    targetAbi = '12.4.0.0'
    timestamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
}
$meta = $plugin + $release + [ordered]@{ status = 'Active'; autoUpdate = $false; assemblies = @('Jellyfin.Plugin.Mangarr.dll') }
[IO.File]::WriteAllText("$PSScriptRoot/$folder/meta.json", ($meta | ConvertTo-Json))
$zip = "dist/mangarr_$version.zip"
Compress-Archive "$folder/*" $zip
Remove-Item -Recurse -Force $build

if ($Repository) {
    $release.sourceUrl = "https://github.com/$Repository/releases/download/v$version/mangarr_$version.zip"
    $release.checksum = (Get-FileHash $zip -Algorithm MD5).Hash.ToLowerInvariant() # format impose par Jellyfin
    $older = @()
    if ($Previous -and (Test-Path $Previous)) {
        $catalog = Get-Content $Previous -Raw | ConvertFrom-Json
        $older = @(@($catalog)[0].versions | Where-Object { $_.version -ne $version })
    }
    $plugin.versions = @($release) + $older
    [IO.File]::WriteAllText("$PSScriptRoot/dist/manifest.json", (ConvertTo-Json -InputObject @($plugin) -Depth 5))
}
Write-Output $zip
