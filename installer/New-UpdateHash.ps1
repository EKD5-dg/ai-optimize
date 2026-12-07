# 为指定版本的 Inno 安装包生成独立 SHA-256 资产。
# 发布时必须把 .exe 与生成的 .exe.sha256 一起上传到同一个 GitHub Release。
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(\.\d+)?$')]
    [string]$Version,

    [string]$DistDirectory = (Join-Path $PSScriptRoot '..\dist')
)

$ErrorActionPreference = 'Stop'
$resolvedDist = (Resolve-Path -LiteralPath $DistDirectory).Path
$assetName = "AiOptimize-Setup-$Version.exe"
$installerPath = Join-Path $resolvedDist $assetName

if (-not (Test-Path -LiteralPath $installerPath -PathType Leaf)) {
    throw "找不到安装包：$installerPath"
}

$hash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
$checksumPath = "$installerPath.sha256"
$content = "$hash  $assetName`n"
[System.IO.File]::WriteAllText($checksumPath, $content, [System.Text.Encoding]::ASCII)

[pscustomobject]@{
    Installer = $installerPath
    Checksum  = $checksumPath
    SHA256    = $hash
}
