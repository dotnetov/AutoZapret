[CmdletBinding()]
param(
    [string]$Version = "1.7.2",
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root "artifacts"
$publish = Join-Path $artifacts "publish"
$app = Join-Path $publish "app"
$service = Join-Path $publish "service"

function Assert-DotNetSuccess([string]$Step) {
    if ($LASTEXITCODE -ne 0) {
        throw "$Step завершился с кодом $LASTEXITCODE."
    }
}

function Reset-ArtifactDirectory([string]$Path) {
    $artifactRoot = [System.IO.Path]::GetFullPath($artifacts).TrimEnd('\') + '\'
    $target = [System.IO.Path]::GetFullPath($Path).TrimEnd('\') + '\'
    if (-not $target.StartsWith($artifactRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Отказ очистки каталога вне artifacts: $target"
    }
    if (Test-Path -LiteralPath $Path) {
        Remove-Item -LiteralPath $Path -Recurse -Force
    }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
}

Reset-ArtifactDirectory $app
Reset-ArtifactDirectory $service
if (-not $SkipInstaller) {
    Reset-ArtifactDirectory (Join-Path $artifacts "installer")
}

dotnet test (Join-Path $root "tests\AutoZapret.Tests\AutoZapret.Tests.csproj") -c Release
Assert-DotNetSuccess "Тесты"
dotnet publish (Join-Path $root "src\AutoZapret.App\AutoZapret.App.csproj") -c Release -r win-x64 --self-contained true -o $app -p:PublishSingleFile=false -p:Version=$Version
Assert-DotNetSuccess "Публикация приложения"
dotnet publish (Join-Path $root "src\AutoZapret.Service\AutoZapret.Service.csproj") -c Release -r win-x64 --self-contained true -o $service -p:PublishSingleFile=false -p:Version=$Version
Assert-DotNetSuccess "Публикация службы"

if (-not $SkipInstaller) {
    dotnet build (Join-Path $root "installer\AutoZapret.Installer.wixproj") -c Release -p:Version=$Version -p:AppPublish="$app\" -p:ServicePublish="$service\" -o (Join-Path $artifacts "installer")
    Assert-DotNetSuccess "Сборка MSI"
}
