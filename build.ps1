param(
    [ValidateSet("Build", "Test", "Run", "Publish")]
    [string]$Action = "Build",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

# 本机 SDK 路径不写入仓库，未单独配置时使用环境变量或 PATH。
$localRoot = Join-Path $PSScriptRoot '.dotnet-root.local'
$sdkRoot = $env:DOTNET_ROOT
if (Test-Path -LiteralPath $localRoot -PathType Leaf) {
    $sdkRoot = (Get-Content -LiteralPath $localRoot -Raw).Trim()
}
$dotnetExe = if ($sdkRoot) { Join-Path $sdkRoot 'dotnet.exe' } else { 'dotnet' }

switch ($Action) {
    "Build" {
        & $dotnetExe build CellHub.sln -c $Configuration
    }
    "Test" {
        & $dotnetExe test tests\CellHub.Tests\CellHub.Tests.csproj -c $Configuration
    }
    "Run" {
        & $dotnetExe run --project src\CellHub.App\CellHub.App.csproj -c $Configuration
    }
    "Publish" {
        $outDir = Join-Path $PSScriptRoot "dist\CellHub-win-x64"
        & $dotnetExe publish src\CellHub.App\CellHub.App.csproj -c Release -r win-x64 --self-contained true -o $outDir
        Write-Host "[CellHub] 自包含便携版已发布到: $outDir" -ForegroundColor Green
    }
}
