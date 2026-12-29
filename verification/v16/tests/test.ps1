# PowerShell 7. Everything compiles in memory and no simulation is started.
param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")
$ErrorActionPreference = 'Stop'
$src = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$managed = Join-Path $GamePath 'Cities2_Data/Managed'
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$names = 'mscorlib','System','System.Core','netstandard','Unity.Mathematics','Unity.Collections',
    'Unity.Burst','Unity.Entities','UnityEngine.CoreModule','Colossal.Core','Colossal.Collections','Colossal.Mathematics','Game'
$refs = [Microsoft.CodeAnalysis.MetadataReference[]] @(foreach ($name in $names) {
    $file = Join-Path $managed "$name.dll"
    if ($name -notin 'mscorlib','System','System.Core','netstandard') {
        [void][Reflection.Assembly]::LoadFrom($file)
    }
    [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($file)
})
$trees = [Microsoft.CodeAnalysis.SyntaxTree[]] @(foreach ($file in @(
    'DockScheduler.cs', 'ArrivalJob.cs', 'Clearance.cs', 'ZoneRules.cs', 'LoadingZone.cs',
    'verification/v11/Fixture.cs', 'verification/v11/Tests.cs',
    'verification/v14/tests/Host.cs','verification/v14/tests/DockTests.cs',
    'verification/v14/SweptTests.cs','SweptClearance.cs','PassRules.cs','verification/v151/tests/YieldTests.cs','YieldControl.cs',
    'InternalPass.cs','verification/v16/tests/FlowTests.cs','verification/v16/tests/EndpointTests.cs'
)) {
    $code = [IO.File]::ReadAllText((Join-Path $src $file))
    if ($file -eq 'verification/v14/tests/Host.cs') {
        # Keep the historical harness on disk unchanged. New tests opt into
        # the current behavior via the same profile threshold as the trial.
        $anchor = 'public static bool Diagnostics => false;'
        if (-not $code.Contains($anchor)) { throw 'Missing Mod test fixture' }
        $code = $code.Replace($anchor, "$anchor`n        public static bool Improved => Profile >= 11;")
    }
    if ($file -in 'YieldControl.cs','InternalPass.cs') {
        # Preserve the production nested types verbatim. The system lifecycle
        # and native scheduling run in the game only.
        $root = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($code).GetRoot()
        $types = @($root.Members[0].Members[0].Members | Where-Object {
            $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax]
        })
        $required = if ($file -eq 'YieldControl.cs') { 'Facilities','Counts','Lease','Gather','Pace' } else { 'Find','Change' }
        foreach ($type in $required) {
            if ($type -notin $types.Identifier.ValueText) { throw "Missing production struct $type" }
        }
        $imports = ($root.Usings | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
        $body = ($types | ForEach-Object { $_.ToFullString() }) -join [Environment]::NewLine
        $className = [IO.Path]::GetFileNameWithoutExtension($file)
        $code = "$imports`nnamespace StorageYardTerminalFlow { public sealed partial class $className {`n$body`n} }"
    }
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($code, $null, $file)
})
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$build = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('DockChecks',$trees,$refs,$options)
$stream = [IO.MemoryStream]::new()
try {
    $result = $build.Emit($stream)
    if (!$result.Success) { throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    $assembly = [Reflection.Assembly]::Load($stream.ToArray())
    $flow = $assembly.GetType('StorageYardTerminalFlow.Flow')
    $flow.GetMethod('RunTests').Invoke($null,$null)
    $assembly.GetType('StorageYardTerminalFlow.YieldControl').GetMethod('RunYieldTests').Invoke($null,$null)
    $assembly.GetType('StorageYardTerminalFlow.SweptTests').GetMethod('Run').Invoke($null,$null)
    $flow.GetMethod('RunDockTests').Invoke($null,$null)
    $flow.GetMethod('RunFlowTests').Invoke($null,$null)
    $flow.GetMethod('RunEndpointTests').Invoke($null,$null)
    $assembly.GetType('StorageYardTerminalFlow.YieldControl').GetMethod('RunPassTests').Invoke($null,$null)
} finally { $stream.Dispose() }
