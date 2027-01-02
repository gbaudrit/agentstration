#requires -Version 7.4
<#
.SYNOPSIS
Opt-in live smoke test using isolated data, real processes and public endpoints.
.DESCRIPTION
Run from the repository root after a Release build. No live model is required.
The catalogue configures a PostgreSQL connection. Use a disposable password by
default. -Acquire exercises both live sources and local content publication.
PostgreSQL and OpenAPI types are applied from their enrolled extension catalogues
through approved Bootstrap plans. This profile no longer writes raw content to PostgreSQL JSONB.
The test creates only its own processes and data, and always stops those processes.
#>
[CmdletBinding()]
param([switch] $Live, [switch] $Acquire, [securestring] $PostgreSqlPassword, [string] $BrowserSmokeScript)
if (-not $Live) { throw 'Pass -Live to authorize the public Nantes/Google News requests.' }
$ErrorActionPreference = 'Stop'
$repo = (Get-Location).Path
$root = Join-Path $repo ('.agentstration/nantes-alertes/smoke-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
function Port {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop(); return $port
}
$authority = 'http://127.0.0.1:' + (Port)
$openapiEndpoint = 'http://127.0.0.1:' + (Port)
$postgresEndpoint = 'http://127.0.0.1:' + (Port)
$fixturePassword = [Guid]::NewGuid().ToString('N')
$key = Join-Path $root 'aep.key'
[IO.File]::WriteAllText($key, [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(40)))
$masterKey = Join-Path $root 'master.key'
[IO.File]::WriteAllText($masterKey, [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))
function Start-App($project, $settings, $name) {
    $settings.ASPNETCORE_ENVIRONMENT = 'Development'
    $settings.Logging__LogLevel__Default = 'Warning'
    $sourceRoot = if ($project -like 'Agentstration.Extensions.*') { 'src/extensions' } else { 'src' }
    $projectDirectory = Join-Path (Join-Path $repo $sourceRoot) $project
    $dll = Join-Path $projectDirectory "bin/Release/net10.0/$project.dll"
    $process = Start-Process -FilePath (Get-Command dotnet).Source -ArgumentList @($dll) -WorkingDirectory $projectDirectory -Environment $settings -PassThru -RedirectStandardOutput (Join-Path $root "$name.log") -RedirectStandardError (Join-Path $root "$name.err")
    $processes.Add($process)
}
function Until($check, $label) {
    Write-Host "Waiting: $label"
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(90)
    do {
        try { if (& $check) { return } } catch { }
        if (@($processes | Where-Object HasExited).Count -gt 0) { throw "Process exited: $root" }
        Start-Sleep -Milliseconds 500
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "Timeout: $label ($root)"
}
Import-Module Microsoft.PowerShell.Utility
$session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
function Api($method, $path, $body, $timeoutSec = 10) {
    $arguments = @{ Uri = $authority + $path; Method = $method; WebSession = $session; Headers = @{ 'X-Agentstration-Context' = '/instance' }; TimeoutSec = $timeoutSec }
    if ($null -ne $body) { $arguments.Body = ConvertTo-Json -InputObject $body -Depth 100 -Compress; $arguments.ContentType = 'application/json' }
    Invoke-RestMethod @arguments
}
Write-Host "Isolated smoke directory: $root"
try {
    $web = @{
        ASPNETCORE_URLS = $authority; Data__Directory = (Join-Path $root 'data'); AI__Provider = 'Deterministic'
        AGENTSTRATION_MASTER_KEY_FILE = $masterKey
        Agentstration__Bootstrap__Path = (Join-Path $repo 'deploy/bootstrap/profiles')
        Agentstration__Bootstrap__InitialBootstrapEnabled = 'true'; Agentstration__Bootstrap__InitialProfiles__0 = 'development'
        Agentstration__Bootstrap__Secrets__AdminPassword = $fixturePassword
        Agentstration__Bootstrap__Secrets__NantesPostgreSqlPassword = $(if ($PostgreSqlPassword) { [Net.NetworkCredential]::new('', $PostgreSqlPassword).Password } else { [Guid]::NewGuid().ToString('N') })
        Agentstration__InstanceId = 'nantes-smoke'
        Agentstration__AwpWorkerTrust__Enabled = 'true'; Agentstration__AwpWorkerTrust__InstanceId = 'nantes-smoke'
        Agentstration__AwpWorkerTrust__MaximumBodyBytes = '2097152'
        Agentstration__Aep__Enrollment__AutoEnrollmentLevel = $null
        Agentstration__Aep__SecretAccess__PublicBaseUrl = $authority
        'Agentstration__Extensions__Agentstration.Extensions.OpenApi__EnrollmentMode' = 'SharedKeyFile'
        'Agentstration__Extensions__Agentstration.Extensions.OpenApi__SharedKeyFile__Path' = $key
        'Agentstration__Extensions__agentstration.extensions.postgresql__EnrollmentMode' = 'SharedKeyFile'
        'Agentstration__Extensions__agentstration.extensions.postgresql__SharedKeyFile__Path' = $key
    }
    foreach ($family in @('Management', 'Flow', 'Work', 'Runtime')) { $web["Agentstration__${family}Api__BaseAddress"] = $authority }
    Start-App 'Agentstration.Web' $web web
    Until { (Invoke-WebRequest ($authority + '/health') -SkipHttpErrorCheck -TimeoutSec 2).StatusCode -eq 200 } 'Web health'
    Until { $null = Api POST '/api/auth/local/login' @{ userName = 'admin'; password = $fixturePassword; rememberMe = $false }; $true } 'Development bootstrap and login'
    foreach ($pair in @(@('Agentstration.Extensions.OpenApi', $openapiEndpoint, 'openapi'), @('Agentstration.Extensions.PostgreSql', $postgresEndpoint, 'postgres'))) {
        $settings = @{
            ASPNETCORE_URLS = $pair[1]; Aep__EnrollmentMode = 'SharedKeyFile'; Aep__SharedKeyFile__Path = $key
            Aep__SharedKeyFile__AuthorityUrl = $authority; Aep__SharedKeyFile__PublicEndpoint = $pair[1]
            Aep__SharedKeyFile__StateFile = (Join-Path $root ($pair[2] + '.instance')); Aep__SharedKeyFile__AllowInsecureHttp = 'true'
            Aep__SharedKeyFile__ClientId = 'nantes-smoke'
        }
        if ($pair[2] -eq 'openapi') { $settings.OpenApi__Enabled = 'true'; $settings.OpenApi__AllowedDomains__0 = 'data.nantesmetropole.fr' }
        else {
            $settings.PostgreSqlDocuments__AllowedClients__0 = 'nantes-smoke'
            $settings.PostgreSqlDocuments__ProvisionSchema = 'true'; $settings.PostgreSqlDocuments__AllowLoopbackWithoutTls = 'true'
        }
        Start-App $pair[0] $settings $pair[2]
    }
    $postgresId = 'agentstration.extensions.postgresql'
    $openApiId = 'Agentstration.Extensions.OpenApi'
    Until {
        $requests = Api GET '/api/aep/enrollments/'
        $script:postgresRequest = $requests | Where-Object { $_.definition.extensionId -ceq $postgresId -and $_.definition.state -eq 'pending' }
        $script:openApiRequest = $requests | Where-Object { $_.definition.extensionId -ceq $openApiId -and $_.definition.state -eq 'pending' }
        $postgresRequest -and $openApiRequest
    } 'Extension enrollment requests'
    function Apply-ExtensionProfile($request, $profileName, $release, [string[]] $expectedResources) {
        $null = Api POST "/api/aep/enrollments/$($request.metadata.name)/assign-enrollment-only" @{ scopeRef = '/instance' } 60
        Until {
            $script:enrolledCatalogue = Api POST '/api/bootstrap/aep-catalogue' @{
                extensionId = $request.definition.extensionId; instanceId = $request.definition.instanceId
            }
            $true
        } "Enrolled $profileName catalogue"
        $selected = $enrolledCatalogue.profiles | Where-Object {
            $_.enrolled.name -ceq $profileName -and $_.enrolled.catalogue.version -ceq $release -and $_.enrolled.version -ceq '1.0.0'
        }
        if (-not $selected -or @($selected).Count -ne 1) { throw "Expected one $profileName 1.0.0 in catalogue $release." }
        $summary = Api POST '/api/bootstrap/aep-profile' $selected
        $approval = @{
            profiles = @()
            composition = @{
                format = 'agentstration-bootstrap-composition-v1'; scope = 'instance'; unitRoots = @()
                profiles = @(@{ version = $summary.version; digest = $summary.digest; aep = $selected.enrolled })
            }
            declarativePlanOptions = @{ mode = 'explicit'; maximumEffects = $expectedResources.Count }
        }
        $preview = Api POST '/api/bootstrap/profiles/preview' $approval 30
        $creates = @($preview.declarativePlan.actions | Where-Object kind -EQ 'create' | ForEach-Object {
            $_.resource.kind + '/' + $_.resource.name
        })
        if (-not $preview.canApply -or $creates.Count -ne $expectedResources.Count -or
            @(Compare-Object $expectedResources $creates -CaseSensitive).Count -ne 0) {
            $issues = @($preview.declarativePlan.issues | ForEach-Object { $_.code })
            throw "Expected the plan to create the exact resources for $profileName. Issues: $($issues -join ', ')."
        }
        $approval.expectedDigest = $preview.digest
        $approval.requestId = [Guid]::NewGuid().ToString('D')
        $application = Api POST '/api/bootstrap/applications' $approval 30
        Until {
            $script:extensionApplication = Api GET "/api/bootstrap/applications/$($application.metadata.name)"
            $extensionApplication.definition.status -ne 'running'
        } "Applying $profileName"
        if ($extensionApplication.definition.status -ne 'succeeded') {
            $failedSteps = @($extensionApplication.definition.declarativeExecution.steps | Where-Object code | ForEach-Object { $_.code })
            throw "Application of $profileName failed: $($failedSteps -join ', ')."
        }
        $commits = @($extensionApplication.definition.declarativeExecution.steps | Where-Object { $_.state -eq 'committed' -and $_.receipt.revision.uid })
        if ($commits.Count -ne $expectedResources.Count) { throw "Missing committed receipts for $profileName." }
    }
    Apply-ExtensionProfile $postgresRequest 'postgresql-types' '1.0.0' @('ConnectedServiceType/postgresql', 'StorageType/postgresql.jsonb')
    Apply-ExtensionProfile $openApiRequest 'openapi-connected-service-types' '1.3.0' @(
        'Flow/openapi-operation-discovery', 'Flow/openapi-operation-acquisition', 'ConnectedServiceType/openapi', 'ConnectedServiceOperationType/openapi-operation'
    )
    $workerId = [Guid]::NewGuid().ToString('D')
    $null = Api POST '/api/awp/enrollment/announce' @{ workerId = $workerId; displayName = 'Nantes smoke'; protocolVersion = '1' }
    $pairing = Api POST "/api/identity/awp-workers/$workerId/pairing-code" @{}
    $codeFile = Join-Path $root 'worker.code'
    [IO.File]::WriteAllText($codeFile, $pairing.code)
    Start-App 'Agentstration.Runtime.Worker.MicrosoftAgentFramework' @{
        Agentstration__RuntimeWorker__AuthorityUrl = $authority; Agentstration__RuntimeWorker__WorkerId = $workerId
        Agentstration__RuntimeWorker__DisplayName = 'Nantes smoke'
        Agentstration__RuntimeWorker__InstanceId = 'nantes-smoke'; Agentstration__RuntimeWorker__AllowInsecureHttp = 'true'
        Agentstration__RuntimeWorker__CredentialStateFile = (Join-Path $root 'worker.json'); Agentstration__RuntimeWorker__PairingCodeFile = $codeFile
    } worker
    function Apply-Catalog {
        $preview = Api POST '/api/bootstrap/profiles/preview' @{ profiles = @('nantes-postgresql', 'nantes-alertes') }
        if (-not $preview.canApply) { throw ('Catalog preview invalid: ' + (($preview.resources | Where-Object disposition -EQ 'invalid' | ForEach-Object { $_.kind + '/' + $_.name + ': ' + $_.message }) -join '; ')) }
        $application = Api POST '/api/bootstrap/applications' @{ profiles = @('nantes-postgresql', 'nantes-alertes'); expectedDigest = $preview.digest; requestId = [Guid]::NewGuid().ToString('D') }
        $applicationId = $application.metadata.name
        Until {
            $script:catalogApplication = Api GET "/api/bootstrap/applications/$applicationId"
            $script:catalogApplication.definition.status -ne 'running'
        } 'Catalog application'
        if ($catalogApplication.definition.status -ne 'succeeded') {
            throw ('Catalog application failed: ' + (($catalogApplication.definition.resources | Where-Object disposition -EQ 'failed' | ForEach-Object { $_.kind + '/' + $_.name + ': ' + $_.failure.code }) -join '; '))
        }
    }
    Apply-Catalog
    Write-Host 'Applying the catalogue a second time to verify idempotence.'
    Apply-Catalog
    if (@($catalogApplication.definition.resources | Where-Object disposition -NE 'skip').Count -gt 0) { throw 'The second application created resources.' }
    Write-Host 'Both catalogue applications succeeded; every second-application resource was skipped.'
    if ($Acquire) {
        $sources = [ordered]@{ alertes = 'nantes-alertes'; actualites = 'nantes-actualites' }
        $acquisitionIds = @{}
        $publications = @{}
        foreach ($bindingName in $sources.Keys) {
            $sourceName = $sources[$bindingName]
            $run = Api POST "/api/datasources/$sourceName/acquisitions?scopeRef=/instance&namespace=default" @{dataSourceScopeRef='/instance'}
            $runName = $run.metadata.name
            Until { $script:completed = Api GET "/api/datasourceacquisitions/$runName`?namespace=default"; ([string]$script:completed.state) -in @('4','5','6','7','Succeeded','Failed','Cancelled','TimedOut') } "Acquisition $sourceName"
            if (([string]$completed.state) -notin @('4','Succeeded')) { throw "Acquisition failed: $($completed.errorCode)" }
            $publication = $completed.publication
            if ($publication.target.storage.storage.name -cne 'nantes-alertes-content' -or
                $publication.binding.type.type.name -cne 'local' -or -not $publication.key -or
                -not $publication.version -or -not $publication.sha256) {
                throw "Acquisition did not retain an exact local publication: $sourceName"
            }
            $acquisitionIds[$bindingName] = $runName
            $publications[$bindingName] = $publication
        }
        $run = Api POST '/api/projections/nantes-alertes/runs?scopeRef=/instance&namespace=default' @{acquisitionIds=$acquisitionIds;idempotencyKey=[Guid]::NewGuid().ToString('N')}
        $runName = $run.metadata.name
        Until { $script:completed = Api GET "/api/projection-runs/$runName`?namespace=default"; ([string]$script:completed.state) -in @('4','5','6','7','Succeeded','Failed','Cancelled','TimedOut') } 'Projection'
        if (([string]$completed.state) -notin @('4','Succeeded')) { throw "Projection failed: $($completed.errorCode)" }
        if (-not $completed.snapshotName) { throw "Projection did not publish a Snapshot: $runName" }
        $snapshotName = [Uri]::EscapeDataString($completed.snapshotName)
        $snapshot = (Api GET "/api/knowledgesnapshots/${snapshotName}?namespace=default").snapshot
        if ($snapshot.projectionId -cne $runName -or @($snapshot.projectionInputs).Count -ne $sources.Count) {
            throw "Snapshot does not record both inputs for Projection: $runName"
        }
        foreach ($bindingName in $sources.Keys) {
            $inputs = @($snapshot.projectionInputs | Where-Object bindingName -CEQ $bindingName)
            $publication = $publications[$bindingName]
            if ($inputs.Count -ne 1 -or $inputs[0].dataSourceName -cne $sources[$bindingName] -or
                $inputs[0].acquisitionId -cne $acquisitionIds[$bindingName] -or
                $inputs[0].storageInput.storage.storageUid -cne $publication.target.storage.storageUid -or
                $inputs[0].storageInput.key -cne $publication.key -or
                $inputs[0].storageInput.version -cne $publication.version -or
                $inputs[0].storageInput.sha256 -cne $publication.sha256) {
                throw "Snapshot input does not match the retained acquisition and publication: $bindingName"
            }
        }
        Write-Host "Both live acquisitions and their exact local publications are recorded in Snapshot $($snapshot.metadata.name)."
    }
    # Exercise PR #1218 using the full, unmodified RSS query and local publication.
    $run = Api POST '/api/datasources/nantes-actualites/acquisitions?scopeRef=/instance&namespace=default' @{ dataSourceScopeRef = '/instance' }
    $runName = $run.metadata.name
    Until {
        $script:rssRun = Api GET "/api/datasourceacquisitions/$runName`?namespace=default"
        ([string] $script:rssRun.state) -in @('4', '5', '6', '7', 'Succeeded', 'Failed', 'Cancelled', 'TimedOut')
    } 'RSS acquisition'
    if (([string] $rssRun.state) -notin @('4', 'Succeeded')) { throw "RSS acquisition failed: $($rssRun.errorCode)" }
    if ($null -eq $rssRun.publication) { throw 'RSS acquisition has no retained publication.' }
    Write-Host 'RSS acquisition and retained local publication succeeded.'

    # Reapplication retains operator edits; it never reconciles an existing resource.
    $source = Api GET '/api/projections/nantes-alertes?scopeRef=/instance&namespace=default'
    $source.definition.displayName = 'Operator edited this resource'
    $null = Invoke-RestMethod -Uri ($authority + '/api/projections/nantes-alertes?scopeRef=/instance&namespace=default') -Method Put -WebSession $session -Headers @{
        'X-Agentstration-Context'='/instance'; 'If-Match'=$source.eTag
    } -ContentType 'application/json' -Body (ConvertTo-Json $source.definition -Depth 100)
    Apply-Catalog
    $retained = Api GET '/api/projections/nantes-alertes?scopeRef=/instance&namespace=default'
    if ($retained.definition.displayName -ne 'Operator edited this resource') { throw 'Catalogue application overwrote an operator edit.' }
    if ($BrowserSmokeScript) {
        $browser = Start-Process -FilePath (Get-Command node).Source -ArgumentList @($BrowserSmokeScript) -Environment @{
            NANTES_SMOKE_AUTHORITY=$authority; NANTES_SMOKE_PASSWORD=$fixturePassword; NANTES_SMOKE_OUTPUT=$root
        } -PassThru -RedirectStandardOutput (Join-Path $root 'browser.log') -RedirectStandardError (Join-Path $root 'browser.err')
        $processes.Add($browser)
        if (-not $browser.WaitForExit(120000)) { throw 'Browser smoke timed out.' }
        if ($browser.ExitCode -ne 0) { throw "Browser smoke failed: $root/browser.err" }
        Write-Host 'Desktop and mobile Console smoke passed.'
    }
    Write-Host 'SMOKE PASSED: catalogue application, discoveries, exact references, idempotence, live RSS and retained operator edit.'
}
catch {
    Write-Host $_.ScriptStackTrace
    throw
}
finally {
    foreach ($process in $processes) { if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() } }
}
