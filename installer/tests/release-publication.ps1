# Windows PowerShell 5.1, standalone. Exercise production functions without invoking build tools.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../build.ps1'
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw "$parseErrors" }
foreach ($fn in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    $fixture = (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString() + '.ps1')); try { [IO.File]::WriteAllText($fixture, $fn.Extent.Text, [Text.Encoding]::UTF8); . $fixture } finally { Remove-Item -LiteralPath $fixture }
}
$root = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))).FullName
try {
    foreach ($case in 'fresh', 'replace', 'setup-only', 'rollback', 'missing') {
        $pending = Join-Path $root "$case/candidate"
        $release = Join-Path $root "$case/release"
        $names = @('app', 'app.zip', 'setup.exe')
        foreach ($dir in $pending, $release) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
        foreach ($name in $names) {
            foreach ($dir in $pending, $release) {
                if ($dir -eq $release -and ($case -eq 'fresh' -or ($case -eq 'setup-only' -and $name -ne 'setup.exe'))) { continue }
                if ($dir -eq $pending -and $case -eq 'missing' -and $name -eq 'app.zip') { continue }
                $path = Join-Path $dir $name
                if ($name -eq 'app') {
                    [IO.Directory]::CreateDirectory($path) | Out-Null
                    $path = Join-Path $path 'payload'
                }
                [IO.File]::WriteAllText($path, $dir)
            }
        }
        $lock = $null
        if ($case -eq 'rollback') { $lock = [IO.File]::OpenRead((Join-Path $pending 'setup.exe')) }
        $failed = $false
        try { Publish-Release $pending $release $names -Replace:($case -in 'replace', 'rollback', 'missing') }
        catch { $failed = $true }
        finally { if ($lock) { $lock.Dispose() } }
        if ($failed -ne ($case -in 'rollback', 'missing', 'setup-only')) { throw "Unexpected result: $case" }
        foreach ($name in $names) {
            $path = Join-Path $release $name
            if ($case -eq 'setup-only' -and $name -ne 'setup.exe') {
                if (Test-Path -LiteralPath $path) { throw "Unexpected output: $path" }
                continue
            }
            if ($name -eq 'app') { $path = Join-Path $path 'payload' }
            $expected = if ($failed) { $release } else { $pending }
            if ([IO.File]::ReadAllText($path) -ne $expected) { throw "Wrong contents: $path" }
        }
        Write-Host "PASS $case"
    }
} finally {
    if ((Split-Path $root -Parent) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
