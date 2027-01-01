param(
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$Proj = Join-Path $RepoRoot "src\Mcc.BotServer\Mcc.BotServer.csproj"

if ($FrameworkDependent) {
    $OutDir = Join-Path $RepoRoot "artifacts\publish\$Runtime-fd"
    dotnet publish $Proj `
        -c Release `
        -r $Runtime `
        --self-contained false `
        -p:PublishSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $OutDir
} else {
    $OutDir = Join-Path $RepoRoot "artifacts\publish\$Runtime"
    dotnet publish $Proj `
        -c Release `
        -r $Runtime `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:PublishTrimmed=true `
        -p:TrimMode=partial `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $OutDir
}

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Get-ChildItem $OutDir | Select-Object Name, @{Name="SizeMB"; Expression={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
