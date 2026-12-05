<#
.SYNOPSIS
  Stores a READ-ONLY GitHub token for the deploy scripts on this computer, encrypted for this Windows user (DPAPI).

.DESCRIPTION
  Faza 1.1: the deploy scripts asked GitHub's API, without a token, whether CI was green. Unauthenticated, GitHub allows
  60 requests an hour per IP address, shared by everything on this computer. On 04.12.2026 that ran out twice, and a deploy
  waited 8 minutes for it. With a token the limit is 5,000 an hour, for this token alone.

  The token is a fine-grained personal access token for this one repository, with read-only permissions:
    Repository access : Only select repositories -> AttendanceQR
    Permissions       : Actions, Checks (where offered) and Commit statuses: Read-only (GitHub adds Metadata: Read-only)
    Expiration        : 90 days
  Never use the token Git Credential Manager holds for `git push`: that one can write to the repository.

  The token is typed (or pasted) at a hidden prompt. It is never shown, logged, or written in clear anywhere. The file
  holds it encrypted with Windows DPAPI for the current user, so only this Windows account on this computer can read it.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File ops\owner-pc\Save-GitHubReadToken.ps1
#>
[CmdletBinding()]
param(
    [string]$Repository = 'HuseynovRuslan/AttendanceQR',
    [string]$Path = (Join-Path $HOME '.qrlog\github-ro.token')
)
$ErrorActionPreference = 'Stop'

$secure = Read-Host -AsSecureString "GitHub read-only token for $Repository (hidden)"
$plain = [Net.NetworkCredential]::new('', $secure).Password
if ([string]::IsNullOrWhiteSpace($plain)) { throw 'No token was entered.' }

# Prove it works before keeping it: one read of the repository and of the rate limit it gives.
$headers = @{ Authorization = "Bearer $plain"; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28'; 'User-Agent' = 'qrlog-owner-pc' }
$classic = $plain.StartsWith('ghp_')
try {
    $repoResp = Invoke-WebRequest -Uri "https://api.github.com/repos/$Repository" -Headers $headers -UseBasicParsing -TimeoutSec 20
    $limit = Invoke-RestMethod -Uri 'https://api.github.com/rate_limit' -Headers $headers -TimeoutSec 20
} catch {
    throw "GitHub refused the token: $($_.Exception.Message). Nothing was saved."
} finally {
    $plain = $null
}
# What the TOKEN may do. (The repository's own «permissions» field is the owner's role, not the token's, so it says
# nothing here.) A classic token names its scopes; a fine-grained one cannot be inspected through the API.
if ($classic) {
    $scopes = "$($repoResp.Headers['X-OAuth-Scopes'])"
    if ($scopes -match '(^|[ ,])(repo|public_repo|workflow|admin:[a-z_]+|write:[a-z_]+|delete_repo)($|[ ,])') {
        Write-Warning "This classic token has the scopes «$scopes» and can WRITE. Make a token without scopes (enough while the repository is public) or a fine-grained read-only one."
    } else {
        Write-Output 'Classic token without write scopes: it can only read public data — enough while the repository is public.'
    }
} else {
    Write-Output 'Fine-grained token: GitHub does not show its permissions to the API. Check that it has only Read-only permissions for AttendanceQR.'
}

New-Item -ItemType Directory -Force (Split-Path $Path) | Out-Null
$secure | ConvertFrom-SecureString | Set-Content -Path $Path -Encoding ASCII
# Only this user may read the file at all (the content is DPAPI-encrypted for this user anyway). By SID, not by name:
# a name with a space, a domain account, or a renamed account all resolve the same way.
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
icacls $Path /inheritance:r /grant:r "*${sid}:(R,W)" | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Warning "Could not restrict who may read $Path (icacls exit $LASTEXITCODE). The token in it is still encrypted for this Windows user only."
}

Write-Output ("Saved to {0}. API limit with this token: {1} requests/hour ({2} left)." -f $Path, $limit.resources.core.limit, $limit.resources.core.remaining)
