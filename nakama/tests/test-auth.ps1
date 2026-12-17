# Security checks for the Nakama modules. Defaults target local Docker; pass -BaseUrl, -ServerKey and
# -HttpKey to test the deployed server. Prints PASS/FAIL per check, never the keys or tokens.
param(
    [string]$BaseUrl = "http://127.0.0.1:7350",
    [string]$ServerKey = "local-server-key",
    [string]$HttpKey = "local-http-key"
)
$ErrorActionPreference = "Continue"
$results = @()
function Check([string]$Name, [bool]$Passed, [string]$Detail = "") {
    $script:results += [pscustomobject]@{ Check = $Name; Result = $(if ($Passed) { "PASS" } else { "FAIL" }); Detail = $Detail }
}
function Status($Block) {
    try { $r = & $Block; return @{ Code = 200; Body = $r } }
    catch { return @{ Code = [int]$_.Exception.Response.StatusCode; Body = $null } }
}
$basic = "Basic " + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("${ServerKey}:"))

# 1. A client using the public server_key can't sign in with a made-up custom ID.
$r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/account/authenticate/custom?create=true" -Headers @{ Authorization = $basic } -ContentType "application/json" -Body '{"id":"attacker-chosen-id-123"}' }
Check "Direct custom sign-in is rejected" ($r.Code -ne 200) "HTTP $($r.Code)"

# 2. Device sign-in (another way to create accounts) is rejected too.
$r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/account/authenticate/device?create=true" -Headers @{ Authorization = $basic } -ContentType "application/json" -Body '{"id":"device-id-1234567890"}' }
Check "Direct device sign-in is rejected" ($r.Code -ne 200) "HTTP $($r.Code)"

# 3. issue_session with a wrong http_key fails.
$r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/rpc/issue_session?unwrap&http_key=wrong-key" -ContentType "application/json" -Body '{"sub":"test-sub-123456"}' }
Check "issue_session with a wrong http_key is rejected" ($r.Code -ne 200) "HTTP $($r.Code)"

# 4. issue_session with the real http_key returns a token.
$r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/rpc/issue_session?unwrap&http_key=$HttpKey" -ContentType "application/json" -Body '{"sub":"test-sub-123456","displayName":"tester"}' }
$token = if ($r.Body) { $r.Body.token } else { $null }
Check "issue_session with the http_key returns a token" ([bool]$token) "HTTP $($r.Code), exp in $(if ($r.Body) { $r.Body.exp - [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() } else { '?' }) s"

# 5. The same Cognito user always maps to the same Nakama account.
$r2 = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/rpc/issue_session?unwrap&http_key=$HttpKey" -ContentType "application/json" -Body '{"sub":"test-sub-123456"}' }
Check "Same sub gives the same Nakama user" ($r.Body -and $r2.Body -and $r.Body.userId -eq $r2.Body.userId)

# 6. A signed-in client can't call issue_session to mint tokens for other users.
if ($token) {
    $bearer = @{ Authorization = "Bearer $token" }
    $r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/rpc/issue_session?unwrap" -Headers $bearer -ContentType "application/json" -Body '{"sub":"someone-else-123456"}' }
    Check "issue_session refuses client sessions" ($r.Code -ne 200) "HTTP $($r.Code)"

    # 7. The issued session works for normal client calls.
    $r = Status { Invoke-RestMethod -Method Get -Uri "$BaseUrl/v2/account" -Headers $bearer }
    Check "Issued token works for the account API" ($r.Code -eq 200 -and $r.Body.user.display_name -eq "tester") "display name: $($r.Body.user.display_name)"

    # 8. find_match returns a match ID.
    $r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/rpc/find_match?unwrap" -Headers $bearer -ContentType "application/json" -Body '{}' }
    Check "find_match returns the shared match" ([bool]($r.Body -and $r.Body.matchId)) "HTTP $($r.Code)"
}

# 9. Invalid sub is rejected.
$r = Status { Invoke-RestMethod -Method Post -Uri "$BaseUrl/v2/rpc/issue_session?unwrap&http_key=$HttpKey" -ContentType "application/json" -Body '{"sub":"x"}' }
Check "issue_session rejects an invalid sub" ($r.Code -ne 200) "HTTP $($r.Code)"

$results | Format-Table -AutoSize | Out-String -Width 200

