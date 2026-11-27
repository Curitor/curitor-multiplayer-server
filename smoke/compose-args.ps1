# Shared by smoke.ps1 and e2e.ps1 (dot-sourced). Works with Windows PowerShell 5.1 and PowerShell 7.

# `powershell -File x.ps1 -Containers a,b` delivers ONE string "a,b" to a [string[]] parameter. Accept arrays and
# comma-, semicolon- or space-separated strings and return the clean list of names.
function Split-NameList($values) {
    $names = New-Object System.Collections.Generic.List[string]
    foreach ($v in @($values)) {
        if ($null -eq $v) { continue }
        foreach ($part in ([string]$v -split '[,;\s]+')) { if ($part) { $names.Add($part) } }
    }
    return , $names.ToArray()
}

# Arguments that go between `docker compose` and the subcommand: -p <project> and -f <file>, each only when given.
function Get-ComposeArgs([string]$project, [string]$file) {
    $a = New-Object System.Collections.Generic.List[string]
    if ($project) { $a.Add('-p'); $a.Add($project) }
    if ($file) { $a.Add('-f'); $a.Add($file) }
    return , $a.ToArray()
}
