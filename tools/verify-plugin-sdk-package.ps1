$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$specRoot = $env:FOCUSRGB_SPEC_ROOT
if ([string]::IsNullOrWhiteSpace($specRoot)) {
    throw 'FOCUSRGB_SPEC_ROOT must point to a checkout of FocusRGB tag spec-v1.8.0.'
}
$conformance = Join-Path $specRoot 'sdk\conformance\plugin-conformance.py'
if (-not (Test-Path -LiteralPath $conformance -PathType Leaf)) {
    throw "Pinned conformance runner was not found at $conformance."
}

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE." }
}

$repository = Split-Path -Parent $PSScriptRoot
$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$run = Join-Path $tempRoot ("FocusRgb.PluginSdk." + [guid]::NewGuid().ToString('N'))
$feedA = Join-Path $run 'feed-a'
$feedB = Join-Path $run 'feed-b'
$artifactsA = Join-Path $run 'artifacts-a'
$artifactsB = Join-Path $run 'artifacts-b'
$consumer = Join-Path $run 'consumer'
$templateHive = Join-Path $run 'template-hive'
$generated = Join-Path $run 'generated-plugin'
$packages = Join-Path $run 'packages'
New-Item -ItemType Directory -Path $feedA, $feedB, $consumer | Out-Null

try {
    $sdkProject = Join-Path $repository 'dotnet\FocusRgb.PluginSdk\FocusRgb.PluginSdk.csproj'
    Invoke-DotNet pack $sdkProject -c Release -o $feedA "-p:ArtifactsPath=$artifactsA" '-p:ContinuousIntegrationBuild=true'
    Invoke-DotNet pack $sdkProject -c Release -o $feedB "-p:ArtifactsPath=$artifactsB" '-p:ContinuousIntegrationBuild=true'

    $extractA = Join-Path $run 'package-a'
    $extractB = Join-Path $run 'package-b'
    [System.IO.Compression.ZipFile]::ExtractToDirectory(
        (Join-Path $feedA 'FocusRgb.PluginSdk.1.8.0.nupkg'), $extractA)
    [System.IO.Compression.ZipFile]::ExtractToDirectory(
        (Join-Path $feedB 'FocusRgb.PluginSdk.1.8.0.nupkg'), $extractB)
    $contentsA = Get-ChildItem $extractA -Recurse -File | Sort-Object FullName | ForEach-Object {
        $_.FullName.Substring($extractA.Length) + ':' + (Get-FileHash $_.FullName -Algorithm SHA256).Hash
    }
    $contentsB = Get-ChildItem $extractB -Recurse -File | Sort-Object FullName | ForEach-Object {
        $_.FullName.Substring($extractB.Length) + ':' + (Get-FileHash $_.FullName -Algorithm SHA256).Hash
    }
    $difference = Compare-Object $contentsA $contentsB
    if ($difference) {
        $difference | Format-Table | Out-String | Write-Host
        throw 'Plugin SDK package contents are not reproducible.'
    }

    $symbolsA = @(Get-ChildItem $feedA -Filter *.snupkg)
    $symbolsB = @(Get-ChildItem $feedB -Filter *.snupkg)
    if ($symbolsA.Count -ne 1 -or $symbolsB.Count -ne 1) {
        throw 'Expected one SDK symbol package from each build.'
    }
    $symbolExtractA = Join-Path $run 'symbols-a'
    $symbolExtractB = Join-Path $run 'symbols-b'
    [System.IO.Compression.ZipFile]::ExtractToDirectory($symbolsA[0].FullName, $symbolExtractA)
    [System.IO.Compression.ZipFile]::ExtractToDirectory($symbolsB[0].FullName, $symbolExtractB)
    $pdbA = @(Get-ChildItem $symbolExtractA -Recurse -Filter FocusRgb.PluginSdk.pdb)
    $pdbB = @(Get-ChildItem $symbolExtractB -Recurse -Filter FocusRgb.PluginSdk.pdb)
    if ($pdbA.Count -ne 1 -or $pdbB.Count -ne 1) {
        throw 'Symbol packages must contain the SDK portable PDB.'
    }
    if ((Get-FileHash $pdbA[0].FullName -Algorithm SHA256).Hash -ne
        (Get-FileHash $pdbB[0].FullName -Algorithm SHA256).Hash) {
        throw 'SDK portable PDBs are not reproducible.'
    }

    Copy-Item (Join-Path $repository 'dotnet\tests\FocusRgb.PluginSdk.ConsumerFixture\*') $consumer
    Invoke-DotNet restore (Join-Path $consumer 'FocusRgb.PluginSdk.ConsumerFixture.csproj') --source $feedA --packages $packages
    Invoke-DotNet build (Join-Path $consumer 'FocusRgb.PluginSdk.ConsumerFixture.csproj') -c Release --no-restore --disable-build-servers

    Invoke-DotNet new install (Join-Path $repository 'templates\dotnet-plugin') --debug:custom-hive $templateHive
    Invoke-DotNet new focusrgb-plugin --name FocusRgb.Plugin.Generated --PluginId generated-output `
        --output $generated --debug:custom-hive $templateHive
    $generatedProject = Join-Path $generated 'FocusRgb.Plugin.Generated.csproj'
    Invoke-DotNet restore $generatedProject --source $feedA --packages $packages
    Invoke-DotNet build $generatedProject -c Release --no-restore --disable-build-servers
    $generatedManifest = Get-Content (Join-Path $generated 'focusrgb-plugin.json') -Raw | ConvertFrom-Json
    if ($generatedManifest.id -ne 'generated-output' -or $generatedManifest.contractVersion -ne '1.8' -or
        $generatedManifest.version -ne '0.1.0') {
        throw 'Generated plugin manifest did not contain the requested ID, template version, and stable contract.'
    }
    $generatedLicense = Get-Content (Join-Path $generated 'LICENSE.txt') -Raw
    if ($generatedLicense -match 'Devantix') {
        throw 'Generated plugin license must not claim Devantix owns community plugin code.'
    }
    & python $conformance --plugin-id generated-output --contract 1.8 -- `
        dotnet (Join-Path $generated 'bin\Release\net10.0\FocusRgb.Plugin.Generated.dll')
    if ($LASTEXITCODE -ne 0) { throw 'Generated plugin failed pinned protocol conformance.' }

    Write-Host 'Verified reproducible SDK package, independent consumer, generated plugin, and pinned conformance.'
}
finally {
    $resolvedRun = [System.IO.Path]::GetFullPath($run)
    if ($resolvedRun.StartsWith($tempRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedRun -Recurse -Force
    }
}
