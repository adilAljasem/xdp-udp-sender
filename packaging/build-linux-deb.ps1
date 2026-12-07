param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$projDir = Split-Path -Parent $PSScriptRoot
$projFile = Join-Path $projDir "XdpUdpSender.csproj"
$publishDir = Join-Path $projDir "publish\linux-x64"

Write-Host "1/2 Publishing standalone linux-x64 binary..."
dotnet publish $projFile -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -o $publishDir

Write-Host "2/2 Building .deb package in WSL..."
wsl --cd $projDir -- bash -lc "sed -i 's/\r$//' packaging/build-deb.sh && bash packaging/build-deb.sh '$Version' './publish/linux-x64/XdpUdpSender' './dist'"

Write-Host "Done! Package ready at: $projDir\dist\xdp-udp-sender_${Version}_amd64.deb"
