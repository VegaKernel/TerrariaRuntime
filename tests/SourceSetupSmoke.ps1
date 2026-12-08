param(
    [string]$OfficialServer,
    [string]$WorkRoot,
    [switch]$Net11Candidate,
    [switch]$LiveGeneration,
    [switch]$SoaCandidate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($SoaCandidate -and (!$Net11Candidate -or !$OfficialServer)) { throw 'SoaCandidate requires Net11Candidate and OfficialServer.' }
$repo = Split-Path $PSScriptRoot -Parent
if (!$WorkRoot) { $WorkRoot = Join-Path $repo 'artifacts/source-setup' }
$root = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) ('qualification-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
$project = Join-Path $repo 'src/TerrariaRuntime.SourceSetup/TerrariaRuntime.SourceSetup.csproj'
$tool = Join-Path $repo 'src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll'
dotnet build $project -c Release
if ($LASTEXITCODE -ne 0) { throw 'Source setup build failed.' }

function Invoke-Setup {
    param([string[]]$Arguments, [switch]$MustFail)
    dotnet $tool @Arguments
    if (($LASTEXITCODE -eq 0) -eq $MustFail.IsPresent) {
        throw ('Unexpected exit code: ' + ($Arguments -join ' '))
    }
}
function Write-Utf8($path, $text) { [IO.File]::WriteAllText($path, $text, $utf8) }
function Read-Lf($path) { [IO.File]::ReadAllText($path).Replace("`r`n", "`n") }
function New-Fixture($name) {
    $path = Join-Path $root $name
    New-Item -ItemType Directory -Path "$path/original", "$path/candidate" | Out-Null
    Write-Utf8 "$path/workspace.json" '{"Schema":"TerrariaRuntime.SourceSetup/1","InputSha256":"669088427736C62FA8162B010584E3D09A00C8A0D1DDBC70B7EFF2094FC2AF97","DecompilerVersion":"9.1.0.7988"}'
    return $path
}

# Invalid input is rejected before a workspace is created.
$fake = Join-Path $root 'invalid.exe'
Write-Utf8 $fake 'not a dedicated server'
$invalidWorkspace = Join-Path $root 'invalid-workspace'
Invoke-Setup @('prepare', $fake, $invalidWorkspace) -MustFail
if (Test-Path $invalidWorkspace) { throw 'Invalid input changed the workspace.' }

# Exercise source-only add/remove/edit and application from inside the outer Git checkout.
$edited = New-Fixture 'edited'
$fresh = New-Fixture 'fresh'
foreach ($path in @($edited, $fresh)) {
    Write-Utf8 "$path/original/A.cs" "class A {}`n"
    Write-Utf8 "$path/original/B.cs" "class B {}`n"
}
Write-Utf8 "$edited/candidate/A.cs" "class A { int Value; }`n"
Write-Utf8 "$edited/candidate/C.cs" "class C {}`n"
Copy-Item "$fresh/original/A.cs", "$fresh/original/B.cs" "$fresh/candidate"
$delta = Join-Path $root 'fixture.patch'
Invoke-Setup @('diff', $edited, $delta)
$crlfDelta = Join-Path $root 'fixture-crlf.patch'
Write-Utf8 $crlfDelta ((Read-Lf $delta).Replace("`n", "`r`n"))
Invoke-Setup @('apply', $fresh, $crlfDelta)
foreach ($file in @('A.cs', 'C.cs')) {
    if ((Read-Lf "$fresh/candidate/$file") -cne (Read-Lf "$edited/candidate/$file")) {
        throw "Patch round-trip failed: $file"
    }
}
if (Test-Path "$fresh/candidate/B.cs") { throw 'Patch failed to remove B.cs.' }
Invoke-Setup @('apply', $fresh, $delta) -MustFail
if ((Read-Lf "$fresh/candidate/A.cs") -cne (Read-Lf "$edited/candidate/A.cs")) { throw 'Failed patch changed source.' }
Write-Host 'Synthetic SourceSetup smoke: PASS'

if ($OfficialServer) {
    $workspace = Join-Path $root 'real'
    $patch = Join-Path $repo 'src/TerrariaRuntime.SourceSetup/patches/001-dedicated-lifecycle.patch'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Setup @('prepare', ([IO.Path]::GetFullPath($OfficialServer)), $workspace)
    Write-Host "Decompilation and preparation: $($timer.Elapsed.TotalSeconds) s"
    Invoke-Setup @('prepare', ([IO.Path]::GetFullPath($OfficialServer)), $workspace) -MustFail
    Invoke-Setup @('apply', $workspace, $patch)
    $regenerated = Join-Path $root 'regenerated.patch'
    Invoke-Setup @('diff', $workspace, $regenerated)
    # Historical reviewed patches are not canonical Git diff output. Their
    # file ordering/hunk headers can differ between Git versions and platforms.
    # Reapply the generated patch to the exact pristine source and require
    # deterministic regeneration of the resulting source changes instead.
    $replay = Join-Path $root 'lifecycle-replay'
    New-Item -ItemType Directory -Path $replay | Out-Null
    Copy-Item -LiteralPath "$workspace/original" -Destination "$replay/original" -Recurse
    Copy-Item -LiteralPath "$workspace/original" -Destination "$replay/candidate" -Recurse
    Copy-Item -LiteralPath "$workspace/workspace.json" -Destination "$replay/workspace.json"
    Invoke-Setup @('apply', $replay, $regenerated)
    $roundTrip = Join-Path $root 'regenerated-roundtrip.patch'
    Invoke-Setup @('diff', $replay, $roundTrip)
    if ((Read-Lf $regenerated) -cne (Read-Lf $roundTrip)) { throw 'Lifecycle patch source round-trip was not deterministic.' }
    $patchDirectory = Split-Path -Parent $patch
    foreach ($name in @('002-shared-hook-contracts.patch', '003-server-connection-hooks.patch', '004-server-receive-hooks.patch',
        '005-server-entity-observers.patch', '007-server-send-routing.patch', '008-world-save-completion.patch',
        '011-world-save-buffer.patch', '012-console-command-hook.patch')) {
        Invoke-Setup @('apply', $workspace, (Join-Path $patchDirectory $name))
    }
    $timer.Restart()
    Invoke-Setup @('build', $workspace)
    Write-Host "Candidate build: $($timer.Elapsed.TotalSeconds) s"
    Invoke-Setup @('verify', $workspace, '--host-hooks')
    Write-Host 'Official server source candidate smoke: PASS'
    if ($Net11Candidate) {
        Invoke-Setup @('retarget-net11', $workspace)
        Invoke-Setup @('retarget-net11', $workspace) -MustFail
        foreach ($name in @('006-server-send-hooks-net11.patch', '009-generated-send-hooks-net11.patch',
            '010-world-rle-span.patch', '020-dedicated-tick-pacing-net11.patch', '021-fast-parallel-wait-net11.patch',
            '030-npc-generated-hooks.patch', '031-npc-lifecycle-hooks.patch', '032-npc-strike-hooks.patch',
            '033-npc-loot-hooks.patch', '034-npc-network-strike-source.patch',
            '040-generated-main-tick-hooks.patch', '041-generated-main-input-path-hooks.patch',
            '042-generated-netplay-pass-hook.patch', '043-generated-main-status-hook.patch',
            '050-generated-world-file-hooks.patch', '060-worldgen-generation-hooks.patch',
            '061-worldgen-tile-hooks.patch', '062-projectile-powder-hook.patch',
            '080-source-continuation-hooks.patch', '081-source-entity-allocation-hooks.patch',
            '082-source-combat-continuation-hooks.patch', '083-source-bestiary-kill-hook.patch',
            '084-server-receive-readiness.patch', '085-vega-native-member-access.patch',
            '086-dedicated-console-platform.patch', '087-server-read-buffer-compaction.patch',
            '088-qualified-flat-rle-default.patch',
            '096-dedicated-item-visual-snapshot.patch', '097-qualified-windows-pacing-default.patch')) {
            Invoke-Setup @('apply', $workspace, (Join-Path $patchDirectory $name))
        }
        $timer.Restart()
        Invoke-Setup @('build', $workspace)
        Write-Host "CoreCLR candidate build: $($timer.Elapsed.TotalSeconds) s"
        Invoke-Setup @('verify', $workspace, '--vega-hooks')
        if (!(Test-Path "$workspace/build-net11/bin/TerrariaServer/release/TerrariaServer.runtimeconfig.json") -or
            !(Test-Path "$workspace/build/bin/TerrariaServer/release/TerrariaServer.exe")) {
            throw 'Source candidate outputs were not isolated by build target.'
        }
        $candidateAssembly = Join-Path $workspace 'build-net11/bin/TerrariaServer/release/TerrariaServer.dll'
        dotnet build (Join-Path $repo 'tests/SourceHostHookProbe') -c Release "-p:CandidateAssembly=$candidateAssembly"
        if ($LASTEXITCODE -ne 0) { throw 'Source host probe build failed.' }
        # The legacy IL workflow uses the same probe with a different assembly identity.
        dotnet run --project (Join-Path $repo 'tests/WorldSaveBufferSmoke') -c Release `
            --artifacts-path (Join-Path $root 'world-save-buffer-build') "-p:RuntimeAssemblyPath=$candidateAssembly"
        if ($LASTEXITCODE -ne 0) { throw 'Source native save buffer verification failed.' }
        dotnet run --project (Join-Path $repo 'tests/SourceTileRleProbe') -c Release "-p:RuntimeAssemblyPath=$candidateAssembly" -- verify-default
        if ($LASTEXITCODE -ne 0) { throw 'Source native RLE verification failed.' }
        dotnet run --project (Join-Path $repo 'tests/SourceFrameCompactionProbe') -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Source frame compaction parity failed.' }
        $pacing = [Environment]::GetEnvironmentVariable('TERRARIARUNTIME_DEDICATED_TICK_PACING')
        try {
            # PowerShell/.NET versions differ in how a null string argument
            # to SetEnvironmentVariable is converted. Remove the entry, not
            # merely set it to an empty string, for the OS-default check.
            Remove-Item Env:TERRARIARUNTIME_DEDICATED_TICK_PACING -ErrorAction SilentlyContinue
            dotnet run --project (Join-Path $repo 'tests/SourceSetupSchedulingProbe') -c Release "-p:SourceCandidateDirectory=$(Split-Path -Parent $candidateAssembly)" -- verify-qualified-pacing-default
            if ($LASTEXITCODE -ne 0) { throw 'Source pacing default verification failed.' }
        } finally {
            if ($null -eq $pacing) {
                Remove-Item Env:TERRARIARUNTIME_DEDICATED_TICK_PACING -ErrorAction SilentlyContinue
            } else {
                [Environment]::SetEnvironmentVariable('TERRARIARUNTIME_DEDICATED_TICK_PACING', $pacing)
            }
        }
        Write-Host 'Official server net11 source candidate smoke: PASS'
        Invoke-Setup @('apply', $workspace, (Join-Path $patchDirectory '070-native-provider-pilot-net11.patch'))
        Invoke-Setup @('build', $workspace)
        Invoke-Setup @('verify', $workspace, '--vega-integration')
        dotnet build (Join-Path $repo 'tests/SourceNativeProviderProbe') -c Release "-p:CandidateAssembly=$candidateAssembly"
        if ($LASTEXITCODE -ne 0) { throw 'Source provider probe build failed.' }
        Write-Host 'Source Vega integration profile build: PASS'
        if ($LiveGeneration) {
            $candidateDirectory = Split-Path -Parent $candidateAssembly
            $worldProbe = Join-Path $repo 'tests/SourceSetupWorldHookProbe'
            dotnet build $worldProbe -c Release "-p:SourceCandidateDirectory=$candidateDirectory"
            if ($LASTEXITCODE -ne 0) { throw 'Source native world probe build failed.' }
            python (Join-Path $repo 'tests/SourceSetupWorldHookSmoke.py') --probe (Join-Path $worldProbe 'bin/Release/net11.0/SourceSetupWorldHookProbe.dll') --output (Join-Path $root 'native-world')
            if ($LASTEXITCODE -ne 0) { throw 'Source native world generation/reload failed.' }
            $fixtureWorld = Join-Path $root 'native-world/fixture.wld'
            dotnet run --project (Join-Path $repo 'tests/SourceItemSnapshotSmoke') -c Release "-p:SourceCandidateDirectory=$candidateDirectory" -- $fixtureWorld $root 1
            if ($LASTEXITCODE -ne 0) { throw 'Source dedicated item snapshot qualification failed.' }
            dotnet run --project (Join-Path $repo 'tests/SourceOnGameplaySmoke') -c Release "-p:CandidateProject=$workspace/candidate/TerrariaServer.csproj" -- $fixtureWorld $root
            if ($LASTEXITCODE -ne 0) { throw 'Source native continuation qualification failed.' }
        }
        if ($SoaCandidate) {
            & (Join-Path $PSScriptRoot 'SourceSetupSoaSmoke.ps1') -OfficialServer $OfficialServer -ConcreteWorkspace $workspace -WorkRoot $root
        }
    }
}

Write-Host "Local-only qualification directory: $root"
