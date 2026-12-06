param(
    [Parameter(Mandatory)][string]$Workspace,
    [Parameter(Mandatory)][string]$OutputRoot,
    [Parameter(Mandatory)][string]$PackageVersion
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$root = [IO.Path]::GetFullPath($OutputRoot)
New-Item -ItemType Directory -Path $root | Out-Null
$native = Join-Path $Workspace 'build-net11/bin/TerrariaServer/release'
$tool = Join-Path $repo 'src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll'
dotnet $tool verify $Workspace --vega-soa
if ($LASTEXITCODE -ne 0) { throw 'Source package layout/hook qualification failed.' }
$feed = Join-Path $root 'feed'
dotnet pack (Join-Path $repo 'packaging/TerrariaRuntime.SourcePackage') -c Release `
    "-p:NativeRuntimeDirectory=$native" "-p:PackageVersion=$PackageVersion" --artifacts-path (Join-Path $root 'pack') -o $feed
if ($LASTEXITCODE -ne 0) { throw 'Source runtime package failed.' }
$package = Join-Path $feed "TerrariaRuntime.$PackageVersion.nupkg"
if (!(Test-Path -LiteralPath $package)) { throw 'Tagged package version not found.' }

# Do not populate or rely on the global cache for a not-yet-published ID.
$config = Join-Path $root 'nuget.config'
$escapedFeed = [Security.SecurityElement]::Escape($feed)
[IO.File]::WriteAllText($config, "<configuration><packageSources><clear/><add key=`"local`" value=`"$escapedFeed`"/><add key=`"nuget.org`" value=`"https://api.nuget.org/v3/index.json`"/></packageSources></configuration>", [Text.UTF8Encoding]::new($false))
$consumer = Join-Path $PSScriptRoot 'SourcePackageSmoke'
$artifacts = Join-Path $root 'consumer'
$packages = Join-Path $root 'packages'
dotnet restore $consumer --configfile $config --packages $packages --artifacts-path $artifacts "-p:RuntimePackageVersion=$PackageVersion"
if ($LASTEXITCODE -ne 0) { throw 'Packaged runtime consumer restore failed.' }
dotnet build $consumer -c Release --no-restore --artifacts-path $artifacts "-p:RestorePackagesPath=$packages" "-p:RuntimePackageVersion=$PackageVersion"
if ($LASTEXITCODE -ne 0) { throw 'Packaged runtime consumer compilation failed.' }
$probeRoot = Join-Path $root 'probes'
foreach ($probe in 'SourceSoaNativeProbe','SourceNativeGameplayProbe') {
    dotnet build (Join-Path $PSScriptRoot $probe) -c Release "-p:CandidateAssembly=$native/TerrariaServer.dll" `
        "-p:CandidateDirectory=$native" --artifacts-path $probeRoot
    if ($LASTEXITCODE -ne 0) { throw "$probe compilation failed." }
}
$hashProbe = Join-Path $probeRoot 'bin/SourceSoaNativeProbe/release/SourceSoaNativeProbe.dll'
$gameProbe = Join-Path $probeRoot 'bin/SourceNativeGameplayProbe/release/SourceNativeGameplayProbe.dll'
$entry = Join-Path $artifacts 'bin/SourcePackageSmoke/release/SourcePackageSmoke.dll'
$encoding = if ($env:OS -eq 'Windows_NT') { 'utf-16-le' } else { 'utf-8' }
$diagArgs = @('--assembly', $entry, '--probe', $hashProbe, '--verify-detached', '--console-encoding', $encoding)
$diag = Join-Path $PSScriptRoot 'SourceSoaNativeDiagnostic.py'
python $diag @diagArgs --size 1 --output (Join-Path $root 'generated')
if ($LASTEXITCODE -ne 0) { throw 'Packaged runtime generation failed.' }
$world = Join-Path $root 'generated/fixture.wld'
python $diag @diagArgs --world $world --gameplay-probe $gameProbe --output (Join-Path $root 'gameplay')
if ($LASTEXITCODE -ne 0) { throw 'Packaged runtime gameplay failed.' }
python $diag @diagArgs --world $world --verify-owner-reset --output (Join-Path $root 'owner-reset')
if ($LASTEXITCODE -ne 0) { throw 'Packaged runtime owner retirement failed.' }
python $diag @diagArgs --world $world --verify-actors --output (Join-Path $root 'server-actors')
if ($LASTEXITCODE -ne 0) { throw 'Packaged runtime server actor regression failed.' }
Write-Host "Verified source runtime package: $package"
