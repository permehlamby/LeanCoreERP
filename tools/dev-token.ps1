# Mints a development JWT for the finance-core API (HS256, issuer financecore-dev, audience financecore-api).
# Works only against an API started with Auth__DevSigningKey set to the same key. Never use it for production.
# Usage: .\tools\dev-token.ps1 -Key '<same 32+ chars as Auth__DevSigningKey>' -Tenant 5cc71228-3c61-4821-bab9-4e60468a0fb5
param(
    [Parameter(Mandatory)][string]$Key,
    [Parameter(Mandatory)][string]$Tenant,
    [string]$Subject = 'dev-user',
    [string[]]$Permissions = @('read.config', 'read.ledger', 'journal.post', 'journal.reverse', 'write.config', 'write.master', 'vat.read'),
    [int]$Hours = 8
)
if ($Key.Length -lt 32) { throw 'The key must be at least 32 characters.' }
function ConvertTo-B64Url([byte[]]$bytes) { [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
$header = @{ alg = 'HS256'; typ = 'JWT' } | ConvertTo-Json -Compress
$now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$payload = [ordered]@{
    iss = 'financecore-dev'; aud = 'financecore-api'; sub = $Subject; tenant_id = $Tenant
    permissions = $Permissions; iat = $now; nbf = $now; exp = $now + 3600 * $Hours
} | ConvertTo-Json -Compress
$unsigned = (ConvertTo-B64Url ([Text.Encoding]::UTF8.GetBytes($header))) + '.' + (ConvertTo-B64Url ([Text.Encoding]::UTF8.GetBytes($payload)))
$hmac = New-Object System.Security.Cryptography.HMACSHA256 (, [Text.Encoding]::UTF8.GetBytes($Key))
$signature = ConvertTo-B64Url ($hmac.ComputeHash([Text.Encoding]::ASCII.GetBytes($unsigned)))
$unsigned + '.' + $signature
