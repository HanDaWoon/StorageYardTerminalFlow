param([string] $Measured,
    [string] $GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II",
    [switch] $SkipBuild)
$ErrorActionPreference = 'Stop'
if (!$SkipBuild) { & "$PSScriptRoot/build.ps1" -GamePath $GamePath | Out-Null }
$path = Join-Path $PSScriptRoot 'dist/StorageYardTerminalFlow/StorageYardTerminalFlow.dll'
$game = Join-Path $GamePath 'Cities2_Data/Managed'
[void][Reflection.Assembly]::LoadFrom("$game/Colossal.Mono.Cecil.dll")
$a = [Colossal.Mono.Cecil.AssemblyDefinition]::ReadAssembly($path)
try {
    $types = $a.MainModule.Types
    if ($a.Name.Version.ToString() -ne '1.6.1.0') {throw 'Unexpected assembly version'}
    $settings = $a.MainModule.GetType('StorageYardTerminalFlow.Settings')
    foreach ($prop in 'MultiTruck','IgnoreInternalCollisions','Measure') {
        $property = $settings.Properties | Where-Object Name -eq $prop
        $condition = @($property.CustomAttributes | Where-Object { $_.AttributeType.Name -like 'SettingsUIDisableByCondition*' })
        if ($prop -eq 'Measure') {
            if (!$property -or $condition.Count) {throw 'Measurement should work independently'}
            continue
        }
        $method = if ($prop -eq 'MultiTruck') { 'IsMultiTruckDisabled' } else { 'IsCollisionOptionDisabled' }
        if ($condition.Count -ne 1 -or $condition[0].ConstructorArguments[1].Value -ne $method -or $settings.Methods.Name -notcontains $method) {
            throw "Missing settings condition for $prop"
        }
    }
    $profile = (($types | Where-Object Name -eq 'Mod').Methods | Where-Object Name -eq get_Profile).Body.Instructions
    if (($profile.OpCode.Name -join ' ') -ne 'ldc.i4.s ret' -or $profile[0].Operand -ne 11) { throw 'Unexpected production pacing' }
    if ($types.Name -contains 'Trial' -or $types.Name -contains 'ZoneProbe' -or $types.Name -contains 'BaySequence') {throw 'Test harness present'}
    $job = ($types | Where-Object Name -eq 'Flow').NestedTypes | Where-Object Name -eq 'ArrivalJob'
    $shared = @($job) + @($job.NestedTypes) + @($types | Where-Object Name -in 'Approach','Footprint','SweptClearance','PassRules')
    if ($shared.Name -notcontains 'Space' -or $shared.Name -notcontains 'Footprint' -or $shared.Name -notcontains 'Approach' -or
        $job.Methods.Name -notcontains 'LoadingZone' -or $job.Methods.Name -notcontains 'Execute') {throw 'Missing zone checks'}
    $il = $shared.Methods | ForEach-Object { $_.Body.Instructions }
    $writes = $il | Where-Object { $_.OpCode.Name -eq 'stfld' -and $_.Operand.DeclaringType.FullName.StartsWith('Game.') }
    $lane = $il | Where-Object { $_.OpCode.Name -eq 'ldflda' -and $_.Operand.Name -eq 'm_LaneFlags' }
    $stores = $il | Where-Object { $_.Operand -match '(NativeArray|DynamicBuffer|ComponentLookup).+<Game\..+>::(set_Item|Clear|Add|RemoveAt)' }
    if ($writes -or @($lane).Count -ne 1 -or @($stores).Count -ne 1 -or $stores.Operand -notmatch 'Game.Vehicles.CarCurrentLane') { throw 'Unexpected game field write' }
    if ($Measured) {
        $trial = (Resolve-Path -LiteralPath $Measured).Path
        $b=[Colossal.Mono.Cecil.AssemblyDefinition]::ReadAssembly($trial)
        try {
            $tj=($b.MainModule.Types|Where-Object Name -eq Flow).NestedTypes|Where-Object Name -eq ArrivalJob
            $trialTypes = @($tj) + @($tj.NestedTypes) + @($b.MainModule.Types | Where-Object Name -in 'Approach','Footprint','SweptClearance','PassRules')
            foreach($type in $shared) {
                $match = $trialTypes | Where-Object FullName -eq $type.FullName
                if (!$match -or $type.Methods.Count -ne $match.Methods.Count) {throw "Type mismatch $type"}
                foreach($m in $type.Methods) {
                    $other=$match.Methods|Where-Object FullName -eq $m.FullName
                    if (!$other -or ($m.Body.Instructions -join "`n") -cne ($other.Body.Instructions -join "`n")) {
                        throw "Simulation differs from trial in $($m.FullName)"
                    }
                }
            }
            # Also compare the main-thread coordinator, its rollback and the
            # jobs that limit speed on the way into and out of the facility.
            foreach($name in 'Flow','YieldControl','InternalPass','RestorePass') {
                $p = $types | Where-Object Name -eq $name
                $q = $b.MainModule.Types | Where-Object Name -eq $name
                if (!$p -or !$q) {throw "Missing $name"}
                $production = @($p) + @($p.NestedTypes)
                $test = @($q) + @($q.NestedTypes)
                foreach($method in $production.Methods) {
                    $other = $test.Methods | Where-Object FullName -eq $method.FullName
                    if (!$other -or ($method.Body.Instructions -join "`n") -cne ($other.Body.Instructions -join "`n")) {
                        throw "Mismatched dock logic in $($method.FullName)"
                    }
                    foreach($op in $method.Body.Instructions) {
                        if ($op.Operand -match 'EntityManager::(SetComponentData|SetSharedComponent)<' -and
                            $op.Operand -notmatch '<Game\.(Vehicles\.(CarCurrentLane|CarNavigation)|Simulation\.UpdateFrame)>') {
                            throw "Unexpected component write $op"
                        }
                        if ($op.Operand -match 'EntityManager::(DestroyEntity|CreateEntity|SetComponentEnabled|AddComponent|RemoveComponent)') {
                            throw "Unexpected structural write $op"
                        }
                    }
                }
            }
            $monitor = (($types | Where-Object Name -eq 'Monitor').Methods | Where-Object Name -eq OnUpdate).Body.Instructions
            if (($monitor.Operand -join ' ') -notmatch 'Flow::RestoreGroups\(') {throw 'No post-AI restore'}
        } finally {$b.Dispose()}
    }
    $controls = (@($types) + @($types.NestedTypes)).Methods | ForEach-Object { $_.Body.Instructions }
    if (($controls.Operand -join ' ') -match 'set_selectedSpeed|GameManager::Load\(') {throw 'Trial controls in release'}
    $logic = (($types | Where-Object Name -eq 'Flow').Methods | Where-Object Name -eq FindYards).Body.Instructions
    foreach ($p in 'ContainerYard01','ContainerYard02','ContainerYard03','CargoTrainTerminal01','CargoTrainTerminal02') {
        if ($logic.Operand -notcontains $p) {throw "Missing prefab $p"}
    }
    Write-Output "OK. Five stock assets, no test runner."
} finally { $a.Dispose() }
& "$PSScriptRoot/verification/v16/tests/test.ps1" -GamePath $GamePath
Get-FileHash $path
