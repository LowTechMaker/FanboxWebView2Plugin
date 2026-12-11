#requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $Version,
    [string] $NuGetConfig,
    [string] $ArtifactsPath,
    [string] $PackagesPath
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$projects = @(Get-ChildItem -LiteralPath $root -Filter 'SceneGallery.Plugin.*.csproj' -File)
$testProjects = @(Get-ChildItem -LiteralPath $root -Directory | Where-Object Name -Like '*.Tests' |
    ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Filter '*.csproj' -File })
if ($projects.Count -ne 1 -or $testProjects.Count -ne 1) { throw 'Expected one shipping project and one test project.' }
$properties = @('-p:DeployPluginToApp=false', "-p:Configuration=$Configuration")
if ($Version) { $properties += "-p:Version=$Version", '-p:IncludeSourceRevisionInInformationalVersion=false' }
if ($NuGetConfig) { $properties += "-p:RestoreConfigFile=$([IO.Path]::GetFullPath($NuGetConfig))" }
if ($PackagesPath) { $properties += "-p:RestorePackagesPath=$([IO.Path]::GetFullPath($PackagesPath))" }
if ($ArtifactsPath) { $properties += '-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$([IO.Path]::GetFullPath($ArtifactsPath))" }
Push-Location $root
try {
    $results = if ($ArtifactsPath) { Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) 'test-results' } else { Join-Path $root 'artifacts/test-results' }
    & dotnet test $testProjects[0].FullName @properties --nologo --logger trx --results-directory $results
    if ($LASTEXITCODE -ne 0) { throw 'Plugin tests failed.' }
    $json = & dotnet msbuild $projects[0].FullName @properties '-getProperty:TargetDir,AssemblyName' '-getItem:PackageReference,ProjectReference,Compile'
    if ($LASTEXITCODE -ne 0) { throw 'MSBuild metadata evaluation failed.' }
    $metadata = ($json -join "`n") | ConvertFrom-Json
    if (@($metadata.Items.ProjectReference).Count) { throw 'Shipping plugins must consume contracts/packages, not sibling projects.' }
    $sdk = @($metadata.Items.PackageReference | Where-Object Identity -EQ 'SceneGallery.PluginSdk')
    if ($sdk.Count -ne 1 -or $sdk[0].Version -ne '2.1.0' -or $sdk[0].PrivateAssets -ne 'all' -or
        'runtime' -notin ($sdk[0].ExcludeAssets -split ';')) { throw 'SDK compile-only package contract changed.' }
    # Core is compile-only too: the app loads its own copy, so a second one in the plugin folder would split types.
    $core = @($metadata.Items.PackageReference | Where-Object Identity -EQ 'SceneGallery.PluginCore')
    if ($core.Count -ne 1 -or $core[0].Version -ne '1.0.0' -or $core[0].PrivateAssets -ne 'all' -or
        'runtime' -notin ($core[0].ExcludeAssets -split ';')) { throw 'Core compile-only package contract changed.' }
    if (@($metadata.Items.PackageReference | Where-Object { $_.Identity -like 'SceneGallery.*' -and $_.Identity -notin @('SceneGallery.PluginSdk', 'SceneGallery.PluginCore') }).Count) {
        throw 'Unexpected SceneGallery package reference; this plugin uses only SceneGallery.PluginSdk and SceneGallery.PluginCore.'
    }
    $testJson = & dotnet msbuild $testProjects[0].FullName @properties '-getItem:PackageReference'
    if ($LASTEXITCODE -ne 0) { throw 'Test project metadata evaluation failed.' }
    $testMetadata = ($testJson -join "`n") | ConvertFrom-Json
    $testSdk = @($testMetadata.Items.PackageReference | Where-Object Identity -EQ 'SceneGallery.PluginSdk')
    if ($testSdk.Count -ne 1 -or $testSdk[0].Version -ne '2.1.0' -or $testSdk[0].PrivateAssets -ne 'all') {
        throw 'Test project SDK package contract changed.'
    }
    $testCore = @($testMetadata.Items.PackageReference | Where-Object Identity -EQ 'SceneGallery.PluginCore')
    if ($testCore.Count -ne 1 -or $testCore[0].Version -ne '1.0.0' -or $testCore[0].PrivateAssets -ne 'all') {
        throw 'Test project Core package contract changed.'
    }
    $prefix = [IO.Path]::GetFullPath($root).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    foreach ($source in $metadata.Items.Compile) {
        # No package contributes source any more (PluginCommon source packages were replaced by the Core assembly).
        if (!$source.FullPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unapproved external compile source: $($source.Identity)"
        }
    }
    $output = $metadata.Properties.TargetDir
    if (!(Test-Path -LiteralPath (Join-Path $output ($metadata.Properties.AssemblyName + '.dll')))) { throw 'Shipping output is missing.' }
    foreach ($name in @('SceneGallery.PluginSdk.dll', 'SceneGallery.PluginCore.dll', 'SceneGallery.PluginCommon.dll', 'SceneGallery.PluginCommon.Secrets.dll',
                         'Microsoft.Web.WebView2.Core.dll', 'NetArchTest.Rules.dll', 'Mono.Cecil.dll', 'KoikatsuSceneGallery.Core.dll')) {
        if (Get-ChildItem -LiteralPath $output -Filter $name -Recurse -File) { throw "Forbidden shipping dependency: $name" }
    }
    # plugin.json is how the app finds the plugin; the SDK build targets must have produced it.
    $manifestPath = Join-Path $output 'plugin.json'
    if (!(Test-Path -LiteralPath $manifestPath)) { throw 'plugin.json is missing from the shipping output.' }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json
    if ($manifest.assembly -ne ($metadata.Properties.AssemblyName + '.dll') -or $manifest.requires.sdk -ne '2.1' -or
        $manifest.requires.core -ne '1.0' -or $manifest.id -ne 'fanbox' -or
        $manifest.entryType -ne 'SceneGallery.Plugin.FanboxWebView2.FanboxPlugin') {
        throw 'plugin.json does not describe this plugin for SDK 2.1 and Core 1.0.'
    }
    foreach ($legacyName in @('Fanbox')) {
        if (@($manifest.legacyStorageNames) -notcontains $legacyName) { throw "plugin.json must carry the SDK 1.x storage folder name '$legacyName'." }
    }
    $profile = @($manifest.browserProfiles)
    if ($profile.Count -ne 1 -or $profile[0].slot -ne 'account' -or $profile[0].defaultProfile -ne 'pixiv-account' -or
        $profile[0].allowSeparate -ne $true -or $profile[0].legacyFolder -ne 'fanbox-webview2-profile') {
        throw "plugin.json must declare the 'account' slot over the pixiv-account profile, optionally separate, migrating fanbox-webview2-profile."
    }
    if ($Version -and $manifest.version -ne $Version) { throw "plugin.json version '$($manifest.version)' does not match -Version $Version." }
    foreach ($document in @('AGENTS.md', 'ARCHITECTURE.md', 'HANDOFF.md')) {
        $path = Join-Path $root $document
        if (!(Test-Path -LiteralPath $path)) { throw "Missing $document" }
        $body = Get-Content -LiteralPath $path -Raw -Encoding utf8
        foreach ($match in [regex]::Matches($body, '\[[^\]]*\]\(([^)]+)\)')) {
            $target = $match.Groups[1].Value.Trim('<', '>').Split('#')[0]
            if (!$target -or $target -match '^[a-zA-Z][a-zA-Z0-9+.-]*:') { continue }
            if (!(Test-Path -LiteralPath (Join-Path $root ([Uri]::UnescapeDataString($target))))) {
                throw "Broken local link in ${document}: $target"
            }
        }
    }
    Write-Output "PASS: tests, contract dependencies, shipping output, and local documentation ($($metadata.Properties.AssemblyName))."
}
finally { Pop-Location }
