[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'stop', 'logs')]
    [string]$Action = 'up',

    [string]$SvnAddress = '127.0.0.1'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$compose = @('compose', '-p', 'svnhub-dev', '-f', (Join-Path $PSScriptRoot 'docker-compose.dev.yml'))
if ($Action -eq 'stop') {
    docker @compose stop
    exit $LASTEXITCODE
}
if ($Action -eq 'logs') {
    docker @compose logs --follow
    exit $LASTEXITCODE
}

$address = [ipaddress]::Parse($SvnAddress)
if ($address.AddressFamily -ne 'InterNetwork' -or $address.Equals([ipaddress]::Any)) {
    throw 'Use a specific IPv4 address for SVN, or 127.0.0.1 for local testing.'
}

if ((docker context show) -eq 'desktop-linux') {
    docker desktop start --timeout 120
    if ($LASTEXITCODE -ne 0) { throw 'Could not start Docker Desktop.' }
}

$previousAddress = $env:SVNHUB_DEV_SVN_ADDRESS
try {
    $env:SVNHUB_DEV_SVN_ADDRESS = $address.ToString()
    docker @compose up --build --wait --wait-timeout 90
    if ($LASTEXITCODE -ne 0) {
        docker @compose logs --tail 30
        throw 'Could not start the SvnHub development container.'
    }
}
finally {
    $env:SVNHUB_DEV_SVN_ADDRESS = $previousAddress
}

Write-Host 'SvnHub  http://127.0.0.1:8889/'
Write-Host "SVN     http://$($address):8890/svn/"
