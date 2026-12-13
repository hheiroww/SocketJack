param(
    [string]$Commit = 'HEAD'
)

$ErrorActionPreference = 'Stop'
$repo = Join-Path $PSScriptRoot '..'
$tracked = @(git -C $repo ls-tree -r --name-only $Commit)
if ($LASTEXITCODE -ne 0) { throw 'Could not read the public release source tree.' }

$unityPaths = '^(\.github/workflows/unity\.ya?ml$|SocketJack\.Unity(?:[./]|$)|Examples/Unity|docs/(?:Unity|branding/(?:asset-store/|socketjack-unity))|tools/(?:Unity|[a-z]+-Unity))|\.unitypackage$'
$blocked = @($tracked | Where-Object { $_ -match $unityPaths })
if ($blocked.Count -gt 0) {
    throw 'The public release source tree contains disallowed SocketJack Unity paths. Keep the paid asset in its private source repository.'
}
