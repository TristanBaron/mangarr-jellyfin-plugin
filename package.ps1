# Compile le plugin et cree dist/mangarr_<version>.zip
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version
$build = 'dist/build'
if (Test-Path dist) { Remove-Item -Recurse -Force dist }
dotnet build src/Jellyfin.Plugin.Mangarr -c Release -o $build
if ($LASTEXITCODE -ne 0) { exit 1 }

$folder = "dist/Mangarr_$version"
New-Item -ItemType Directory $folder | Out-Null
Copy-Item "$build/Jellyfin.Plugin.Mangarr.dll" $folder
$meta = [ordered]@{
    guid        = '6d0f4c9e-3a57-4b0e-9d5c-2f1b8e7a64c3'
    name        = 'Mangarr'
    description = 'Rechercher et demander des mangas depuis Jellyfin.'
    overview    = 'Demandes de mangas'
    owner       = 'Tristan BARON'
    category    = 'General'
    version     = $version
    targetAbi   = '12.4.0.0'
    changelog   = ''
    timestamp   = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    status      = 'Active'
    autoUpdate  = $false
    assemblies  = @('Jellyfin.Plugin.Mangarr.dll')
}
[IO.File]::WriteAllText("$PSScriptRoot/$folder/meta.json", ($meta | ConvertTo-Json))
Compress-Archive "$folder/*" "dist/mangarr_$version.zip"
Remove-Item -Recurse -Force $build
Write-Output "dist/mangarr_$version.zip"
