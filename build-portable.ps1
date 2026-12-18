$ErrorActionPreference = 'Stop'
$version = ([xml](Get-Content "$PSScriptRoot\DemocracyCT.csproj" -Raw)).Project.PropertyGroup.Version
$portable = Join-Path $PSScriptRoot "bin\DemocracyTile-Portable-$version"
dotnet publish "$PSScriptRoot\DemocracyCT.csproj" -c Release
if ($LASTEXITCODE) { throw 'Portable publish failed' }
Compress-Archive -Path "$portable\DemocracyTile.exe", "$portable\Sounds", "$PSScriptRoot\LICENSE" -DestinationPath "$PSScriptRoot\bin\DemocracyTile-Portable-win-x64.zip" -Force

