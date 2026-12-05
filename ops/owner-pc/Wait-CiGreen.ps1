<#
.SYNOPSIS
  Waits until GitHub's CI for one commit has finished, and says whether all of it passed.

.DESCRIPTION
  Faza 1.1. Used before a production deploy: the release helper on the server checks the commit is main's tip, this checks
  that CI ran on that very commit and passed. Exit codes: 0 all green, 11 something failed, 12 not finished in time,
  13 GitHub could not be asked.

  With the read-only token saved by Save-GitHubReadToken.ps1 it uses GitHub's authenticated limit (5,000 an hour for the
  token). Without one it still works, on the shared 60-an-hour limit of this IP address, and says so. It asks every
  45 seconds, sends If-None-Match so an unchanged answer does not count against the limit, stops as soon as everything has
  finished, and when GitHub says the limit is used up it waits for the reset GitHub announces instead of failing.

  The token is never printed or logged.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File ops\owner-pc\Wait-CiGreen.ps1 -Sha 584858d52ae097efeec3f9f7df4ff3d58103d798
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Sha,
    [string]$Repository = 'HuseynovRuslan/AttendanceQR',
    [int]$Minutes = 25,
    [int]$ExpectedChecks = 3,
    [string]$TokenPath = (Join-Path $HOME '.qrlog\github-ro.token')
)
$ErrorActionPreference = 'Stop'
function Say([string]$t) { Write-Output ('{0} {1}' -f ([DateTime]::UtcNow.AddHours(4)).ToString('HH:mm:ss'), $t) }

$headers = @{ Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28'; 'User-Agent' = 'qrlog-owner-pc' }
if (Test-Path $TokenPath) {
    $secure = Get-Content $TokenPath | ConvertTo-SecureString
    $headers.Authorization = 'Bearer ' + [Net.NetworkCredential]::new('', $secure).Password
    Say 'asking GitHub with the saved read-only token'
} else {
    Say "no saved token ($TokenPath): asking without one, on this IP address's shared 60-an-hour limit"
}

$uri = "https://api.github.com/repos/$Repository/commits/$Sha/check-runs?per_page=50"
$etag = $null
$until = [DateTime]::UtcNow.AddMinutes($Minutes)
$lastLine = ''
while ([DateTime]::UtcNow -lt $until) {
    $h = $headers.Clone()
    if ($etag) { $h['If-None-Match'] = $etag }
    try {
        $resp = Invoke-WebRequest -Uri $uri -Headers $h -UseBasicParsing -TimeoutSec 20
        $etag = $resp.Headers['ETag']
        $runs = @(($resp.Content | ConvertFrom-Json).check_runs)
    } catch {
        $status = [int]($_.Exception.Response.StatusCode)
        if ($status -eq 304) { Start-Sleep -Seconds 45; continue }        # unchanged, and free
        $reset = $_.Exception.Response.Headers['X-RateLimit-Reset']
        if (($status -eq 403 -or $status -eq 429) -and $reset) {
            $wait = [Math]::Max(5, [int]([DateTimeOffset]::FromUnixTimeSeconds([long]$reset) - [DateTimeOffset]::UtcNow).TotalSeconds + 5)
            Say "GitHub's API limit is used up; waiting $wait s for its reset"
            Start-Sleep -Seconds ([Math]::Min($wait, 900)); continue
        }
        Say "GitHub could not be asked: HTTP $status"
        exit 13
    }
    $done = @($runs | Where-Object { $_.status -eq 'completed' })
    $line = '{0} of {1} checks finished' -f $done.Count, [Math]::Max($runs.Count, $ExpectedChecks)
    if ($line -ne $lastLine) { Say $line; $lastLine = $line }
    if ($runs.Count -ge $ExpectedChecks -and $done.Count -eq $runs.Count) {
        $runs | ForEach-Object { Say ('  {0}: {1}' -f $_.name, $_.conclusion) }
        if (@($runs | Where-Object { $_.conclusion -ne 'success' }).Count -gt 0) { Say 'NOT GREEN'; exit 11 }
        Say 'ALL GREEN'; exit 0
    }
    Start-Sleep -Seconds 45
}
Say "CI did not finish within $Minutes minutes"
exit 12
