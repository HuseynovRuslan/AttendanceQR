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

  Only the three CI jobs that main's ruleset requires are judged (-Checks): another app's check on the same commit neither
  holds the answer back nor turns it red. A network failure or a GitHub 5xx is tried again five times before giving up; a
  403 is a rate limit only when GitHub says so (Retry-After, or X-RateLimit-Remaining 0) — any other 403 is a token that
  may not read this repository, and is reported as such.

  The token is never printed or logged.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File ops\owner-pc\Wait-CiGreen.ps1 -Sha 584858d52ae097efeec3f9f7df4ff3d58103d798
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Sha,
    [string]$Repository = 'HuseynovRuslan/AttendanceQR',
    [int]$Minutes = 25,
    # The job names of .github/workflows/ci.yml, as main's ruleset (docs/github/main-ruleset.json) requires them.
    [string[]]$Checks = @('Backend tests', 'Frontend typecheck, build and tests', 'Release scripts (shellcheck and gate tests)'),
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

# filter=latest: a re-run job counts by its newest run, not by the one that failed before it.
$uri = "https://api.github.com/repos/$Repository/commits/$Sha/check-runs?filter=latest&per_page=100"
$etag = $null
$runs = @()
$until = [DateTime]::UtcNow.AddMinutes($Minutes)
$lastLine = ''
$misses = 0
while ([DateTime]::UtcNow -lt $until) {
    $h = $headers.Clone()
    if ($etag) { $h['If-None-Match'] = $etag }
    try {
        $resp = Invoke-WebRequest -Uri $uri -Headers $h -UseBasicParsing -TimeoutSec 20
        $etag = $resp.Headers['ETag']
        $runs = @(($resp.Content | ConvertFrom-Json).check_runs)
        $misses = 0
    } catch {
        # No Response at all is a network failure (DNS, a dropped connection, our own 20 s time-out).
        $response = $_.Exception.Response
        $status = 0
        $retryAfter = $null; $remaining = $null; $reset = $null
        if ($null -ne $response) {
            $status = [int]$response.StatusCode
            $retryAfter = $response.Headers['Retry-After']
            $remaining = $response.Headers['X-RateLimit-Remaining']
            $reset = $response.Headers['X-RateLimit-Reset']
        }
        if ($status -eq 304) { Start-Sleep -Seconds 45; continue }        # unchanged, and free
        if (($status -eq 403 -or $status -eq 429) -and $retryAfter) {
            $wait = [Math]::Max(5, [int]$retryAfter)
            Say "GitHub asks to slow down; waiting $wait s"
            Start-Sleep -Seconds ([Math]::Min($wait, 900)); continue
        }
        if (($status -eq 403 -or $status -eq 429) -and $remaining -eq '0' -and $reset) {
            $wait = [Math]::Max(5, [int]([DateTimeOffset]::FromUnixTimeSeconds([long]$reset) - [DateTimeOffset]::UtcNow).TotalSeconds + 5)
            Say "GitHub's API limit is used up; waiting $wait s for its reset"
            Start-Sleep -Seconds ([Math]::Min($wait, 900)); continue
        }
        if ($status -eq 0 -or $status -ge 500) {
            $misses++
            if ($misses -le 5) {
                Say "GitHub did not answer (HTTP $status); asking again in 30 s ($misses of 5)"
                Start-Sleep -Seconds 30; continue
            }
        }
        if ($status -eq 401 -or $status -eq 403) {
            Say "GitHub refused the token (HTTP $status): it may have expired or may not read $Repository - see docs/github-main-guard.md"
        } elseif ($status -eq 404 -or $status -eq 422) {
            Say "GitHub does not know commit $Sha in $Repository (HTTP $status)"
        } else {
            Say "GitHub could not be asked: HTTP $status"
        }
        exit 13
    }
    # One run per required job: the newest. The same commit pushed and opened as a PR runs CI twice, under the same names.
    $ours = @(foreach ($name in $Checks) {
        $runs | Where-Object { $_.name -eq $name } | Sort-Object { [long]$_.id } -Descending | Select-Object -First 1
    })
    $done = @($ours | Where-Object { $_.status -eq 'completed' })
    $line = '{0} of {1} checks finished' -f $done.Count, $Checks.Count
    if ($line -ne $lastLine) { Say $line; $lastLine = $line }
    if ($done.Count -eq $Checks.Count) {
        $done | ForEach-Object { Say ('  {0}: {1}' -f $_.name, $_.conclusion) }
        if (@($done | Where-Object { $_.conclusion -ne 'success' }).Count -gt 0) { Say 'NOT GREEN'; exit 11 }
        Say 'ALL GREEN'; exit 0
    }
    Start-Sleep -Seconds 45
}
Say "CI did not finish within $Minutes minutes"
exit 12
