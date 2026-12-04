function Get-CoreTestToolAssets([string]$RepositoryRoot) {
    $catalog = Get-Content -LiteralPath (Join-Path $RepositoryRoot 'src/FolderRewind/Services/Onboarding/OnboardingToolAssets.cs') -Raw
    $initializer = Get-Content -LiteralPath (Join-Path $RepositoryRoot 'src/FolderRewind/Services/Cloud/OpenListInitializer.cs') -Raw
    $rcloneAssets = [regex]::Matches($catalog, '\("rclone", Architecture\.X64\) => \("(?<version>v[\d.]+)", "(?<repository>[^"]+)", "(?<file>[^"]+)", "(?<hash>[a-f0-9]{64})"\)')
    $openList = [regex]::Match($catalog, '\("openlist", Architecture\.X64\) => \("v" \+ OpenListInitializer\.SupportedVersion, "(?<repository>[^"]+)", "(?<file>[^"]+)", "(?<hash>[a-f0-9]{64})"\)')
    $openListVersion = [regex]::Match($initializer, 'SupportedVersion\s*=\s*"(?<version>[\d.]+)"')
    if ($rcloneAssets.Count -ne 1 -or -not ($openList.Success -and $openListVersion.Success)) {
        throw 'Pinned Windows x64 test tool assets are missing.'
    }
    $rclone = $rcloneAssets[0]
    [ordered]@{
        rclone = [ordered]@{
            version = $rclone.Groups['version'].Value
            repository = $rclone.Groups['repository'].Value
            file = $rclone.Groups['file'].Value
            sha256 = $rclone.Groups['hash'].Value
        }
        openList = [ordered]@{
            version = 'v' + $openListVersion.Groups['version'].Value
            repository = $openList.Groups['repository'].Value
            file = $openList.Groups['file'].Value
            sha256 = $openList.Groups['hash'].Value
        }
    }
}

function Get-CoreTestInputs([string]$RepositoryRoot, [string]$SevenZipRelease, [string]$SevenZipSha256) {
    if (-not $SevenZipRelease -or $SevenZipSha256 -cnotmatch '^[a-f0-9]{64}$') {
        throw 'Expected a resolved 7-Zip release and x64 installer digest.'
    }
    $sdk = (Get-Content -LiteralPath (Join-Path $RepositoryRoot 'global.json') -Raw | ConvertFrom-Json).sdk.version
    $tools = Get-CoreTestToolAssets $RepositoryRoot
    # Hash the filter values so Windows and Linux checkouts agree on the partition.
    $partition = (Get-CoreTestHostShardClasses) -join "`n"
    $partitionDigest = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($partition))
    [ordered]@{
        configuration = 'Release'
        platform = 'Windows/X64'
        sdk = $sdk
        sevenZipRelease = $SevenZipRelease
        sevenZipSha256 = $SevenZipSha256
        rcloneVersion = $tools.rclone.version
        rcloneSha256 = $tools.rclone.sha256
        openListVersion = $tools.openList.version
        openListSha256 = $tools.openList.sha256
        hostPartitionSha256 = [Convert]::ToHexString($partitionDigest).ToLowerInvariant()
    }
}

function Assert-CoreTestMatch([System.Collections.IDictionary]$Actual, [System.Collections.IDictionary]$Expected, [string]$Label) {
    foreach ($key in $Expected.Keys) {
        if ([string]$Actual[$key] -cne [string]$Expected[$key]) { throw "$Label differs at $key." }
    }
}

function Assert-CoreTestToolDigests([System.Collections.IDictionary]$Tools) {
    foreach ($field in @('sevenZipExecutableSha256','rcloneExecutableSha256','openListExecutableSha256')) {
        if ($Tools[$field] -cnotmatch '^[a-f0-9]{64}$') { throw "Missing core test tool digest: $field" }
    }
}

function Get-CoreTestWorkflowRun {
    $workflow = $env:GITHUB_WORKFLOW_REF -replace ('^' + [regex]::Escape($env:GITHUB_REPOSITORY) + '/'), ''
    [ordered]@{
        repository = $env:GITHUB_REPOSITORY
        repositoryId = $env:GITHUB_REPOSITORY_ID
        workflow = ($workflow -split '@', 2)[0]
        event = $env:GITHUB_EVENT_NAME
        ref = $env:GITHUB_REF
        sourceRevision = $env:GITHUB_SHA
        runId = $env:GITHUB_RUN_ID
        attempt = $env:GITHUB_RUN_ATTEMPT
    }
}

function Assert-CoreTestRunForCurrentAttempt([System.Collections.IDictionary]$Run) {
    $current = Get-CoreTestWorkflowRun
    if ($Run.attempt -cnotmatch '^[1-9]\d*$' -or [int]$Run.attempt -gt [int]$current.attempt) {
        throw 'Core test evidence belongs to an invalid workflow attempt.'
    }
    $current.attempt = $Run.attempt
    Assert-CoreTestMatch $Run $current 'Core test run'
}

function Get-CoreTestHostShardClasses {
    @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'CoreTestHostShardA.txt') | Where-Object { $_ -and -not $_.StartsWith('#') })
}

function Get-CoreTestSliceReports([string]$Slice) {
    switch ($Slice) {
        'host-a' { 'host-a' }
        'host-b' { 'host-b' }
        'support' { 'abstractions'; 'runtime'; 'recovery' }
        'All' { 'abstractions'; 'runtime'; 'host'; 'recovery' }
        default { throw "Unknown core test slice: $Slice" }
    }
}

function Get-CoreTestTrx([string]$Path) {
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $reader = [Xml.XmlReader]::Create($Path, $settings)
    try {
        $trx = [Xml.XmlDocument]::new()
        $trx.Load($reader)
    } finally { $reader.Dispose() }
    $summary = $trx.SelectSingleNode('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]')
    if ($null -eq $summary) { throw "Missing TRX summary: $Path" }
    $count = $summary.SelectSingleNode('*[local-name()="Counters"]')
    if ($null -eq $count -or $summary.GetAttribute('outcome') -cne 'Completed' -or [int]$count.GetAttribute('total') -le 0 -or
        [int]$count.GetAttribute('passed') -ne [int]$count.GetAttribute('total')) {
        throw "Failed, skipped or incomplete tests: $Path"
    }
    $trx
}

function Get-CoreTestReportSummary([string]$Path, [string]$Report) {
    $trx = Get-CoreTestTrx $Path
    $count = $trx.SelectSingleNode('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
    $results = $trx.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="Results"]/*[local-name()="UnitTestResult"]')
    if ($results.Count -ne [int]$count.GetAttribute('total') -or @($results | Where-Object { $_.GetAttribute('outcome') -cne 'Passed' }).Count) {
        throw "TRX result rows differ from the passing counts: $Report"
    }

    if ($Report -in @('host-a','host-b')) {
        $classes = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
        foreach ($test in $trx.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="TestDefinitions"]/*[local-name()="UnitTest"]')) {
            $method = $test.SelectSingleNode('*[local-name()="TestMethod"]')
            if ($null -eq $method) { throw "Missing Host test method: $Report" }
            $classes.Add($test.GetAttribute('id'), $method.GetAttribute('className'))
        }
        $included = Get-CoreTestHostShardClasses
        foreach ($row in $results) {
            $testId = $row.GetAttribute('testId')
            if (-not $classes.ContainsKey($testId) -or -not $classes[$testId] -or
                (($classes[$testId] -cin $included) -ne ($Report -eq 'host-a'))) {
                throw "Host test row is outside its assigned shard: $Report/$($row.GetAttribute('testName'))"
            }
        }
    }
    [pscustomobject]@{ suite = $Report; total = $results.Count; passed = $results.Count; status = 'passed' }
}

function Read-CoreTestEvidence([string]$Directory, [System.Collections.IDictionary]$ExpectedRun, [System.Collections.IDictionary]$ExpectedInputs) {
    $evidence = Get-Content -LiteralPath (Join-Path $Directory 'evidence.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($evidence.schemaVersion -ne 1) { throw 'Unsupported core test evidence version.' }
    Assert-CoreTestMatch $evidence.run $ExpectedRun 'Core test producer'
    Assert-CoreTestMatch $evidence.inputs $ExpectedInputs 'Core test inputs'
    Assert-CoreTestToolDigests $evidence.tools

    $required = @('abstractions','runtime','host-a','host-b','recovery')
    if (@($evidence.reports).Count -ne $required.Count -or
        @(Get-ChildItem -LiteralPath $Directory -Recurse -File -Filter '*.trx').Count -ne $required.Count) {
        throw 'Expected exactly five core test reports.'
    }
    $summaries = @{}
    foreach ($name in $required) {
        $rows = @($evidence.reports | Where-Object { $_.report -ceq $name })
        $path = Join-Path $Directory "$name/core-tests.trx"
        if ($rows.Count -ne 1 -or $rows[0].attempt -cnotmatch '^\d+$' -or [int]$rows[0].attempt -lt 1 -or
            [int]$rows[0].attempt -gt [int]$evidence.run.attempt -or
            (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -cne $rows[0].sha256) {
            throw "Missing or mismatched core test report: $name"
        }
        $summaries[$name] = Get-CoreTestReportSummary $path $name
    }
    $hostCount = $summaries['host-a'].total + $summaries['host-b'].total
    [pscustomobject]@{
        run = $evidence.run
        inputs = $evidence.inputs
        tools = $evidence.tools
        reports = $evidence.reports
        tests = @($summaries.abstractions; $summaries.runtime;
            [pscustomobject]@{ suite = 'host'; total = $hostCount; passed = $hostCount; status = 'passed' };
            $summaries.recovery)
    }
}
