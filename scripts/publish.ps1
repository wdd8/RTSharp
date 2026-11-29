param(
    [Parameter(Mandatory=$true, Position=0)]
    [string]$Rid,
    [switch]$SelfContained
)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest
$pwd = Get-Location

$scFlag = if ($SelfContained) { "--self-contained" } else { "--no-self-contained" }
$outDir = if ($SelfContained) { "$Rid-self-contained" } else { $Rid }

dotnet publish ./src/RTSharp -c Release -r $Rid $scFlag -o $outDir
dotnet publish ./src/plugins/RTSharp.AutoIntegrify.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/AutoIntegrify')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/plugins/RTSharp.CrossSeed.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/CrossSeed')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/plugins/RTSharp.MassTrackerRewrite.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/MassTrackerRewrite')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/plugins/RTSharp.ColoredRatio.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/ColoredRatio')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/plugins/RTSharp.ServerScriptPlayground.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/ServerScriptPlayground')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/plugins/RTSharp.ReleaseFilters.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/ReleaseFilters')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/rtorrent/RTSharp.DataProvider.Rtorrent.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/DataProvider.Rtorrent')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/qbittorrent/RTSharp.DataProvider.Qbittorrent.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/DataProvider.Qbittorrent')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"
dotnet publish ./src/transmission/RTSharp.DataProvider.Transmission.Plugin -c Release -r $Rid --no-self-contained -o "$(Join-Path $pwd $outDir 'plugins/DataProvider.Transmission')" /p:ScriptsDir="$(Join-Path $pwd 'scripts')/"

Remove-Item "$outDir/*.xml" -Force -ErrorAction SilentlyContinue

Remove-Item "$outDir/plugins/*/*.xml" -Force -ErrorAction SilentlyContinue
Remove-Item "$outDir/plugins/*/*.runtimeconfig.json" -Force -ErrorAction SilentlyContinue
