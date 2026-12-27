$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$classifier = Join-Path $PSScriptRoot '../classify-changes.ps1'
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('extension-ci-' + [guid]::NewGuid())
$script:assertions = 0
function Require($Condition, [string] $Message) {
    $script:assertions++
    if (-not $Condition) { throw $Message }
}
function Write-Catalogue($Entry) {
    foreach ($field in @('project', 'testProject', 'versionFile', 'dockerfile')) {
        $path = Join-Path $temporary $Entry[$field]
        New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
        Set-Content -LiteralPath $path -Value 'offline classifier fixture'
    }
    if ($Entry.testProject.EndsWith('.slnx')) {
        $solution = Join-Path $root $Entry.testProject
        Copy-Item -LiteralPath $solution -Destination (Join-Path $temporary $Entry.testProject) -Force
        foreach ($member in ([xml](Get-Content -LiteralPath $solution -Raw)).SelectNodes('//Project')) {
            $path = Join-Path $temporary "tests/$($member.GetAttribute('Path'))"
            New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
            Set-Content -LiteralPath $path -Value 'offline classifier fixture'
        }
    }
    $path = Join-Path $temporary "deploy/images/extensions/$($Entry.id).json"
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $Entry | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $path
}
function Get-FixtureSelection([string[]] $Changed) {
    & $classifier -Paths $Changed -RepositoryRoot $temporary
}
function Isolated([string[]] $Changed, [string[]] $Expected) {
    $selection = Get-FixtureSelection $Changed
    Require (-not ($selection.dotnet -or $selection.aep -or $selection.container -or $selection.storage)) "Unexpected product validation: $Changed"
    Require (($selection.imageIds -join ',') -ceq ($Expected -join ',')) "Wrong image selection for ${Changed}: $($selection.imageIds -join ',')"
    Require ($selection.extensionImages -eq ($Expected.Count -gt 0)) "Image result gate lost selection: $Changed"
}
# Check real production inputs separately from the synthetic ownership fixtures.
# Follow direct, literal project references and linked files only. MSBuild still
# owns expansion of conditions, properties and globs.
$selections = @{}
foreach ($file in Get-ChildItem (Join-Path $root 'deploy/images/*/*.json') -File) {
    $image = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push((Join-Path $root $image.project))
    $seen = [Collections.Generic.HashSet[string]]::new()
    while ($pending.Count) {
        $path = $pending.Pop()
        if (-not $seen.Add($path)) { continue }
        $relative = [IO.Path]::GetRelativePath($root, $path).Replace('\', '/')
        if (-not $selections.ContainsKey($relative)) {
            $selections[$relative] = (& $classifier -Paths @($relative) -RepositoryRoot $root).imageIds
        }
        Require ($image.id -cin $selections[$relative]) "Missing OCI validation for $($image.id) on $relative"
        if ($path -notlike '*.csproj') { continue }
        $project = [xml](Get-Content -LiteralPath $path -Raw)
        foreach ($node in $project.SelectNodes('//ProjectReference[@Include] | //Compile[@Include]')) {
            $include = $node.GetAttribute('Include')
            if ($include -match '[$*?;]') { continue }
            $inputPath = [IO.Path]::GetFullPath($include.Replace('\', '/'), [IO.Path]::GetDirectoryName($path))
            if ([IO.File]::Exists($inputPath)) { $pending.Push($inputPath) }
        }
    }
}
try {
    $catalogues = @(Get-ChildItem (Join-Path $root 'deploy/images/extensions') -File -Filter '*.json' | Sort-Object Name)
    foreach ($file in $catalogues) {
        $entry = Get-Content $file.FullName -Raw | ConvertFrom-Json -AsHashtable
        Write-Catalogue $entry
        Isolated @($entry.project, 'docs/contributing/testing.md') @($entry.id)
        Isolated @($entry.versionFile) @($entry.id)
        Isolated @("deploy/images/extensions/$($entry.id).json") @($entry.id)
        $projectName = [IO.Path]::GetFileNameWithoutExtension($entry.project)
        if ($entry.testProject.EndsWith('.slnx')) {
            Isolated @($entry.testProject) @($entry.id)
            foreach ($suite in @("$projectName.Tests", "$projectName.Integration.Tests")) {
                Isolated @("tests/$suite/$suite.csproj") @($entry.id)
                Isolated @("tests/$suite/NewContractTests.cs") @($entry.id)
            }
        }
        elseif ([IO.Path]::GetFileNameWithoutExtension($entry.testProject) -eq "$projectName.Tests") {
            Isolated @($entry.testProject) @($entry.id)
            Isolated @("$($entry.testProject.Substring(0, $entry.testProject.LastIndexOf('/')))/OwnedTests.cs") @($entry.id)
        }
        elseif ($entry.ContainsKey('ci')) {
            foreach ($path in $entry.ci.testPaths) { Isolated @($path) @($entry.id) }
        }
    }
    $utilitySolution = Join-Path $temporary 'tests/Agentstration.Extensions.Utilities.slnx'
    $original = Get-Content -LiteralPath $utilitySolution -Raw
    try {
        # An image suite must never claim or execute tests belonging to a consumer.
        Set-Content -LiteralPath $utilitySolution -Value ($original.Replace('Agentstration.Extensions.Utilities.Integration.Tests', 'Agentstration.Api.Tests'))
        $rejected = $false
        try { Get-FixtureSelection @('tests/Agentstration.Api.Tests/ConsumerTests.cs') | Out-Null }
        catch { $rejected = $_.Exception.Message -like '*must own both family test projects*' }
        Require $rejected 'An image suite accepted an unrelated test project.'
    }
    finally { Set-Content -LiteralPath $utilitySolution -Value $original }
    # New extensions are discovered without changing the central classifier or committing catalogues.
    $synthetic = [ordered]@{
        openapi = 'OpenApi'; postgresql = 'PostgreSql'; ollama = 'Ollama'; 'llama-cpp' = 'LlamaCpp'
        opendal = 'OpenDal'; git = 'Git'; utilities = 'Utilities'; crawl4ai = 'Crawl4AI'; localai = 'LocalAI'
    }
    foreach ($id in $synthetic.Keys) {
        if (Test-Path (Join-Path $temporary "deploy/images/extensions/$id.json")) { continue }
        $name = "Agentstration.Extensions.$($synthetic[$id])"
        $entry = @{
            schemaVersion = 1; id = $id; project = "src/extensions/$name/$name.csproj"
            testProject = "tests/$name.Tests/$name.Tests.csproj"
            versionFile = "src/extensions/$name/version.txt"; dockerfile = 'Dockerfile.extension'
        }
        Write-Catalogue $entry
        foreach ($path in @($entry.project, "$($entry.project.Substring(0, $entry.project.LastIndexOf('/')))/Program.cs",
                $entry.testProject, "tests/$name.Tests/ManifestTests.cs", $entry.versionFile,
                "deploy/images/extensions/$id.json", "scripts/packaging/test_$($id.Replace('-', '_'))_image.py")) {
            Isolated @($path, 'docs/contributing/image-packaging.md') @($id)
        }
    }
    # Multiple catalogued extensions may own distinct or overlapping files in one test project.
    $sharedProject = 'tests/SharedProviders.Tests/SharedProviders.Tests.csproj'
    $sharedEntries = @{}
    foreach ($name in @('Alpha', 'Beta', 'Gamma')) {
        $id = $name.ToLowerInvariant()
        $ownedTests = @("tests/SharedProviders.Tests/${name}Tests.cs")
        if ($id -ne 'gamma') { $ownedTests += 'tests/SharedProviders.Tests/CoOwnedTests.cs' }
        $entry = @{
            schemaVersion = 1; id = $id; project = "src/extensions/Agentstration.Extensions.$name/Agentstration.Extensions.$name.csproj"
            testProject = $sharedProject; versionFile = "src/extensions/Agentstration.Extensions.$name/version.txt"
            dockerfile = 'Dockerfile.extension'; ci = @{ testPaths = $ownedTests }
        }
        Write-Catalogue $entry
        $sharedEntries[$id] = $entry
    }
    foreach ($name in @('Alpha', 'Beta', 'Gamma')) {
        Isolated @("tests/SharedProviders.Tests/${name}Tests.cs") @($name.ToLowerInvariant())
    }
    Isolated @('tests/SharedProviders.Tests/AlphaTests.cs', 'tests/SharedProviders.Tests/GammaTests.cs') @('alpha', 'gamma')
    Isolated @('tests/SharedProviders.Tests/CoOwnedTests.cs') @('alpha', 'beta')
    foreach ($path in @($sharedProject, 'tests/SharedProviders.Tests/SharedFixture.cs', 'tests/SharedProviders.Tests/UnclaimedDeletedTests.cs')) {
        $selection = Get-FixtureSelection @($path)
        Require $selection.dotnet "Shared or unclaimed test inputs must retain product validation: $path"
        Require (($selection.imageIds -join ',') -ceq 'alpha,beta,gamma') "Shared test inputs must validate every dependent image: $path"
    }
    # Explicit shared dependencies still select an image when another extension owns the file.
    $sharedEntries.beta.ci.sharedPaths = @('tests/SharedProviders.Tests/AlphaTests.cs')
    Write-Catalogue $sharedEntries.beta
    Isolated @('tests/SharedProviders.Tests/AlphaTests.cs') @('alpha', 'beta')
    $sharedEntries.beta.ci.Remove('sharedPaths')
    Write-Catalogue $sharedEntries.beta
    $selection = Get-FixtureSelection @('tests/SharedProviders.Tests/AlphaTests.cs', 'src/Agentstration.Web/Program.cs')
    Require ($selection.dotnet -and $selection.container) 'Mixed product inputs must retain transverse validation.'
    Require (($selection.imageIds -join ',') -ceq 'alpha,server') 'Mixed product inputs must retain their selected images.'
    $all = @(Get-ChildItem (Join-Path $temporary 'deploy/images/extensions') -File -Filter '*.json' | Sort-Object Name | ForEach-Object { $_.BaseName })
    foreach ($path in @('scripts/ci/extensions/classify-changes.ps1', 'scripts/ci/extensions/test-classify-changes.ps1', 'scripts/ci/extensions/new-helper.ps1')) {
        Isolated @($path) $all
    }
    foreach ($path in @('scripts/packaging/enrollment_smoke.py', 'scripts/packaging/test_enrollment_smoke.py', 'scripts/packaging/aep-extension.smoke.compose.yml')) {
        Isolated @($path) $all
    }
    foreach ($path in @('scripts/packaging/images.py', 'scripts/packaging/test_images.py', 'scripts/packaging/smoke.py',
            'LICENSE', 'NOTICE', 'Dockerfile.extension', 'scripts/packaging/new-common-helper.py', '.github/workflows/oci-images.yml', '.github/workflows/validate-oci-image.yml')) {
        Isolated @($path) @($all + @('maf-worker', 'server'))
    }
    foreach ($path in @('global.json', 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props',
            'scripts/ci/classify-changes.ps1', 'scripts/ci/test-ci-contracts.ps1', '.github/workflows/ci.yml', '.github/actions/restore-linux-build/action.yml')) {
        $selection = Get-FixtureSelection @($path)
        Require ($selection.dotnet -and $selection.aep -and $selection.container -and $selection.storage) "Global input lost transverse checks: $path"
        Require (($selection.imageIds -join ',') -ceq (($all + @('maf-worker', 'server')) -join ',')) "Global input lost images: $path"
    }
    foreach ($path in @('aep/src/Agentstration.Aep.Abstractions/AepProtocol.cs', 'aep/src/Agentstration.Aep.Client/AepClient.cs',
            'aep/src/Agentstration.Aep.MicrosoftExtensionsAI/AepChatClient.cs', 'aep/Directory.Packages.props')) {
        $selection = Get-FixtureSelection @($path)
        Require ($selection.dotnet -and $selection.aep) "Shared AEP lost product/protocol checks: $path"
        if ($path.StartsWith('aep/src/')) { Require $selection.container "Shared AEP lost container checks: $path" }
        Require (($selection.imageIds -join ',') -ceq (($all + @('maf-worker', 'server')) -join ',')) "Shared AEP lost affected images: $path"
    }
    $selection = Get-FixtureSelection @('aep/src/Agentstration.Aep.AspNetCore/Server.cs')
    Require (($selection.imageIds -join ',') -ceq (($all + @('server')) -join ',')) 'Server-side AEP must not select the Worker.'
    $selection = Get-FixtureSelection @('src/ApiModuleGlobalUsings.cs')
    Require ($selection.dotnet -and $selection.container -and ($selection.imageIds -join ',') -ceq 'server') 'The shared API source must select the server.'
    # Exercise the real catalogues before substituting the synthetic native protocol below.
    $selection = Get-FixtureSelection @('asc/src/Agentstration.Asc.Abstractions/AscContracts.cs')
    Require ($selection.dotnet -and ($selection.imageIds -join ',') -ceq 'hindsight,opendal,postgresql,server') 'Shared ASC abstractions must select their dependent images and product validation.'
    foreach ($path in @('asc/src/Agentstration.Asc.Aep/Agentstration.Asc.Aep.csproj', 'asc/src/Agentstration.Asc.Server/AscMcpServer.cs')) {
        $selection = Get-FixtureSelection @($path)
        Require ($selection.dotnet -and ($selection.imageIds -join ',') -ceq 'hindsight,opendal,postgresql') "Shared ASC adapters must retain dependent extensions and product validation: $path"
    }
    foreach ($path in @('asc/src/Agentstration.Asc.Xml/XmlInput.cs', 'asc/Directory.Build.props', 'asc/Directory.Packages.props')) {
        $selection = Get-FixtureSelection @($path)
        Require ($selection.dotnet -and ($selection.imageIds -join ',') -ceq 'hindsight,opendal,postgresql,maf-worker,server') "The XML SDK and its build settings must select all affected images: $path"
    }
    foreach ($path in @('src/Agentstration.Http.Diagnostics/BodyCapture.cs', 'src/Agentstration.Identity.Contracts/IdentityResources.cs',
            'json-schema-to-edm/src/Agentstration.JsonSchemaToEdm/ConversionContracts.cs', 'json-schema-to-edm/Directory.Build.props',
            'src/Agentstration.Stores/Agentstration.Stores.csproj', 'src/Agentstration.Storage.Contracts/Agentstration.Storage.Contracts.csproj')) {
        $selection = Get-FixtureSelection @($path)
        Require ($selection.dotnet -and ($selection.imageIds -join ',') -ceq 'maf-worker,server') "Shared Worker dependencies lost image or product validation: $path"
    }
    foreach ($path in @('src/Agentstration.Web/Program.cs', 'src/Agentstration.Extensions.Contracts/Contracts.cs', 'src/extensions/Unknown/Program.cs')) {
        $selection = Get-FixtureSelection @('src/extensions/Agentstration.Extensions.OpenApi/Program.cs', $path)
        Require ($selection.dotnet -and $selection.container -and 'openapi' -in $selection.imageIds) "Mixed/unknown paths lost checks: $path"
    }
    # The PostgreSQL AEP document provider is independent from server relational storage.
    Isolated @('src/extensions/Agentstration.Extensions.PostgreSql/Program.cs') @('postgresql')
    $selection = Get-FixtureSelection @('src/Agentstration.Management.Storage.PostgreSql/Migration.cs')
    Require ($selection.dotnet -and $selection.storage -and $selection.container) 'Server PostgreSQL lost product validation.'
    foreach ($path in @('tests/Agentstration.ModelProviders.Integration.Tests/ProviderFixture.cs', 'tests/Agentstration.ModelProviders.Tests/Agentstration.ModelProviders.Tests.csproj', 'tests/AepEnrollmentTestFixture.cs', 'tests/OllamaInferenceTestFixture.cs')) {
        $selection = Get-FixtureSelection @($path)
        Require ($selection.dotnet -and 'foundry' -notin $selection.imageIds) "Product fixtures must retain product checks without the isolated Foundry dependency: $path"
    }
    foreach ($path in @('tests/Agentstration.Extensions.Foundry.Tests/Agentstration.Extensions.Foundry.Tests.csproj',
            'tests/Agentstration.Extensions.Foundry.Tests/FoundryProviderTests.cs', 'tests/Agentstration.Extensions.Foundry.Integration.Tests/FoundryLiveTests.cs',
            'tests/Agentstration.Extensions.Foundry.Tests/FoundryChatTests.cs', 'tests/Agentstration.Extensions.Foundry.Tests/FoundryStreamingTests.cs')) {
        Isolated @($path) @('foundry')
    }
    Isolated @('tests/Agentstration.Extensions.Foundry.Tests/FoundryChatTests.cs', 'tests/Agentstration.Extensions.OpenApi.Tests/ManifestTests.cs') @('foundry', 'openapi')
    Isolated @('tests/Agentstration.Extensions.Utilities.Integration.Tests/UtilitiesExtensionTests.cs') @('utilities')
    Isolated @('tests/Agentstration.Extensions.Utilities.Integration.Tests/UtilitiesExtensionTests.cs', 'tests/Agentstration.Extensions.Foundry.Tests/FoundryChatTests.cs') @('foundry', 'utilities')
    $selection = Get-FixtureSelection @('tests/Agentstration.Extensions.Utilities.Integration.Tests/UtilitiesExtensionTests.cs', 'tests/Agentstration.Api.Tests/McpToolCatalogTests.cs')
    Require ($selection.dotnet -and ($selection.imageIds -join ',') -eq 'utilities,server') 'Utilities consumer scenarios must retain product checks alongside the dedicated extension tests.'
    $selection = Get-FixtureSelection @('tests/Agentstration.Extensions.Utilities.Integration.Tests/UtilitiesExtensionTests.cs', 'src/Agentstration.Web/Program.cs')
    Require ($selection.dotnet -and $selection.container -and ($selection.imageIds -join ',') -eq 'utilities,server') 'A product entry point must retain transverse checks alongside Utilities tests.'
    $selection = Get-FixtureSelection @('tests/Agentstration.Extensions.Foundry.Tests/FoundryChatTests.cs', 'src/Agentstration.ModelProviders/AepModelProvider.cs')
    Require ($selection.dotnet -and $selection.container -and ($selection.imageIds -join ',') -eq 'foundry,maf-worker,server') 'Mixed extension tests and consumer inputs must retain transverse checks.'
    Isolated @('.github/workflows/resource-plan-ux.yml') @()
    Isolated @('src/extensions/Agentstration.Extensions.OpenApi/Program.cs', '.github/workflows/resource-plan-ux.yml') @('openapi')
    # Extension-owned native assets and dedicated packaging workflows are explicit metadata.
    $nativePath = Join-Path $temporary 'deploy/images/extensions/opendal.json'
    $native = Get-Content $nativePath -Raw | ConvertFrom-Json -AsHashtable
    $native.dockerfile = 'deploy/opendal/Dockerfile'
    # Keep the synthetic protocol dependency separate from real catalogue dependencies.
    $native.ci = @{ sharedPaths = @('classifier-fixtures/native-protocol/**', 'asp/**'); additionalPaths = @('deploy/opendal/**', 'scripts/packaging/opendal_smoke.py', '.github/workflows/opendal-packaging.yml') }
    Write-Catalogue $native
    foreach ($path in @('deploy/opendal/Dockerfile', 'deploy/opendal/native/licenses/LICENSE', 'scripts/packaging/opendal_smoke.py', '.github/workflows/opendal-packaging.yml')) {
        Isolated @($path) @('opendal')
    }
    $selection = Get-FixtureSelection @('classifier-fixtures/native-protocol/Contracts.cs')
    Require ($selection.dotnet -and ($selection.imageIds -join ',') -eq 'opendal') 'Shared native protocol changes must retain product and dependent-image checks.'
    # Deletions and renames use both paths; an absent catalogue never becomes an exemption.
    Remove-Item (Join-Path $temporary 'deploy/images/extensions/ollama.json')
    $remaining = @($all | Where-Object { $_ -ne 'ollama' })
    $selection = Get-FixtureSelection @('deploy/images/extensions/ollama.json')
    Require ($selection.dotnet -and $selection.container) 'Removed catalogue skipped product checks.'
    Require (($selection.imageIds -join ',') -ceq ($remaining -join ',')) 'Removed catalogue must validate remaining extensions.'
    $selection = Get-FixtureSelection @('src/extensions/Agentstration.Extensions.OpenApi/Old.cs', 'src/Agentstration.Web/New.cs')
    Require ($selection.dotnet -and $selection.container -and 'openapi' -in $selection.imageIds) 'Rename across ownership lost checks.'
    $selection = Get-FixtureSelection @('src/extensions/Agentstration.Extensions.Ollama/Program.cs')
    Require ($selection.dotnet -and $selection.container) 'Uncatalogued extension source skipped validation.'
    $manual = & $classifier -RepositoryRoot $temporary -RunEverything
    Require ($manual.dotnet -and $manual.aep -and $manual.container -and $manual.storage) 'Manual run lost transverse checks.'
    Require (($manual.imageIds -join ',') -ceq (($remaining + @('maf-worker', 'server')) -join ',')) 'Manual run lost images.'
    $validBase = @{
        schemaVersion = 1; id = 'broken'; project = 'src/extensions/Agentstration.Extensions.Fixture/Agentstration.Extensions.Fixture.csproj'
        testProject = 'tests/Agentstration.Extensions.Fixture.Tests/Agentstration.Extensions.Fixture.Tests.csproj'
        versionFile = 'src/extensions/Agentstration.Extensions.Fixture/version.txt'; dockerfile = 'Dockerfile.extension'
    }
    Write-Catalogue $validBase
    Isolated @($validBase.project) @('broken')
    $invalidPath = Join-Path $temporary 'deploy/images/extensions/broken.json'
    Set-Content (Join-Path $temporary 'Dockerfile.worker') 'offline unrelated recipe'
    foreach ($mutation in @(
        @{ schemaVersion = 2 }, @{ schemaVersion = $true }, @{ schemaVersion = '1' }, @{ id = 'mismatched' }, @{ kind = 'awp-worker' },
        @{ project = 'src/Agentstration.Web/Agentstration.Web.csproj' }, @{ versionFile = '../outside' },
        @{ dockerfile = 'Dockerfile.worker' }, @{ ci = @{ testPaths = 'not-an-array' } }, @{ ci = @{ testPaths = @('tests/Other.Tests/**') } },
        @{ testProject = 'tests/Agentstration.ModelProviders.Tests/Agentstration.ModelProviders.Tests.csproj'; ci = @{ testPaths = @('tests/Agentstration.ModelProviders.Tests/*') } }, @{ ci = @{ additionalPaths = @('src/Agentstration.Web/**') } }
    )) {
        $invalid = $validBase.Clone()
        foreach ($key in $mutation.Keys) { $invalid[$key] = $mutation[$key] }
        $invalid | ConvertTo-Json -Depth 10 | Set-Content $invalidPath
        $failed = $false
        try { Get-FixtureSelection @('docs/README.md') | Out-Null } catch { $failed = $true }
        Require $failed 'Malformed catalogue must fail classification, not silently skip validation.'
        Remove-Item $invalidPath
    }
    Write-Host "Extension catalogue classification contracts passed ($script:assertions assertions)."
}
finally {
    if (Test-Path $temporary) { Remove-Item $temporary -Recurse -Force }
}
