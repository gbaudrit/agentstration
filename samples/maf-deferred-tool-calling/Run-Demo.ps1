param(
    [string] $OllamaModel,
    [switch] $Streaming,
    [switch] $MixedBatch,
    [switch] $DeferredPair,
    [switch] $KillAfterCheckpoint
)

$ErrorActionPreference = 'Stop'
if ($MixedBatch -and $DeferredPair) { throw 'Choose only one tool-call scenario.' }

function Invoke-StartAndKill {
    param([string] $AppPath, [string] $CheckpointPath, [string[]] $StartOptions)

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    foreach ($argument in (@($AppPath, 'start', $CheckpointPath, '--hold-after-save') + $StartOptions)) {
        $startInfo.ArgumentList.Add($argument)
    }

    $agentProcess = [System.Diagnostics.Process]::Start($startInfo)
    $deadline = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(3))
    try {
        while ($null -ne ($line = $agentProcess.StandardOutput.ReadLineAsync($deadline.Token).GetAwaiter().GetResult())) {
            if ($line.StartsWith('checkpoint waiting ', [System.StringComparison]::Ordinal)) {
                if ($agentProcess.HasExited) { throw 'The agent exited before it could be killed.' }
                $agentProcess.Kill()
                if (!$agentProcess.WaitForExit(5000)) { throw 'The killed agent did not exit.' }
                Write-Output $line
                Write-Output "Killed initial agent pid=$($agentProcess.Id) after checkpoint publication."
                return
            }
            Write-Output $line
        }
        throw 'The agent exited before reporting a waiting checkpoint.'
    }
    finally {
        if (!$agentProcess.HasExited) {
            $agentProcess.Kill()
            $agentProcess.WaitForExit()
        }
        $deadline.Dispose()
        $agentProcess.Dispose()
    }
}

$project = Join-Path $PSScriptRoot 'Agentstration.DeferredToolCalling.Poc.csproj'
dotnet build $project --configuration Release
if ($LASTEXITCODE -ne 0) { throw 'POC build failed.' }

$app = Join-Path $PSScriptRoot 'bin/Release/net10.0/Agentstration.DeferredToolCalling.Poc.dll'
$output = Join-Path $PSScriptRoot ('artifacts/' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $output | Out-Null
$checkpoint = Join-Path $output 'checkpoint.json'

$options = @()
if ($OllamaModel) { $options += $OllamaModel }
if ($Streaming) { $options += '--stream' }
if ($MixedBatch) { $options += '--mixed-batch' }
if ($DeferredPair) { $options += '--deferred-pair' }

if ($KillAfterCheckpoint) {
    $startTrace = @(Invoke-StartAndKill -AppPath $app -CheckpointPath $checkpoint -StartOptions $options)
    $startTrace | Write-Output
}
else {
    $startTrace = @(dotnet $app start $checkpoint @options)
    $startTrace | Write-Output
    if ($LASTEXITCODE -ne 0) { throw 'Initial agent process failed.' }
}

$waiting = Get-Content -Raw -LiteralPath $checkpoint | ConvertFrom-Json
$deferred = @($waiting.pending | Where-Object name -CEQ 'execute_long_running_task')
if ($DeferredPair) {
    $jobs = @($deferred | ForEach-Object { $_.arguments.job })
    if ($waiting.immediateInvocations -ne 0 -or $waiting.pending.Count -ne 2 -or $deferred.Count -ne 2 -or
        $jobs -cnotcontains 'job-42' -or $jobs -cnotcontains 'job-43' -or
        @($deferred | Where-Object { $null -ne $_.result }).Count -ne 0 -or $deferred[0].id -ceq $deferred[1].id) {
        throw "The model did not produce two distinct pending calls for job-42 and job-43. See $checkpoint"
    }

    $firstCall, $secondCall = $deferred
    $modelReplies = @($startTrace -cmatch '^model.out ')
    $expectedCalls = "call execute_long_running_task/$($firstCall.id), call execute_long_running_task/$($secondCall.id)"
    if ($modelReplies.Count -ne 1 -or $modelReplies[0] -cne "model.out $expectedCalls") {
        throw "The two calls were not made in one model response. See $checkpoint"
    }

    dotnet $app execute $checkpoint $secondCall.id
    if ($LASTEXITCODE -ne 0) { throw 'External tool process failed for the second call.' }
    $partial = Get-Content -Raw -LiteralPath $checkpoint | ConvertFrom-Json
    if ($partial.pending[0].id -cne $firstCall.id -or $null -ne $partial.pending[0].result -or
        $partial.pending[1].id -cne $secondCall.id -or $partial.pending[1].result.status -cne 'succeeded' -or
        $partial.pending[1].result.value -cne "COMPLETED-$($secondCall.arguments.job)") {
        throw "The second call's result was not saved on its own CallId. See $checkpoint"
    }

    $partialHash = (Get-FileHash -LiteralPath $checkpoint).Hash
    $partialTrace = @(& {
        $PSNativeCommandUseErrorActionPreference = $false
        dotnet $app resume $checkpoint 2>&1 | ForEach-Object { $_.ToString() }
    })
    $partialTrace | Write-Output
    if ($LASTEXITCODE -ne 1 -or @($partialTrace -cmatch '^model.in ').Count -ne 0 -or
        'The whole tool-call batch must have results before resuming.' -cnotin $partialTrace -or
        (Get-FileHash -LiteralPath $checkpoint).Hash -cne $partialHash) {
        throw "Partial resume did not stop before inference with an unchanged checkpoint. See $checkpoint"
    }
    Write-Output 'Verified that partial resume waits for the remaining result.'

    dotnet $app execute $checkpoint $firstCall.id
    if ($LASTEXITCODE -ne 0) { throw 'External tool process failed for the first call.' }
    $ready = Get-Content -Raw -LiteralPath $checkpoint | ConvertFrom-Json
    for ($index = 0; $index -lt $deferred.Count; $index++) {
        $call = $deferred[$index]
        $resolved = $ready.pending[$index]
        if ($resolved.id -cne $call.id -or $resolved.result.status -cne 'succeeded' -or
            $resolved.result.value -cne "COMPLETED-$($call.arguments.job)") {
            throw "A tool result does not match $($call.id). See $checkpoint"
        }
    }
}
else {
    $expectedCallCount = if ($MixedBatch) { 2 } else { 1 }
    if ($waiting.immediateInvocations -ne 1 -or $waiting.pending.Count -ne $expectedCallCount -or
        $deferred.Count -ne 1 -or $deferred[0].arguments.job -cne 'job-42' -or $null -ne $deferred[0].result) {
        throw "The model did not produce the expected pending call. See $checkpoint"
    }
}

if ($MixedBatch) {
    $immediate = @($waiting.pending | Where-Object name -CEQ 'get_context')
    $modelReplies = @($startTrace -cmatch '^model.out ')
    if ($immediate.Count -ne 1 -or $immediate[0].result -cne 'CTX-42' -or $modelReplies.Count -ne 1 -or
        !$modelReplies[0].Contains("call get_context/$($immediate[0].id)") -or
        !$modelReplies[0].Contains("call execute_long_running_task/$($deferred[0].id)")) {
        throw "The two calls were not made in one model response. See $checkpoint"
    }
}

if (!$DeferredPair) {
    dotnet $app execute $checkpoint $deferred[0].id
    if ($LASTEXITCODE -ne 0) { throw 'External tool process failed.' }
}

$resumeTrace = @(dotnet $app resume $checkpoint)
$resumeTrace | Write-Output
if ($LASTEXITCODE -ne 0) { throw 'Restored agent process failed.' }

if ($KillAfterCheckpoint) {
    $initialProcess = @($startTrace -cmatch '^start pid=\d+$')
    $resumedProcess = @($resumeTrace -cmatch '^resume pid=\d+$')
    if ($initialProcess.Count -ne 1 -or $resumedProcess.Count -ne 1 -or
        ($initialProcess[0] -creplace '^start ', '') -ceq ($resumedProcess[0] -creplace '^resume ', '')) {
        throw "The resume did not report a distinct process ID. See $checkpoint"
    }
}

$complete = Get-Content -Raw -LiteralPath $checkpoint | ConvertFrom-Json
$expectedImmediate = if ($DeferredPair) { 0 } else { 1 }
$expectedFirstValue = if ($DeferredPair) { 'COMPLETED-job-43' } else { 'CTX-42' }
if ($complete.immediateInvocations -ne $expectedImmediate -or $complete.pending.Count -ne 0 -or
    $complete.finalText -cnotmatch $expectedFirstValue -or $complete.finalText -cnotmatch 'COMPLETED-job-42') {
    throw "The resumed model did not report both actual tool values. See $checkpoint"
}

if ($DeferredPair) {
    $modelInputs = @($resumeTrace -cmatch '^model.in ')
    $expectedInput = "model.in $expectedCalls, result $($firstCall.id), result $($secondCall.id)"
    if ($modelInputs.Count -ne 1 -or $modelInputs[0] -cne $expectedInput) {
        throw "The resumed inference did not receive both original CallIds in call order. See $checkpoint"
    }
}

if ($MixedBatch) {
    $modelInputs = @($resumeTrace -cmatch '^model.in ')
    if ($modelInputs.Count -ne 1 -or
        !$modelInputs[0].Contains("result $($immediate[0].id)") -or
        !$modelInputs[0].Contains("result $($deferred[0].id)")) {
        throw "The resumed inference did not receive both original tool results. See $checkpoint"
    }

    $completeHash = (Get-FileHash -LiteralPath $checkpoint).Hash
    $repeatedTrace = @(dotnet $app resume $checkpoint)
    if ($LASTEXITCODE -ne 0 -or @($repeatedTrace -cmatch '^model.in ').Count -ne 0 -or
        (Get-FileHash -LiteralPath $checkpoint).Hash -cne $completeHash) {
        throw "A repeated resume changed the completed run. See $checkpoint"
    }
    Write-Output 'Verified that repeated resume makes no model call and leaves the checkpoint intact.'
}

Write-Output "Verified the resume. Checkpoint: $checkpoint"
