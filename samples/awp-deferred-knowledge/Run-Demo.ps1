param(
    [string] $OllamaModel = 'qwen3.5:4b',
    [switch] $Offline
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$project = Join-Path $root 'tests/Agentstration.Api.DataSources.Tests/Agentstration.Api.DataSources.Tests.csproj'
$cases = if ($Offline) {
    'FullyQualifiedName~DeferredKnowledgePublishes|FullyQualifiedName~DeferredKnowledgeResumesAfterAuthorityRestart'
}
else {
    'FullyQualifiedName~DeferredKnowledgeWithLocalOllama'
}
$previousModel = $env:AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL
try {
    if (!$Offline) { $env:AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL = $OllamaModel }
    dotnet build $project --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Deferred Knowledge validation build failed.' }
    $assembly = Join-Path (Split-Path -Parent $project) 'bin/Release/net10.0/Agentstration.Api.DataSources.Tests.dll'
    dotnet $assembly --filter $cases --minimum-expected-tests 1 --output Detailed --show-stdout All
    if ($LASTEXITCODE -ne 0) { throw 'Deferred Knowledge validation failed.' }
}
finally {
    $env:AGENTSTRATION_TEST_DEFERRED_OLLAMA_MODEL = $previousModel
}
