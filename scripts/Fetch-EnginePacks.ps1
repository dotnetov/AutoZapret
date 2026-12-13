[CmdletBinding()]
param([string]$OutputDirectory = "$(Join-Path $PSScriptRoot '..\artifacts\engine-packs')")

$ErrorActionPreference = "Stop"
$packages = @(
    @{ Name = "flowseal-1.9.9d.zip"; Uri = "https://sourceforge.net/projects/flowseal.mirror/files/1.9.9d/zapret-discord-youtube-1.9.9d.zip/download"; Sha256 = "cca30a0c7a9327841047147af2c100024734855b9d18a4f9d84b81479afb2ef3" },
    @{ Name = "zapret-72.12.zip"; Uri = "https://github.com/bol-van/zapret/releases/download/v72.12/zapret-v72.12.zip"; Sha256 = "cf1c5615d876c48364c43ee2811f89b58dbcf93bee2fba867d0be3893ec8c0ce" },
    @{ Name = "zapret2-1.0.2.zip"; Uri = "https://github.com/bol-van/zapret2/releases/download/v1.0.2/zapret2-v1.0.2.zip"; Sha256 = "45f90e1c70db104a735cd0f99e5644cea84689bf05dadb498953f334999b1ebb" }
)

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
foreach ($package in $packages) {
    $target = Join-Path $OutputDirectory $package.Name
    Invoke-WebRequest -Uri $package.Uri -OutFile $target -UseBasicParsing
    $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $package.Sha256) {
        Remove-Item -LiteralPath $target -Force
        throw "SHA-256 mismatch for $($package.Name)"
    }
    Write-Host "Verified $($package.Name)"
}
