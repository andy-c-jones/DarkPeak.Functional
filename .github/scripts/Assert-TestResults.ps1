<#
.SYNOPSIS
    Fails unless the TRX files in a directory show that the named test classes really ran and passed.

.DESCRIPTION
    `dotnet test` succeeds when every selected test is skipped, and a test that is gated on an environment variable
    (an emulator, a real cloud account, a second process) is skipped, not failed, when the variable is missing.
    This script reads the structured TRX that the TUnit runner writes (`--report-trx`), so a skipped or missing
    fixture cannot pass as a green run, and no text of a console log can match by accident.

    A result belongs to a class through its test definition: `UnitTestResult/@executionId` joins
    `UnitTest/Execution/@id`, whose `TestMethod/@className` names the class. A skipped result has the outcome
    `NotExecuted` and the reason in `Output/DebugTrace` (`Skipped: <reason>`).

.PARAMETER ResultsDirectory
    The directory that was passed to `--results-directory`. Every *.trx below it is read.

.PARAMETER Class
    Simple or full names of the test classes to check. Each one must have at least one result.

.PARAMETER MinimumPassed
    The least number of passed results, over all the classes, that the run must show.

.PARAMETER RequireTest
    Test names (a method name, or a method name with its arguments such as `Method(hardlink)`) that must have run and
    passed. A bare method name covers every argument set of that method.

.PARAMETER AllowedSkipReason
    A regular expression. When it is given, every skipped result must have a reason that matches it. Without it,
    skipped results are tolerated (the local store skips cases that its platform cannot run).

.PARAMETER NoSkips
    Fails on any skipped result.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ResultsDirectory,
    [Parameter(Mandatory)] [string[]] $Class,
    [int] $MinimumPassed = 1,
    [string[]] $RequireTest = @(),
    [string] $AllowedSkipReason,
    [switch] $NoSkips
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$problems = [System.Collections.Generic.List[string]]::new()
function Fail([string] $message) { $problems.Add($message) }

$files = @(Get-ChildItem -Path $ResultsDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue)
if ($files.Count -eq 0) {
    Write-Host "::error::No .trx file was written below '$ResultsDirectory', so nothing proves that the tests ran."
    exit 1
}

$namespace = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
$results = [System.Collections.Generic.List[object]]::new()

foreach ($file in $files) {
    $xml = [xml] (Get-Content -LiteralPath $file.FullName -Raw)
    $names = [System.Xml.XmlNamespaceManager]::new($xml.NameTable)
    $names.AddNamespace('t', $namespace)

    $classByExecution = @{}
    foreach ($definition in $xml.SelectNodes('//t:TestDefinitions/t:UnitTest', $names)) {
        $execution = $definition.SelectSingleNode('t:Execution', $names)
        $method = $definition.SelectSingleNode('t:TestMethod', $names)
        if ($null -ne $execution -and $null -ne $method) {
            $classByExecution[$execution.GetAttribute('id')] = $method.GetAttribute('className')
        }
    }

    foreach ($result in $xml.SelectNodes('//t:Results/t:UnitTestResult', $names)) {
        $trace = $result.SelectSingleNode('t:Output/t:DebugTrace', $names)
        $failure = $result.SelectSingleNode('t:Output/t:ErrorInfo/t:Message', $names)
        $reason = if ($null -ne $trace) { ($trace.InnerText -replace '^\s*Skipped:\s*', '').Trim() } else { '' }
        $results.Add([pscustomobject]@{
            Class   = $classByExecution[$result.GetAttribute('executionId')]
            Test    = $result.GetAttribute('testName')
            Outcome = $result.GetAttribute('outcome')
            Reason  = $reason
            Error   = if ($null -ne $failure) { $failure.InnerText.Trim() } else { '' }
        })
    }
}

# A run over several assemblies also writes a merged-*.trx that repeats every result of the per-assembly files, which
# would count each test twice and halve every minimum. The same test with the same outcome is counted once.
$results = @($results | Sort-Object Class, Test, Outcome, Reason -Unique)

function Test-ClassMatch([string] $actual, [string] $wanted) {
    -not [string]::IsNullOrEmpty($actual) -and ($actual -eq $wanted -or $actual.EndsWith(".$wanted", [System.StringComparison]::Ordinal))
}

$selected = @($results | Where-Object { $result = $_; $Class | Where-Object { Test-ClassMatch $result.Class $_ } })
$passed = @($selected | Where-Object Outcome -eq 'Passed')
$skipped = @($selected | Where-Object Outcome -eq 'NotExecuted')
$failed = @($selected | Where-Object { $_.Outcome -notin 'Passed', 'NotExecuted' })

foreach ($name in $Class) {
    if (-not ($selected | Where-Object { Test-ClassMatch $_.Class $name })) {
        Fail "No result was recorded for the class '$name': it did not run."
    }
}

foreach ($result in $failed) {
    Fail "$($result.Class).$($result.Test) finished as $($result.Outcome). $($result.Error)"
}

if ($passed.Count -lt $MinimumPassed) {
    Fail "Only $($passed.Count) of the selected tests passed, and at least $MinimumPassed must (skipped: $($skipped.Count))."
}

if ($NoSkips) {
    foreach ($result in $skipped) {
        Fail "$($result.Class).$($result.Test) was skipped ($($result.Reason)), and nothing may be skipped here."
    }
}
elseif ($PSBoundParameters.ContainsKey('AllowedSkipReason')) {
    foreach ($result in $skipped) {
        if ($result.Reason -notmatch $AllowedSkipReason) {
            Fail "$($result.Class).$($result.Test) was skipped for an unexpected reason: '$($result.Reason)'."
        }
    }
}

foreach ($required in $RequireTest) {
    $matching = @($selected | Where-Object { $_.Test -eq $required -or $_.Test.StartsWith("$required(", [System.StringComparison]::Ordinal) })
    if ($matching.Count -eq 0) {
        Fail "The required test '$required' has no result in the selected classes."
    }
    elseif (@($matching | Where-Object Outcome -ne 'Passed').Count -gt 0) {
        $outcomes = ($matching | ForEach-Object { "$($_.Test)=$($_.Outcome)" }) -join ', '
        Fail "The required test '$required' did not pass everywhere: $outcomes."
    }
}

Write-Host "Classes: $($Class -join ', '). Passed: $($passed.Count), skipped: $($skipped.Count), failed: $($failed.Count), from $($files.Count) result file(s)."

if ($problems.Count -gt 0) {
    foreach ($problem in $problems) {
        Write-Host "::error::$problem"
    }

    exit 1
}

if ($RequireTest.Count -gt 0) {
    Write-Host "Required tests passed: $($RequireTest -join '; ')"
}
