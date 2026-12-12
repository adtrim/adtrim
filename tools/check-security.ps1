# Looks for published security fixes that the components shipped with AdTrim do not have yet.
#
# The installer carries its own .NET runtime, FFmpeg and media libraries, so neither Windows
# Update nor Dependabot covers them. This compares the exact pinned versions with:
#   - the OSV vulnerability database, by source commit, for every library in sources.lock.json
#   - security advisories published in those libraries' own GitHub repositories
#   - newer FFmpeg point releases of the bundled series, which often precede their CVE entries
#   - .NET servicing releases marked as security releases
#   - NuGet's vulnerability data
#
# It runs daily on GitHub (security-check.yml) and before every installer build (installer.cmd).
# A finding is resolved by updating the component, or by adding its ID and the reason it does not
# affect AdTrim to security-reviewed.json.
#
# Exit codes: 0 nothing open, 1 open findings, 2 something could not be checked.

[CmdletBinding()]
param(
    [string]$SourcesPath,
    [string]$ProjectPath,
    [string]$ReviewedPath
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = Split-Path $PSScriptRoot -Parent
if (-not $SourcesPath) { $SourcesPath = Join-Path $PSScriptRoot 'native\sources.lock.json' }
if (-not $ProjectPath) { $ProjectPath = Join-Path $root 'src\AdTrim\AdTrim.csproj' }
if (-not $ReviewedPath) { $ReviewedPath = Join-Path $PSScriptRoot 'security-reviewed.json' }

$reviewed = @{}
foreach ($entry in (Get-Content -LiteralPath $ReviewedPath -Raw | ConvertFrom-Json)) {
    if (-not $entry.id -or -not $entry.reason) { throw 'Every entry in security-reviewed.json needs an id and a reason.' }
    $reviewed[$entry.id] = $entry.reason
}
$used = @{}
$findings = New-Object System.Collections.Generic.List[string]
$unchecked = New-Object System.Collections.Generic.List[string]

function Add-Finding([string]$component, [string[]]$ids, [string]$summary) {
    foreach ($id in $ids) { if ($id -and $reviewed.ContainsKey($id)) { $used[$id] = $true; return } }
    $findings.Add("${component}: $($ids[0]) $summary")
}

# A source that cannot be reached must not look like a clean result.
function Invoke-Check([string]$name, [scriptblock]$check) {
    try { & $check } catch { $unchecked.Add("${name}: $($_.Exception.Message)") }
}

function Get-RemoteTags([string]$repository, [string]$pattern) {
    $lines = @(git ls-remote --tags "https://github.com/$repository.git" $pattern)
    if ($LASTEXITCODE -ne 0) { throw "git could not list the tags of $repository." }
    $tags = @{}
    foreach ($line in $lines) {
        $sha, $ref = $line -split "`t", 2
        $name = $ref -replace '^refs/tags/', ''
        # The ^{} line of an annotated tag names the commit; a plain tag has only the first line.
        if ($name.EndsWith('^{}')) { $tags[$name.Substring(0, $name.Length - 3)] = $sha }
        elseif (-not $tags.ContainsKey($name)) { $tags[$name] = $sha }
    }
    return $tags
}

$headers = @{ 'User-Agent' = 'security-check' }
if ($env:GITHUB_TOKEN) { $headers.Authorization = "Bearer $env:GITHUB_TOKEN" }
$sources = Get-Content -LiteralPath $SourcesPath -Raw | ConvertFrom-Json

foreach ($source in $sources) {
    if ($source.commit -notmatch '^[0-9a-f]{40}$') { throw "$($source.name) has no full commit in $SourcesPath." }
    Invoke-Check "$($source.name) (OSV)" {
        $body = @{ commit = $source.commit }
        do {
            $reply = Invoke-RestMethod 'https://api.osv.dev/v1/query' -Method Post -ContentType 'application/json' -Body ($body | ConvertTo-Json) -TimeoutSec 60
            foreach ($vuln in $reply.vulns) {
                $summary = if ($vuln.summary) { $vuln.summary } else { ($vuln.details -split "`n")[0] }
                if ($summary.Length -gt 160) { $summary = $summary.Substring(0, 160) + '...' }
                Add-Finding $source.name (@($vuln.id) + @($vuln.aliases)) $summary
            }
            $body.page_token = $reply.next_page_token
        } while ($reply.next_page_token)
    }
    # OSV misses advisories that have no CVE or no commit range.
    if ($source.url -match '^https://codeload\.github\.com/([^/]+/[^/]+)/') {
        $repository = $Matches[1]
        Invoke-Check "$($source.name) (advisories)" {
            $advisories = Invoke-RestMethod "https://api.github.com/repos/$repository/security-advisories?per_page=100&sort=published&direction=desc" -Headers $headers -TimeoutSec 60
            foreach ($advisory in $advisories) {
                if ([datetime]$advisory.published_at -lt [datetime]$source.committed) { continue }
                Add-Finding $source.name @($advisory.ghsa_id, $advisory.cve_id) $advisory.summary
            }
        }
    }
}

Invoke-Check 'FFmpeg releases' {
    $commit = ($sources | Where-Object name -eq 'ffmpeg').commit
    $tags = Get-RemoteTags 'FFmpeg/FFmpeg' 'n*'
    $current = $tags.Keys | Where-Object { $tags[$_] -eq $commit -and $_ -match '^n\d+\.\d+(\.\d+)?$' } | Select-Object -First 1
    if (-not $current) { throw "The pinned commit $commit is not an FFmpeg release." }
    $version = [version]$current.Substring(1)
    foreach ($tag in $tags.Keys) {
        if ($tag -notmatch '^n\d+\.\d+\.\d+$') { continue }
        $other = [version]$tag.Substring(1)
        if ($other.Major -eq $version.Major -and $other.Minor -eq $version.Minor -and $other.Build -gt $version.Build) {
            Add-Finding 'ffmpeg' @("FFmpeg $other") "is available; AdTrim bundles $version."
        }
    }
}

Invoke-Check '.NET runtime' {
    if ((Get-Content -LiteralPath $ProjectPath -Raw) -notmatch '<RuntimeFrameworkVersion>(\d+)\.(\d+)\.(\d+)</RuntimeFrameworkVersion>') {
        throw "$ProjectPath does not pin RuntimeFrameworkVersion."
    }
    $channel = "$($Matches[1]).$($Matches[2])"
    $pinned = [version]"$channel.$($Matches[3])"
    $metadata = Invoke-RestMethod "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json" -TimeoutSec 60
    if ($metadata.'support-phase' -eq 'eol') { Add-Finding '.NET' @(".NET $channel") 'is no longer supported.' }
    foreach ($release in $metadata.releases) {
        if ($release.security -and $release.'release-version' -match '^\d+\.\d+\.\d+$' -and [version]$release.'release-version' -gt $pinned) {
            Add-Finding '.NET' @(".NET $($release.'release-version')") "is a security release; AdTrim bundles $pinned."
        }
    }
}

Invoke-Check 'NuGet packages' {
    $solution = Join-Path $root 'AdTrim.sln'
    $json = dotnet list $solution package --vulnerable --include-transitive --format json
    if ($LASTEXITCODE -ne 0) { throw "dotnet could not list packages. Run dotnet restore first. $json" }
    $report = ($json -join "`n") | ConvertFrom-Json
    $seen = @{}
    foreach ($framework in $report.projects.frameworks) {
        foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
            foreach ($vuln in $package.vulnerabilities) {
                $id = ($vuln.advisoryurl -split '/')[-1]
                if ($seen["$($package.id) $id"]) { continue }
                $seen["$($package.id) $id"] = $true
                Add-Finding $package.id @($id) "$($vuln.severity), version $($package.resolvedVersion)"
            }
        }
    }
}

foreach ($id in $reviewed.Keys | Sort-Object) {
    if ($used[$id]) { Write-Host "Reviewed, does not apply: $id - $($reviewed[$id])" }
    elseif ($unchecked.Count -eq 0) { Write-Host "No longer reported, can be removed from security-reviewed.json: $id" }
}
if ($findings.Count) {
    Write-Host "`nOpen security findings: $($findings.Count)"
    $findings | Sort-Object | ForEach-Object { Write-Host "  $_" }
}
if ($unchecked.Count) {
    Write-Host "`nCould not be checked:"
    $unchecked | ForEach-Object { Write-Host "  $_" }
}
if ($findings.Count) { exit 1 }
if ($unchecked.Count) { exit 2 }
Write-Host "`nNo open security findings for the shipped components."
exit 0
