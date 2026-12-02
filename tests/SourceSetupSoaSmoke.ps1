param(
    [Parameter(Mandatory)][string]$OfficialServer,
    [Parameter(Mandatory)][string]$ConcreteWorkspace,
    [Parameter(Mandatory)][string]$WorkRoot
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$root = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) ('soa-qualification-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$tool = Join-Path $repo 'src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll'
$patches = Join-Path $repo 'src/TerrariaRuntime.SourceSetup/patches'
$workspace = Join-Path $root 'native'
dotnet $tool assemble-vega-soa $OfficialServer $workspace $patches
if ($LASTEXITCODE -ne 0) { throw 'SoA assembly qualification failed.' }
dotnet $tool verify $ConcreteWorkspace --vega-soa
if ($LASTEXITCODE -eq 0) { throw 'SoA verification incorrectly accepted the concrete provider.' }
dotnet $tool verify $workspace --vega-integration
if ($LASTEXITCODE -eq 0) { throw 'Concrete verification incorrectly accepted SoA.' }

$sources = @{
    flat = Join-Path $ConcreteWorkspace 'build-net11/bin/TerrariaServer/release'
    soa = Join-Path $workspace 'build-net11/bin/TerrariaServer/release'
}
$encoding = if ($env:OS -eq 'Windows_NT') { 'utf-16-le' } else { 'utf-8' }
$diag = Join-Path $PSScriptRoot 'SourceSoaNativeDiagnostic.py'
foreach ($mode in 'flat','soa') {
    $native = $sources[$mode]
    $probeRoot = Join-Path $root "probes-$mode"
    $hashProject = if ($mode -eq 'flat') { 'SourceNativeProviderProbe' } else { 'SourceSoaNativeProbe' }
    foreach ($project in $hashProject,'SourceNativeGameplayProbe') {
        dotnet build (Join-Path $PSScriptRoot $project) -c Release "-p:CandidateAssembly=$native/TerrariaServer.dll" `
            "-p:CandidateDirectory=$native" --artifacts-path $probeRoot
        if ($LASTEXITCODE -ne 0) { throw "$mode $project compilation failed." }
    }
    $hashProbe = Join-Path $probeRoot "bin/$hashProject/release/$hashProject.dll"
    $gameProbe = Join-Path $probeRoot 'bin/SourceNativeGameplayProbe/release/SourceNativeGameplayProbe.dll'
    $extras = if ($mode -eq 'flat') { @('--concrete') } else { @('--verify-detached') }
    $common = @('--assembly', "$native/TerrariaServer.dll", '--probe', $hashProbe, '--console-encoding', $encoding) + $extras
    python $diag @common --size 1 --output (Join-Path $root "generate-$mode")
    if ($LASTEXITCODE -ne 0) { throw "$mode deterministic generation failed." }
    # Run identical normal gameplay on the concrete generated WLD, not on
    # independently generated worlds. The original is never modified.
    python $diag @common --world (Join-Path $root 'generate-flat/fixture.wld') --gameplay-probe $gameProbe `
        --output (Join-Path $root "gameplay-$mode")
    if ($LASTEXITCODE -ne 0) { throw "$mode gameplay qualification failed." }
    if ($mode -eq 'soa') {
        python $diag @common --world (Join-Path $root 'generate-flat/fixture.wld') --verify-owner-reset `
            --output (Join-Path $root 'owner-reset')
        if ($LASTEXITCODE -ne 0) { throw 'SoA native world owner reset failed.' }
    }
}
foreach ($phase in 'generate','gameplay') {
    $flat = Get-Content (Join-Path $root "$phase-flat/result.json") -Raw | ConvertFrom-Json
    $soa = Get-Content (Join-Path $root "$phase-soa/result.json") -Raw | ConvertFrom-Json
    if ($flat.ReadyTileSha256 -ne $soa.ReadyTileSha256 -or $flat.WldTileSectionSha256 -ne $soa.WldTileSectionSha256) {
        throw "$phase provider parity failed."
    }
}
$a = Select-String -Path (Join-Path $root 'gameplay-flat/stdout.log') -Pattern 'source-native-gameplay:PASS' | Select-Object -ExpandProperty Line
$b = Select-String -Path (Join-Path $root 'gameplay-soa/stdout.log') -Pattern 'source-native-gameplay:PASS' | Select-Object -ExpandProperty Line
if (!$a -or $a -ne $b) { throw 'Native gameplay result parity failed.' }
Write-Host "Source SoA generation and native gameplay parity: PASS ($root)"
