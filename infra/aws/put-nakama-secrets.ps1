# Creates Nakama's keys and passwords once and stores them in SSM Parameter Store as SecureStrings
# (free AWS-managed aws/ssm key). Existing values are kept unless -Rotate is given. Nothing is printed.
#
#   /kingdom-stack/nakama/<Name>              all server secrets, read by deploy-nakama.ps1
#   /kingdom-stack/<stage>/config/Nakama/*    what the API needs (loaded through KS_SSM_CONFIG_PATH):
#       HttpKey    secret, for the server-to-server issue_session RPC
#       ServerKey  not secret (clients may embed it), stored for convenience
#       BaseUrl    https://ws.kingdomstack.org
param(
    [string]$Profile = "careflow",
    [string]$Region = "us-east-1",
    [string[]]$Stages = @("dev"),
    [string]$Domain = "ws.kingdomstack.org",
    [switch]$Rotate
)
$ErrorActionPreference = "Stop"

function New-Secret([int]$Bytes = 32) {
    $buffer = [byte[]]::new($Bytes)
    # RandomNumberGenerator.Create() works in both Windows PowerShell 5.1 and PowerShell 7.
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($buffer) } finally { $rng.Dispose() }
    # URL- and shell-safe characters only.
    return ([Convert]::ToBase64String($buffer)).TrimEnd("=").Replace("+", "-").Replace("/", "_")
}

function Test-Parameter([string]$Name) {
    $found = aws ssm get-parameters --profile $Profile --region $Region --names $Name --query "Parameters[0].Name" --output text
    return $found -eq $Name
}

function Get-Parameter([string]$Name) {
    return aws ssm get-parameter --profile $Profile --region $Region --name $Name --with-decryption --query "Parameter.Value" --output text
}

function Set-Parameter([string]$Name, [string]$Value, [string]$Type = "SecureString") {
    # Passed through a temporary file so the value never appears on a command line.
    $file = New-TemporaryFile
    try {
        [System.IO.File]::WriteAllText($file.FullName, $Value)
        aws ssm put-parameter --profile $Profile --region $Region --name $Name --type $Type `
            --value "file://$($file.FullName)" --overwrite --query "Version" --output text |
            ForEach-Object { Write-Host "Saved $Name (version $_)" }
    }
    finally {
        Remove-Item $file.FullName -Force
    }
}

$names = "HttpKey", "ServerKey", "SessionEncryptionKey", "RefreshEncryptionKey", "ConsolePassword", "ConsoleSigningKey", "PostgresPassword"
foreach ($name in $names) {
    $path = "/kingdom-stack/nakama/$name"
    if ($Rotate -or -not (Test-Parameter $path)) {
        Set-Parameter $path (New-Secret)
    }
    else {
        Write-Host "Kept $path"
    }
}

$httpKey = Get-Parameter "/kingdom-stack/nakama/HttpKey"
$serverKey = Get-Parameter "/kingdom-stack/nakama/ServerKey"
foreach ($stage in $Stages) {
    Set-Parameter "/kingdom-stack/$stage/config/Nakama/HttpKey" $httpKey
    Set-Parameter "/kingdom-stack/$stage/config/Nakama/ServerKey" $serverKey "String"
    Set-Parameter "/kingdom-stack/$stage/config/Nakama/BaseUrl" "https://$Domain" "String"
}
$httpKey = $null
$serverKey = $null
