# Copyright (c) 2026 Neil Colvin. MIT License. See LICENSE.
$ErrorActionPreference = 'Stop'
$version = '1.1.0-standby.1'
$tag = "v$version"
$sourceCommit = '4b8b08a0187786af2729542183c38966c046c4e8'
$packageName = "LgWebOsClient.$version.nupkg"
$packageSha = 'cbc210a51f01d7281b3ba20c670ac7bb72deed19f4d7e6c80c737a741907b744'
$dllHashes = @{
    'net472' = 'c2bb5955ca095d3954e6c1899b83f9f15f13f5b86764995e0b2d59325f23d3f1'
    'net10.0' = '774967c6fd3318ca08206470920fe8b701eead26fe7ad536723c7a6af013d865'
}
$xmlHash = 'e1b558f0aaa9b426e455e3df1fa092ce42eaa0bb6319f7250157b85a8954e7bb'

if ($env:GITHUB_REPOSITORY -cne 'oznetmaster/LgWebOsClient' -or
    $env:GITHUB_REF -cne "refs/heads/$env:RELEASE_DEFAULT_BRANCH") {
    throw 'Run this promotion only from the project default branch.'
}
$actualTag = (git rev-parse "refs/tags/$tag^{commit}").Trim()
if ($LASTEXITCODE -ne 0 -or $actualTag -cne $sourceCommit) { throw 'Unexpected source tag.' }
$release = gh api "repos/$env:GITHUB_REPOSITORY/releases/tags/$tag" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $release.draft -or !$release.prerelease -or $release.tag_name -cne $tag) {
    throw 'Expected the public reviewed pre-release.'
}
$asset = @($release.assets | Where-Object name -ceq $packageName)
if ($asset.Count -ne 1 -or $asset[0].digest -cne "sha256:$packageSha") { throw 'Unexpected release asset.' }
$work = New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP 'webos-standby-verification')
gh release download $tag --repo $env:GITHUB_REPOSITORY --pattern $packageName --dir $work.FullName
if ($LASTEXITCODE -ne 0) { throw 'Frozen package download failed.' }
$package = Join-Path $work.FullName $packageName
if ((Get-FileHash -LiteralPath $package).Hash -ine $packageSha) { throw 'Frozen package digest mismatch.' }

$zip = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $reader = [IO.StreamReader]::new($zip.GetEntry('LgWebOsClient.nuspec').Open())
    try { [xml]$spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $metadata = $spec.package.metadata
    if ($metadata.id -cne 'LgWebOsClient' -or $metadata.version -cne $version -or
        $metadata.repository.GetAttribute('commit') -cne $sourceCommit -or
        $metadata.repository.GetAttribute('url') -cne 'https://github.com/oznetmaster/LgWebOsClient') {
        throw 'Public source provenance does not match the package.'
    }
    foreach ($framework in $dllHashes.Keys) {
        foreach ($extension in 'dll', 'xml') {
            $entry = $zip.GetEntry("lib/$framework/LgWebOs.Client.$extension")
            if (!$entry) { throw 'Missing frozen library or XML documentation.' }
            $stream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            $expected = if ($extension -eq 'dll') { $dllHashes[$framework] } else { $xmlHash }
            if ($hash -ine $expected) { throw 'Frozen library or XML documentation differs.' }
        }
    }
    foreach ($name in 'README.md','CHANGELOG.md','RELEASE-NOTES.md','LICENSE','ATTRIBUTIONS.md','THIRD-PARTY-NOTICES.txt') {
        if (!$zip.GetEntry($name)) { throw "Missing $name." }
    }
} finally { $zip.Dispose() }

$source = Join-Path $work.FullName 'source'
git worktree add --detach $source $sourceCommit
if ($LASTEXITCODE -ne 0) { throw 'Source checkout failed.' }
Push-Location -LiteralPath $source
try {
    dotnet restore LgWebOsClient.slnx --locked-mode
    if ($LASTEXITCODE -ne 0) { throw 'Locked source restore failed.' }
    dotnet test LgWebOsClient.slnx -c Release --no-restore -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Source tests failed.' }
    $zip = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($framework in $dllHashes.Keys) {
            $target = Join-Path $source "tests/LgWebOsClient.Tests/bin/Release/$framework/LgWebOs.Client.dll"
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("lib/$framework/LgWebOs.Client.dll"), $target, $true)
            if ((Get-FileHash -LiteralPath $target).Hash -ine $dllHashes[$framework]) { throw 'Frozen test dependency differs.' }
        }
    } finally { $zip.Dispose() }
    dotnet test LgWebOsClient.slnx -c Release --no-build --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Frozen assembly tests failed.' }
} finally { Pop-Location }
"path=$package" >> $env:GITHUB_OUTPUT
