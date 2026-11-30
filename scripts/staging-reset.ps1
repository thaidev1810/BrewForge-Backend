# RF-05: rebuilds staging from scratch - an empty database, the schema of db/migrations and the seed.
# Every row and upload of the staging volumes is lost.
#
#   .\scripts\staging-reset.ps1
#
# Needs Docker and a .env.staging next to docker-compose.staging.yml (copy .env.staging.example).

# Docker writes its progress to stderr; Windows PowerShell would treat it as an error under 'Stop',
# so failures are detected from the exit codes instead.
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$compose = Join-Path $root 'docker-compose.staging.yml'
$envFile = Join-Path $root '.env.staging'
if (-not (Test-Path $envFile)) { throw "Missing $envFile - copy .env.staging.example and set the secrets." }

docker compose -f $compose --env-file $envFile down -v
if ($LASTEXITCODE -ne 0) { throw 'docker compose down failed.' }
docker compose -f $compose --env-file $envFile up -d --build
if ($LASTEXITCODE -ne 0) { throw 'docker compose up failed.' }

$port = (Select-String -Path $envFile -Pattern '^STAGING_PORT=(\d+)').Matches.Groups[1].Value
if (-not $port) { $port = '5180' }
$url = "http://localhost:$port/api/v1/system/info"
for ($i = 0; $i -lt 90; $i++) {
    try { Invoke-RestMethod $url | Out-Null; Write-Output "Staging is up: http://localhost:$port (Swagger: /swagger)"; exit 0 }
    catch { Start-Sleep -Seconds 2 }
}
throw "Staging did not answer on $url - see: docker compose -f docker-compose.staging.yml logs api"
