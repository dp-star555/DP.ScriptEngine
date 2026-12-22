<#
.SYNOPSIS
    把脚本引擎打成 NuGet 包（引擎、Workspaces、WinForms / WPF 编辑器），输出到 artifacts/packages。
.DESCRIPTION
    版本取 Directory.Build.props 的 <Version>。使用方（DP.WorkFlow、DP.ActionEngine、DP.Foundation）把包放进各自的 vendor/packages。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Output = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/packages')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
foreach ($name in 'ScriptEngine', 'ScriptEngine.Workspaces', 'ScriptEngine.WinForms', 'ScriptEngine.Wpf') {
    & dotnet pack (Join-Path $root "src/$name/$name.csproj") -c $Configuration -o $Output --nologo
    if ($LASTEXITCODE -ne 0) { throw "Pack failed: $name" }
}
Get-ChildItem $Output -Filter '*.nupkg' | ForEach-Object {
    Write-Host ("{0} {1}" -f $_.Name, (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())
}
