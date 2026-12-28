#requires -Version 7
param([string]$SptDir = 'D:\SPT')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location $PSScriptRoot

dotnet run --project tests -c Release "-p:SptDir=$SptDir"
dotnet build src/Server -c Release -v q "-p:SptDir=$SptDir"
dotnet build src/Client -c Release -v q "-p:SptDir=$SptDir"

Remove-Item dist -Recurse -Force -ErrorAction Ignore
$server = New-Item -ItemType Directory 'dist/files/SPT_Runtime/user/mods/ArcaneSync'
$client = New-Item -ItemType Directory 'dist/files/BepInEx/patchers'
Copy-Item src/Server/bin/Release/net10.0/ArcaneSync.Server.dll, src/Server/config.json, LICENSE $server
Copy-Item src/Client/bin/Release/net10.0/ArcaneSync.Patcher.dll $client
$version = ([xml](Get-Content Directory.Build.props)).SelectSingleNode('//Version').InnerText
Compress-Archive dist/files/* "dist/ArcaneSync-$version.zip"
Get-ChildItem dist -Recurse -File | Select-Object Length, FullName
