[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CssRoot,
    [string]$CssRuntimeVersion = '10.0.3',
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $CssRoot).Path
$plugins = Join-Path (Split-Path -Parent $PSScriptRoot) 'plugins'
foreach ($module in 'MatchCalls','ProTeams','BotBuy','NadeSystem','PlayerKnifeCustomizer') {
    $project = Join-Path $plugins "$module/$module.csproj"
    & $Dotnet build $project -c Release --nologo "-p:CssRoot=$root" "-p:CssRuntimeVersion=$CssRuntimeVersion" '-p:UseSharedCompilation=false'
    if ($LASTEXITCODE -ne 0) { throw "$module did not build" }
}
