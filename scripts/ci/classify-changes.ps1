[CmdletBinding()]
param(
    [string[]] $Paths = @(),
    [switch] $RunEverything,
    [string] $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
)
$ErrorActionPreference = 'Stop'
$documentation = '^(docs/|README\.md$|CONTRIBUTING\.md$|CODE_OF_CONDUCT\.md$|SECURITY\.md$|NOTICE$|LICENSE$|\.github/(CODEOWNERS$|ISSUE_TEMPLATE/|pull_request_template\.md$|rulesets/|workflows/(documentation|publish-documentation)\.yml$))'
$shared = '^(global\.json$|Directory\.(Build|Packages)\.(props|targets)$|\.github/workflows/ci\.yml$|\.github/actions/restore-linux-build/|scripts/ci/(?!extensions/))'
# Extension ownership is derived from implemented catalogues, not a provider list.
$extensionSelection = & (Join-Path $PSScriptRoot 'extensions/classify-changes.ps1') -Paths $Paths `
    -RepositoryRoot $RepositoryRoot -RunEverything:($RunEverything.IsPresent -or @($Paths | Where-Object { $_ -match $shared }).Count -gt 0)
$imageTooling = '^(deploy/images/(workers/maf-worker|applications/server)\.json$|scripts/(packaging|preview)/|deploy/preview/|deploy/profiles/|Dockerfile\.extension$|\.github/workflows/(oci-images|validate-oci-image|preview-environment|preview-azure-validation|preview-azure-environment|preview-on-demand)\.yml$)'
$commonImages = '^(LICENSE$|NOTICE$|scripts/packaging/(images|test_images|smoke)\.py$|Dockerfile\.extension$|\.github/workflows/(oci-images|validate-oci-image)\.yml$|\.dockerignore$)'
# This dedicated workflow validates its own edits; it does not change product inputs.
$specializedWorkflow = '^\.github/workflows/resource-plan-ux\.yml$'
# Production libraries shared by the Worker and server. Keep server-only hosts and storage providers separate.
$workerLibraries = @(
    'Agents|ConnectedServices\.Contracts|Extensions\.Contracts|Flows(\.Application|\.Storage\.Abstractions)?'
    'Functions(\.Abstractions|\.Contracts)?|Http\.Diagnostics|Identity\.Contracts|ModelProviders|Models|Parameters'
    'ResourceGraph\.Contracts|ResourceManagement(\.Contracts)?|Resources|Schemas(\.Contracts)?'
    'Secrets(\.Abstractions)?|Security\.Contracts|Sources\.Contracts|Storage\.Contracts|Stores|Tools'
) -join '|'
$workerDependencies = "^(src/Agentstration\.($workerLibraries)/|aep/src/Agentstration\.Aep\.(Abstractions|Client|MicrosoftExtensionsAI)/|json-schema-to-edm/src/|asc/src/Agentstration\.Asc\.Xml/|(aep|asc|json-schema-to-edm)/Directory\.(Build|Packages)\.(props|targets)$)"
$serverDependencies = '^src/ApiModuleGlobalUsings\.cs$|^asc/src/Agentstration\.Asc\.(Abstractions|Client|OData)/'
$workerImages = "$workerDependencies|^(src/Agentstration\.Runtime\.(Worker\.MicrosoftAgentFramework|MicrosoftAgentFramework|Abstractions|Core|Api)/|src/Agentstration\.Identity[^/]*/[^/]*Awp|awp/|tests/Agentstration\.(Runtime(\.Integration)?|Awp)\.Tests/|tests/Agentstration\.Runtime\.Worker\.MicrosoftAgentFramework\.slnx$|tests/RuntimeTestFixtures/|Dockerfile\.worker$|deploy/images/workers/maf-worker\.json$|scripts/packaging/(worker_smoke|test_worker_smoke)\.py$|scripts/packaging/maf-worker\.smoke\.compose\.yml$)"
$serverImages = "$serverDependencies|^(src/Agentstration\.|aep/|awp/|Dockerfile$|deploy/images/applications/server\.json$|deploy/preview/|deploy/profiles/|deploy/bootstrap/|scripts/preview/|\.github/workflows/(preview-environment|preview-azure-validation|preview-azure-environment|preview-on-demand)\.yml$|tests/Agentstration\.(Api|Web)[./])|$workerImages"
$imageIds = @($extensionSelection.imageIds)
if ($RunEverything.IsPresent -or $extensionSelection.sharedPackaging -or @($Paths | Where-Object { $_ -match "$workerImages|^src/Agentstration\.SystemGraph\.Contracts/|$commonImages|$shared" }).Count -gt 0) { $imageIds += 'maf-worker' }
if ($RunEverything.IsPresent -or $extensionSelection.sharedPackaging -or @($Paths | Where-Object { $_ -match "$serverImages|$commonImages|$shared" }).Count -gt 0) { $imageIds += 'server' }
$productPaths = @($Paths | Where-Object {
    $_ -match $shared -or ($_ -notmatch $documentation -and $_ -notmatch $imageTooling -and
        $_ -notmatch $specializedWorkflow -and $_ -cnotin $extensionSelection.ownedPaths)
})
[pscustomobject]@{
    dotnet = $RunEverything.IsPresent -or $productPaths.Count -gt 0
    aep = $RunEverything.IsPresent -or @($Paths | Where-Object { $_ -match "^(aep/)|$shared" }).Count -gt 0
    container = $RunEverything.IsPresent -or @($productPaths | Where-Object { $_ -match "^(src/|aep/src/|deploy/|Dockerfile$|\.dockerignore$|Agentstration\.slnx$)|$shared" }).Count -gt 0
    extensionImages = $imageIds.Count -gt 0
    imageIds = @($imageIds)
    # Include provider implementations as well as their application/composition inputs.
    storage = $RunEverything.IsPresent -or @($productPaths | Where-Object { $_ -match "^(src/Agentstration\.(Application|Flow|Infrastructure|Management|ResourceManagement|ResourcePlanning|Runtime|Security|Web|Work)|src/(extensions/)?Agentstration\.[^/]*PostgreSql/|tests/Agentstration\.(Application|Performance|Web)\.Tests/|Agentstration\.Tests\.Performance\.slnx$|\.github/workflows/storage-performance\.yml$)|$shared" }).Count -gt 0
}
