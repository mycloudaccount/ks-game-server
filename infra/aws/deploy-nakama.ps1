# Builds the Nakama modules and deploys them with the Compose files to the Lightsail instance.
# Secrets are read from SSM, written to /opt/ks-nakama/.env on the server (mode 600) through SSH,
# and never printed or left on this machine.
param(
    [string]$Profile = "careflow",
    [string]$Region = "us-east-1",
    [string]$InstanceName = "ks-nakama-server",
    [string]$Domain = "ws.kingdomstack.org",
    [string]$KeyPath = (Join-Path $HOME ".ssh\ks-nakama.pem"),
    [string]$HostAddress
)
$ErrorActionPreference = "Stop"
$aws = @("--profile", $Profile, "--region", $Region)
$repo = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$deployDir = Join-Path $repo "nakama\deploy"
$modulesDir = Join-Path $repo "nakama\modules"

if (-not $HostAddress) {
    $HostAddress = aws lightsail get-static-ip @aws --static-ip-name "$InstanceName-ip" --query "staticIp.ipAddress" --output text
}
$target = "ubuntu@$HostAddress"
$sshOptions = @("-i", $KeyPath, "-o", "StrictHostKeyChecking=accept-new", "-o", "BatchMode=yes")

Push-Location $modulesDir
try {
    if (-not (Test-Path node_modules)) { npm ci }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "Module build failed." }
}
finally {
    Pop-Location
}

$ready = ssh @sshOptions $target "test -f /opt/ks-nakama/.setup-complete && echo ready"
if ($ready -ne "ready") { throw "The instance hasn't finished its first-boot setup yet. Try again in a minute." }

scp @sshOptions (Join-Path $deployDir "docker-compose.yml") (Join-Path $deployDir "Caddyfile") "${target}:/opt/ks-nakama/"
scp @sshOptions (Join-Path $modulesDir "build\index.js") "${target}:/opt/ks-nakama/modules/index.js"

# Build .env in memory and stream it over SSH's standard input.
$map = [ordered]@{
    HTTP_KEY = "HttpKey"; SERVER_KEY = "ServerKey"; SESSION_ENCRYPTION_KEY = "SessionEncryptionKey"
    REFRESH_ENCRYPTION_KEY = "RefreshEncryptionKey"; CONSOLE_PASSWORD = "ConsolePassword"
    CONSOLE_SIGNING_KEY = "ConsoleSigningKey"; POSTGRES_PASSWORD = "PostgresPassword"
}
$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("NAKAMA_DOMAIN=$Domain")
foreach ($entry in $map.GetEnumerator()) {
    $value = aws ssm get-parameter @aws --name "/kingdom-stack/nakama/$($entry.Value)" --with-decryption --query "Parameter.Value" --output text
    if (-not $value) { throw "Missing /kingdom-stack/nakama/$($entry.Value). Run put-nakama-secrets.ps1 first." }
    $lines.Add("$($entry.Key)=$value")
}
($lines -join "`n") + "`n" | ssh @sshOptions $target "umask 077 && tr -d '\r' > /opt/ks-nakama/.env"
$lines = $null

ssh @sshOptions $target "cd /opt/ks-nakama && docker compose pull --quiet && docker compose up -d --remove-orphans && docker compose restart nakama && docker compose ps --format 'table {{.Service}}\t{{.Status}}'"
if ($LASTEXITCODE -ne 0) { throw "docker compose failed on the server." }
Write-Host "Deployed to $HostAddress ($Domain)"
