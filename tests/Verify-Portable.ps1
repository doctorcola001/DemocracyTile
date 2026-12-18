$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
dotnet build "$root\DemocracyCT.csproj" -c Release
if ($LASTEXITCODE) { throw 'Build failed' }
$work = Join-Path ([System.IO.Path]::GetTempPath()) ('DemocracyTile-check-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
$major = (dotnet --version).Split('.')[0]
$assembly = [System.Security.SecurityElement]::Escape("$root\bin\Release\net9.0-windows\win-x64\DemocracyTile.dll")
@"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net$major.0-windows</TargetFramework><OutputType>WinExe</OutputType><UseWPF>true</UseWPF><UseWindowsForms>true</UseWindowsForms><ImplicitUsings>enable</ImplicitUsings><AssemblyName>TileUiCheck</AssemblyName></PropertyGroup><ItemGroup><Reference Include="DemocracyTile"><HintPath>$assembly</HintPath></Reference></ItemGroup></Project>
"@ | Set-Content "$work\Check.csproj"
Copy-Item "$PSScriptRoot\Verify.cs" "$work\Program.cs"
dotnet run --project "$work\Check.csproj" -- "$root\bin\verification-2.0"
if ($LASTEXITCODE) { throw "Verification failed; workspace: $work" }
Get-Content "$root\bin\verification-2.0\checks.txt"
Write-Output "Isolated test workspace: $work"
