# Copyright (c) 2026 Neil Colvin. MIT License. See LICENSE.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    foreach ($generated in @('docfx/api', 'artifacts/docs-site')) {
        if (Test-Path -LiteralPath $generated) { Remove-Item -LiteralPath $generated -Recurse -Force }
    }

    dotnet build src/LgWebOsClient/LgWebOsClient.csproj -c Release --nologo -p:RestoreLockedMode=true
    $project = 'src/LgWebOsClient/bin/Release'
    [xml]$modern = Get-Content -LiteralPath "$project/net10.0/LgWebOs.Client.xml" -Raw
    [xml]$framework = Get-Content -LiteralPath "$project/net472/LgWebOs.Client.xml" -Raw
    $modernPublic = @($modern.doc.members.member)
    $frameworkPublic = @($framework.doc.members.member)
    $modernMembers = @($modernPublic | ForEach-Object { $_.OuterXml })
    $frameworkMembers = @($frameworkPublic | ForEach-Object { $_.OuterXml })
    if (!$modernMembers.Count -or (Compare-Object $modernMembers $frameworkMembers -CaseSensitive)) {
        throw 'The XML documentation differs between target frameworks.'
    }

    dotnet tool restore
    dotnet tool run docfx metadata docfx/docfx.json --warningsAsErrors
    dotnet tool run docfx build docfx/docfx.json --warningsAsErrors

    $site = 'artifacts/docs-site'
    foreach ($page in @('index.html', 'README.html', 'ATTRIBUTIONS.html', 'api/LgWebOs.Client.html')) {
        if (!(Test-Path -LiteralPath "$site/$page" -PathType Leaf)) { throw "Missing documentation page $page." }
    }
    $xref = Get-Content -LiteralPath "$site/xrefmap.yml" -Raw
    $renderedMembers = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($match in [regex]::Matches($xref, '(?m)^  commentId: (.+)\r?$')) {
        [void]$renderedMembers.Add($match.Groups[1].Value.Trim())
    }
    foreach ($member in $modernPublic) {
        if (!$renderedMembers.Contains($member.name)) { throw "Missing API reference for $($member.name)." }
    }
    foreach ($type in $modernPublic | Where-Object name -like 'T:*') {
        $page = "$site/api/$($type.name.Substring(2)).html"
        if (!(Test-Path -LiteralPath $page -PathType Leaf)) { throw "Missing API type page $page." }
        $html = Get-Content -LiteralPath $page -Raw
        if ($html -notmatch '<div class="markdown summary">\s*<p>\S') {
            throw "Missing rendered API summary in $page."
        }
    }
    Write-Output "Verified one documentation site for both frameworks and $($modernMembers.Count) identical XML members."
}
finally {
    Pop-Location
}
