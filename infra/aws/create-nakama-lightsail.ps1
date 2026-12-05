# Creates the always-on Nakama server (architecture D6): a Lightsail instance (2 GB, about $12 a month),
# a static IP (free while attached), firewall rules and an SSH key pair. Safe to re-run; existing
# pieces are left as they are.
#
# The SSH private key is saved to ~/.ssh/ks-nakama.pem (readable only by you) and never printed.
param(
    [string]$Profile = "careflow",
    [string]$Region = "us-east-1",
    # Lightsail names must be unique across resource types, so the instance and key pair differ.
    [string]$InstanceName = "ks-nakama-server",
    [string]$Bundle = "small_3_0",
    [string]$Blueprint = "ubuntu_24_04",
    [string]$KeyPairName = "ks-nakama"
)
$ErrorActionPreference = "Stop"
$aws = @("--profile", $Profile, "--region", $Region)
$keyPath = Join-Path $HOME ".ssh\ks-nakama.pem"
$staticIpName = "$InstanceName-ip"

# SSH key pair.
$existingKey = aws lightsail get-key-pairs @aws --query "keyPairs[?name=='$KeyPairName'].name" --output text
if (-not $existingKey) {
    New-Item -ItemType Directory -Force -Path (Split-Path $keyPath) | Out-Null
    $created = aws lightsail create-key-pair @aws --key-pair-name $KeyPairName --output json | ConvertFrom-Json
    [System.IO.File]::WriteAllText($keyPath, $created.privateKeyBase64.Replace("`r`n", "`n"))
    $created = $null
    # OpenSSH refuses keys that other users can read.
    icacls $keyPath /inheritance:r /grant:r "$($env:USERNAME):(R)" | Out-Null
    Write-Host "Created key pair $KeyPairName, private key saved to $keyPath"
}
elseif (-not (Test-Path $keyPath)) {
    throw "Key pair $KeyPairName exists in Lightsail but $keyPath is missing. Delete the key pair or restore the file."
}

# Instance.
$existingInstance = aws lightsail get-instances @aws --query "instances[?name=='$InstanceName'].name" --output text
if (-not $existingInstance) {
    $userData = (Get-Content (Join-Path $PSScriptRoot "..\..\nakama\deploy\setup-instance.sh") -Raw).Replace("`r`n", "`n")
    aws lightsail create-instances @aws --instance-names $InstanceName --availability-zone "${Region}a" `
        --blueprint-id $Blueprint --bundle-id $Bundle --key-pair-name $KeyPairName --user-data $userData `
        --tags key=project,value=kingdom-stack key=role,value=nakama --query "operations[0].status" --output text |
        ForEach-Object { Write-Host "Creating instance $InstanceName ($_)" }
    if ($LASTEXITCODE -ne 0) { throw "Creating the instance failed; see the error above." }
}

for ($i = 0; $i -lt 60; $i++) {
    $state = aws lightsail get-instance-state @aws --instance-name $InstanceName --query "state.name" --output text
    if ($state -eq "running") { break }
    Start-Sleep -Seconds 5
}
Write-Host "Instance state: $state"

# Static IP, so DNS keeps working across stops and replacements.
$existingIp = aws lightsail get-static-ips @aws --query "staticIps[?name=='$staticIpName'].name" --output text
if (-not $existingIp) {
    aws lightsail allocate-static-ip @aws --static-ip-name $staticIpName | Out-Null
}
$attachedTo = aws lightsail get-static-ip @aws --static-ip-name $staticIpName --query "staticIp.attachedTo" --output text
if ($attachedTo -ne $InstanceName) {
    aws lightsail attach-static-ip @aws --static-ip-name $staticIpName --instance-name $InstanceName | Out-Null
}
$ip = aws lightsail get-static-ip @aws --static-ip-name $staticIpName --query "staticIp.ipAddress" --output text

# Firewall: SSH (key only) for deploys, 80 for Let's Encrypt and the HTTPS redirect, 443 for clients.
# Nakama's own ports (7350, 7351) stay closed; Caddy proxies 443 to 7350 inside Docker.
$ports = '[{"fromPort":22,"toPort":22,"protocol":"tcp"},{"fromPort":80,"toPort":80,"protocol":"tcp"},{"fromPort":443,"toPort":443,"protocol":"tcp"}]'
$portsFile = New-TemporaryFile
[System.IO.File]::WriteAllText($portsFile.FullName, $ports)
aws lightsail put-instance-public-ports @aws --instance-name $InstanceName --port-infos "file://$($portsFile.FullName)" | Out-Null
Remove-Item $portsFile.FullName -Force

# Nightly snapshots (about $1-2 a month for the disk).
aws lightsail enable-add-on @aws --resource-name $InstanceName `
    --add-on-request "addOnType=AutoSnapshot,autoSnapshotAddOnRequest={snapshotTimeOfDay=08:00}" | Out-Null

Write-Host "Static IP: $ip"
Write-Host "Add a DNS record: ws.kingdomstack.org  A  $ip  (DNS only, not proxied)"
