# Reads the built mod and the game's dlls without running them. Fails when a Harmony patch is not in the list in Plugin.cs,
# points to a method that does not exist or names a parameter it does not have, or when two messages share a number.
# Patches that choose their methods in code (TargetMethod) are only checked for being in the list.
param([Parameter(Mandatory)][string]$Mod, [Parameter(Mandatory)][string]$GameDir)
$ErrorActionPreference = "Stop"
Add-Type -Path "$GameDir\BepInEx\core\Mono.Cecil.dll"
$resolver = New-Object Mono.Cecil.DefaultAssemblyResolver
foreach ($d in "$GameDir\BepInEx\interop", "$GameDir\BepInEx\core", "$GameDir\dotnet") { $resolver.AddSearchDirectory($d) }
$params = New-Object Mono.Cecil.ReaderParameters
$params.AssemblyResolver = $resolver
$module = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($Mod, $params).MainModule
$bad = New-Object System.Collections.Generic.List[string]

$listed = @{}
foreach ($i in ($module.GetType("SodCoop.Plugin").Methods | Where-Object Name -eq "Load").Body.Instructions) {
    if ($i.OpCode.Name -eq "ldtoken") { $listed[$i.Operand.Name] = $true }
}

$patches = 0
foreach ($t in $module.GetTypes()) {
    $attrs = @($t.CustomAttributes | Where-Object { $_.AttributeType.Name -eq "HarmonyPatch" })
    if (!$attrs) { continue }
    $patches++
    if (!$listed[$t.Name] -and $t.Name -ne "GtInput") { # the test agent installs that one itself
        $bad.Add("$($t.Name): not in the patch list in Plugin.cs, so it never runs")
    }
    foreach ($a in $attrs) {
        $type = $null; $name = $null; $kind = 0; $types = $null
        foreach ($x in $a.ConstructorArguments) {
            switch -Wildcard ($x.Type.FullName) {
                "System.Type" { $type = $x.Value }
                "System.String" { $name = $x.Value }
                "*MethodType" { $kind = $x.Value }
                "System.Type[[]]" { $types = (@($x.Value) | ForEach-Object { $_.Value.FullName }) -join "," }
            }
        }
        if (!$type) { continue }
        $def = $type.Resolve()
        if (!$def) { $bad.Add("$($t.Name): the game has no class $($type.FullName)"); continue }
        if ($kind -eq 1) { $name = "get_$name" } elseif ($kind -eq 2) { $name = "set_$name" } elseif ($kind -eq 3) { $name = ".ctor" }
        $found = @($def.Methods | Where-Object { $_.Name -eq $name -and ($null -eq $types -or (@($_.Parameters | ForEach-Object { $_.ParameterType.FullName }) -join ",") -eq $types) })
        if ($found.Count -ne 1) { $bad.Add("$($t.Name): $($type.Name).$name($types) " + $(if ($found) { "has $($found.Count) overloads, name the parameter types" } else { "does not exist in the game" })); continue }
        foreach ($m in $t.Methods) {
            if ($m.Name -notmatch "^(Prefix|Postfix|Finalizer)$") { continue }
            foreach ($p in $m.Parameters) {
                if ($p.Name -match "^__(\d+)$") { if ([int]$Matches[1] -ge $found[0].Parameters.Count) { $bad.Add("$($t.Name).$($m.Name): $($type.Name).$name has no parameter number $($Matches[1])") } }
                elseif (!$p.Name.StartsWith("__") -and $found[0].Parameters.Name -notcontains $p.Name) { $bad.Add("$($t.Name).$($m.Name): $($type.Name).$name has no parameter '$($p.Name)', only: $($found[0].Parameters.Name -join ', ')") }
            }
        }
    }
}

$messages = @($module.GetType("SodCoop.Net").Fields | Where-Object { $_.HasConstant -and $_.Name -cmatch "^Msg[A-Z]" })
foreach ($g in $messages | Group-Object Constant | Where-Object Count -gt 1) { $bad.Add("message number $($g.Name) is used by $($g.Group.Name -join ' and ')") }

if (!$patches -or !$messages) { $bad.Add("found no patches or no messages: this check no longer fits the code") }
$bad
if ($bad) { exit 1 }
"check: $patches patch classes and $($messages.Count) messages are fine"
