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
try {
    $repo = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository" -Headers $headers -TimeoutSec 20
    $limit = Invoke-RestMethod -Uri 'https://api.github.com/rate_limit' -Headers $headers -TimeoutSec 20
} catch {
    throw "GitHub refused the token: $($_.Exception.Message). Nothing was saved."
} finally {
    $plain = $null
}
if ($repo.permissions.push -or $repo.permissions.admin) {
    Write-Warning 'This token can WRITE to the repository. The deploy scripts need read-only; consider a token without write permissions.'
}

New-Item -ItemType Directory -Force (Split-Path $Path) | Out-Null
$secure | ConvertFrom-SecureString | Set-Content -Path $Path -Encoding ASCII
# Only this user may read the file at all (the content is DPAPI-encrypted for this user anyway).
icacls $Path /inheritance:r /grant:r "$($env:USERNAME):(R,W)" | Out-Null

Write-Output ("Saved to {0}. API limit with this token: {1} requests/hour ({2} left)." -f $Path, $limit.resources.core.limit, $limit.resources.core.remaining)
