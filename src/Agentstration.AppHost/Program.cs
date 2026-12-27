using Agentstration.AppHost;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
{
    Args = args,
    DeveloperCertificateDefaultHttpsTerminationEnabled = false
});
var worktreeRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));
var lanEnabled = bool.Parse(builder.Configuration["Agentstration:Lan:Enabled"] ?? "false");
var lanHost = builder.Configuration["Agentstration:Lan:Host"] ?? Environment.MachineName;
if (lanEnabled && Uri.CheckHostName(lanHost) == UriHostNameType.Unknown)
{
    throw new InvalidOperationException("Agentstration:Lan:Host must be a host name or IP address without a scheme, port or path.");
}
var slot = builder.Configuration["Agentstration:Slot"] ?? "main";
var dynamicApplicationPorts = bool.TryParse(
    builder.Configuration["Agentstration:DynamicApplicationPorts"],
    out var configuredDynamicApplicationPorts)
    && configuredDynamicApplicationPorts;
var instanceId = DevelopmentInstanceIdentity.Resolve(
    builder.Configuration["Agentstration:InstanceId"],
    worktreeRoot);
var storageProvider = builder.Configuration["Agentstration:Storage:Provider"] ?? "Sqlite";
if (!string.Equals(storageProvider, "Sqlite", StringComparison.OrdinalIgnoreCase)
    && !string.Equals(storageProvider, "PostgreSql", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("Agentstration:Storage:Provider must be either 'Sqlite' or 'PostgreSql'.");
}
if (!System.Text.RegularExpressions.Regex.IsMatch(slot, "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$"))
{
    throw new InvalidOperationException("Agentstration:Slot must contain only lowercase letters, digits, and internal hyphens (maximum 63 characters).");
}
var aepEnrollmentMode = builder.Configuration["Agentstration:Aep:EnrollmentMode"] ?? "SharedKeyFile";
var usePairingCode = string.Equals(aepEnrollmentMode, "PairingCode", StringComparison.OrdinalIgnoreCase);
if (!usePairingCode && !string.Equals(aepEnrollmentMode, "SharedKeyFile", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("Agentstration:Aep:EnrollmentMode must be either 'PairingCode' or 'SharedKeyFile'.");
}

var defaultSlotDataPath = Path.Combine(worktreeRoot, ".agentstration", "slots", slot);
var slotDataPath = Path.GetFullPath(builder.Configuration["Agentstration:SlotDataPath"] ?? defaultSlotDataPath);
Directory.CreateDirectory(slotDataPath);
var configuredBootstrapPath = builder.Configuration["Agentstration:Bootstrap:Path"];
var bootstrapPath = string.IsNullOrWhiteSpace(configuredBootstrapPath)
    ? string.Empty
    : Path.GetFullPath(configuredBootstrapPath, builder.AppHostDirectory);
var initialBootstrapEnabled = bool.TryParse(
    builder.Configuration["Agentstration:Bootstrap:InitialBootstrapEnabled"],
    out var configuredInitialBootstrapEnabled)
    && configuredInitialBootstrapEnabled;
var initialBootstrapProfiles = builder.Configuration
    .GetSection("Agentstration:Bootstrap:InitialProfiles")
    .GetChildren()
    .Select(profile => profile.Value ?? string.Empty)
    .ToArray();
if (!int.TryParse(builder.Configuration["Agentstration:RuntimeWorkers:Count"] ?? "1",
        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
        out var runtimeWorkerCount)
    || runtimeWorkerCount is < 1 or > 16)
{
    throw new InvalidOperationException("Agentstration:RuntimeWorkers:Count must be between 1 and 16.");
}

var ollamaEndpoint = builder.Configuration["Ollama:Endpoint"] ?? "http://localhost:11434";
if (!Uri.TryCreate(ollamaEndpoint, UriKind.Absolute, out var parsedOllamaEndpoint)
    || (parsedOllamaEndpoint.Scheme != Uri.UriSchemeHttp && parsedOllamaEndpoint.Scheme != Uri.UriSchemeHttps))
{
    throw new InvalidOperationException("Ollama:Endpoint must be an absolute HTTP(S) URL.");
}
var llamaCppEndpoint = builder.Configuration["LlamaCpp:Endpoint"] ?? "http://localhost:8080";
if (!Uri.TryCreate(llamaCppEndpoint, UriKind.Absolute, out var parsedLlamaCppEndpoint)
    || (parsedLlamaCppEndpoint.Scheme != Uri.UriSchemeHttp && parsedLlamaCppEndpoint.Scheme != Uri.UriSchemeHttps))
{
    throw new InvalidOperationException("LlamaCpp:Endpoint must be an absolute HTTP(S) URL.");
}
var localAiEndpoint = builder.Configuration["LocalAI:Endpoint"] ?? "http://localhost:8081";
if (!Uri.TryCreate(localAiEndpoint, UriKind.Absolute, out var parsedLocalAiEndpoint)
    || (parsedLocalAiEndpoint.Scheme != Uri.UriSchemeHttp && parsedLocalAiEndpoint.Scheme != Uri.UriSchemeHttps))
{
    throw new InvalidOperationException("LocalAI:Endpoint must be an absolute HTTP(S) URL.");
}
var foundryEnabledSetting = builder.Configuration["Foundry:Enabled"];
if (foundryEnabledSetting is not null && !bool.TryParse(foundryEnabledSetting, out _))
    throw new InvalidOperationException("Foundry:Enabled must be true or false.");
var foundryEnabled = bool.TryParse(foundryEnabledSetting, out var configuredFoundryEnabled) && configuredFoundryEnabled;
var openApiEnabledSetting = builder.Configuration["OpenApi:Enabled"];
if (openApiEnabledSetting is not null && !bool.TryParse(openApiEnabledSetting, out _))
    throw new InvalidOperationException("OpenApi:Enabled must be true or false.");
var openApiEnabled = bool.TryParse(openApiEnabledSetting, out var configuredOpenApiEnabled) && configuredOpenApiEnabled;
var openDalEnabledSetting = builder.Configuration["OpenDal:Enabled"] ?? "false";
if (!bool.TryParse(openDalEnabledSetting, out var openDalEnabled))
    throw new InvalidOperationException("OpenDal:Enabled must be true or false.");
var structuredIngestionSettings = builder.Configuration.GetSection("Agentstration:StructuredIngestion").GetChildren();
var postgreSqlDocumentsEnabledSetting = builder.Configuration["PostgreSqlDocuments:Enabled"] ?? "false";
if (!bool.TryParse(postgreSqlDocumentsEnabledSetting, out var postgreSqlDocumentsEnabled))
    throw new InvalidOperationException("PostgreSqlDocuments:Enabled must be true or false.");
var openApiAllowedDomains = builder.Configuration.GetSection("OpenApi:AllowedDomains")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
var openApiAllowedPorts = builder.Configuration.GetSection("OpenApi:AllowedPorts")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
var openApiAllowedMethods = builder.Configuration.GetSection("OpenApi:AllowedMethods")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
var openApiAllowedContractMediaTypes = builder.Configuration.GetSection("OpenApi:AllowedContractMediaTypes")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
var openApiAllowedResponseMediaTypes = builder.Configuration.GetSection("OpenApi:AllowedResponseMediaTypes")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
var crawl4AiEnabledSetting = builder.Configuration["Crawl4AI:Enabled"];
if (crawl4AiEnabledSetting is not null && !bool.TryParse(crawl4AiEnabledSetting, out _))
    throw new InvalidOperationException("Crawl4AI:Enabled must be true or false.");
var crawl4AiEnabled = bool.TryParse(crawl4AiEnabledSetting, out var configuredCrawl4AiEnabled) && configuredCrawl4AiEnabled;
var crawl4AiProvisioning = builder.Configuration["Crawl4AI:Provisioning"] ?? "Managed";
var crawl4AiManaged = string.Equals(crawl4AiProvisioning, "Managed", StringComparison.OrdinalIgnoreCase);
if (!crawl4AiManaged && !string.Equals(crawl4AiProvisioning, "External", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Crawl4AI:Provisioning must be either 'Managed' or 'External'.");
var crawl4AiEndpoint = builder.Configuration["Crawl4AI:Endpoint"] ?? "http://localhost:11235";
if (!crawl4AiManaged && (!Uri.TryCreate(crawl4AiEndpoint, UriKind.Absolute, out var parsedCrawl4AiEndpoint)
    || (parsedCrawl4AiEndpoint.Scheme != Uri.UriSchemeHttp && parsedCrawl4AiEndpoint.Scheme != Uri.UriSchemeHttps)))
{
    throw new InvalidOperationException("Crawl4AI:Endpoint must be an absolute HTTP(S) URL when external provisioning is selected.");
}
var crawl4AiAllowedDomains = builder.Configuration.GetSection("Crawl4AI:AllowedDomains")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
if (crawl4AiEnabled && crawl4AiAllowedDomains.Length == 0)
    throw new InvalidOperationException("Crawl4AI:AllowedDomains must contain at least one domain when Crawl4AI is enabled.");
var crawl4AiAllowedMediaTypes = builder.Configuration.GetSection("Crawl4AI:AllowedMediaTypes")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
var crawl4AiAllowedPorts = builder.Configuration.GetSection("Crawl4AI:AllowedPorts")
    .GetChildren()
    .Select(value => value.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();

var aepInferenceTimeout = builder.Configuration["Agentstration:Aep:Inference:Timeout"];
var ollamaInferenceTimeout = builder.Configuration["Ollama:Inference:Timeout"];

var ollamaExtension = builder.AddDotnetProject(
    "ollama-extension", "../extensions/Agentstration.Extensions.Ollama/Agentstration.Extensions.Ollama.csproj")
    .WithEnvironment("Agentstration__Slot", slot)
    .WithEnvironment("Ollama__Endpoint", parsedOllamaEndpoint.AbsoluteUri)
    .WithHttpHealthCheck("/health")
    .WithDynamicHostPorts(dynamicApplicationPorts);
if (ollamaInferenceTimeout is not null)
    ollamaExtension.WithEnvironment("Ollama__Inference__Timeout", ollamaInferenceTimeout);

var llamaCppExtension = builder.AddDotnetProject(
    "llama-cpp-extension", "../extensions/Agentstration.Extensions.LlamaCpp/Agentstration.Extensions.LlamaCpp.csproj")
    .WithEnvironment("Agentstration__Slot", slot)
    .WithEnvironment("LlamaCpp__Endpoint", parsedLlamaCppEndpoint.AbsoluteUri)
    .WithHttpHealthCheck("/health")
    .WithDynamicHostPorts(dynamicApplicationPorts);
var localAiExtension = builder.AddDotnetProject(
    "localai-extension", "../extensions/Agentstration.Extensions.LocalAI/Agentstration.Extensions.LocalAI.csproj")
    .WithEnvironment("Agentstration__Slot", slot)
    .WithEnvironment("LocalAI__Endpoint", parsedLocalAiEndpoint.AbsoluteUri)
    .WithHttpHealthCheck("/health")
    .WithDynamicHostPorts(dynamicApplicationPorts);
var gitExtension = builder.AddDotnetProject(
    "git-source-extension", "../extensions/Agentstration.Extensions.Git/Agentstration.Extensions.Git.csproj")
    .WithEnvironment("Agentstration__Slot", slot)
    .WithHttpHealthCheck("/health")
    .WithDynamicHostPorts(dynamicApplicationPorts);
var utilitiesExtension = builder.AddDotnetProject(
    "utilities-extension", "../extensions/Agentstration.Extensions.Utilities/Agentstration.Extensions.Utilities.csproj")
    .WithEnvironment("Agentstration__Slot", slot)
    .WithHttpHealthCheck("/health")
    .WithDynamicHostPorts(dynamicApplicationPorts);
var developmentExtensions = new List<DevelopmentAepExtension>
{
    new DevelopmentAepExtension("Agentstration.Extensions.Ollama", "ollama-extension", ollamaExtension),
    new DevelopmentAepExtension("Agentstration.Extensions.LlamaCpp", "llama-cpp-extension", llamaCppExtension),
    new DevelopmentAepExtension("Agentstration.Extensions.LocalAI", "localai-extension", localAiExtension),
    new DevelopmentAepExtension("Agentstration.Extensions.Git", "git-source-extension", gitExtension),
    new DevelopmentAepExtension("Agentstration.Extensions.Utilities", "utilities-extension", utilitiesExtension)
};
if (foundryEnabled)
{
    var foundryExtension = builder.AddDotnetProject(
        "foundry-extension", "../extensions/Agentstration.Extensions.Foundry/Agentstration.Extensions.Foundry.csproj")
        .WithEnvironment("Agentstration__Slot", slot)
        .WithHttpHealthCheck("/health")
        .WithDynamicHostPorts(dynamicApplicationPorts);
    foreach (var key in new[]
    {
        "AllowedPrivateHosts", "MaximumDiscoveryPages", "MaximumDiscoveredModels",
        "MaximumDiscoveryResponseBytes", "RequestTimeoutSeconds"
    })
    {
        if (builder.Configuration[$"Foundry:{key}"] is { } value)
            foundryExtension.WithEnvironment($"Foundry__{key}", value);
    }
    developmentExtensions.Add(new DevelopmentAepExtension(
        "Agentstration.Extensions.Foundry", "foundry-extension", foundryExtension));
}
if (openApiEnabled)
{
    var openApiExtension = builder.AddDotnetProject(
        "openapi-extension", "../extensions/Agentstration.Extensions.OpenApi/Agentstration.Extensions.OpenApi.csproj")
        .WithEnvironment("Agentstration__Slot", slot)
        .WithHttpHealthCheck("/health")
        .WithDynamicHostPorts(dynamicApplicationPorts);
    for (var index = 0; index < openApiAllowedDomains.Length; index++)
        openApiExtension.WithEnvironment($"OpenApi__AllowedDomains__{index}", openApiAllowedDomains[index]);
    for (var index = 0; index < openApiAllowedPorts.Length; index++)
        openApiExtension.WithEnvironment($"OpenApi__AllowedPorts__{index}", openApiAllowedPorts[index]);
    for (var index = 0; index < openApiAllowedMethods.Length; index++)
        openApiExtension.WithEnvironment($"OpenApi__AllowedMethods__{index}", openApiAllowedMethods[index]);
    for (var index = 0; index < openApiAllowedContractMediaTypes.Length; index++)
        openApiExtension.WithEnvironment($"OpenApi__AllowedContractMediaTypes__{index}", openApiAllowedContractMediaTypes[index]);
    for (var index = 0; index < openApiAllowedResponseMediaTypes.Length; index++)
        openApiExtension.WithEnvironment($"OpenApi__AllowedResponseMediaTypes__{index}", openApiAllowedResponseMediaTypes[index]);
    foreach (var key in new[]
    {
        "AllowPrivateAddresses", "MaximumCandidatePaths", "MaximumDocumentBytes", "MaximumResponseBytes",
        "MaximumOperations", "MaximumReferences", "MaximumReferenceDepth", "MaximumPages", "TimeoutSeconds"
    })
    {
        if (builder.Configuration[$"OpenApi:{key}"] is { } value)
            openApiExtension.WithEnvironment($"OpenApi__{key}", value);
    }
    developmentExtensions.Add(new DevelopmentAepExtension(
        "Agentstration.Extensions.OpenApi", "openapi-extension", openApiExtension));
}
var extensionHostingStartupExclusions = DevelopmentHostingStartup.ExcludeApiEndpointDiscovery(
    builder.Configuration[DevelopmentHostingStartup.ExclusionsKey]);
if (openDalEnabled)
{
    var openDalExtension = builder.AddDotnetProject(
        "opendal-extension", "../extensions/Agentstration.Extensions.OpenDal/Agentstration.Extensions.OpenDal.csproj",
        options => options.ExcludeLaunchProfile = true)
        .WithHttpEndpoint(port: 5189, name: "http")
        .WithHttpHealthCheck("/health")
        .WithDynamicHostPorts(dynamicApplicationPorts)
        .WithEnvironment(DevelopmentHostingStartup.ExclusionsKey, extensionHostingStartupExclusions)
        .WithEnvironment("OpenDal__RootDirectory", Path.Combine(slotDataPath, "opendal-data"))
        .WithEnvironment("OpenDal__AllowPairedClient", usePairingCode ? "true" : "false");
    if (!usePairingCode)
    {
        const string clientId = "agentstration-development";
        openDalExtension
            .WithEnvironment("Aep__SharedKeyFile__ClientId", clientId)
            .WithEnvironment("OpenDal__AllowedClients__0", clientId);
    }
    developmentExtensions.Add(new DevelopmentAepExtension(
        "agentstration.extensions.opendal", "opendal-extension", openDalExtension));
}
if (postgreSqlDocumentsEnabled)
{
    var extension = builder.AddDotnetProject(
        "postgresql-documents-extension", "../extensions/Agentstration.Extensions.PostgreSql/Agentstration.Extensions.PostgreSql.csproj",
        options => options.ExcludeLaunchProfile = true)
        .WithHttpEndpoint(port: 5190, name: "http")
        .WithDynamicHostPorts(dynamicApplicationPorts)
        .WithEnvironment("PostgreSqlDocuments__AllowPairedClient", usePairingCode ? "true" : "false")
        .WithEnvironment("PostgreSqlDocuments__ProvisionSchema", builder.Configuration["PostgreSqlDocuments:ProvisionSchema"] ?? "false")
        .WithEnvironment("PostgreSqlDocuments__AllowLoopbackWithoutTls", builder.Configuration["PostgreSqlDocuments:AllowLoopbackWithoutTls"] ?? "false");
    if (!usePairingCode)
    {
        const string clientId = "agentstration-development";
        extension.WithEnvironment("Aep__SharedKeyFile__ClientId", clientId)
            .WithEnvironment("PostgreSqlDocuments__AllowedClients__0", clientId);
    }
    foreach (var setting in structuredIngestionSettings)
        if (setting.Value is { } value)
            extension.WithEnvironment($"Agentstration__StructuredIngestion__{setting.Key}", value);
    foreach (var key in new[] { "ConnectionTimeoutSeconds", "CommandTimeoutSeconds", "ProvisioningCommandTimeoutSeconds", "MaximumPoolSize", "SecretRequestTimeout" })
        if (builder.Configuration[$"PostgreSqlDocuments:{key}"] is { } value)
            extension.WithEnvironment($"PostgreSqlDocuments__{key}", value);
    developmentExtensions.Add(new DevelopmentAepExtension("agentstration.extensions.postgresql", "postgresql-documents-extension", extension));
}
if (crawl4AiEnabled)
{
    var crawl4AiTokenFile = builder.Configuration["Crawl4AI:ApiTokenFile"];
    var crawl4AiExtension = builder.AddDotnetProject(
        "crawl4ai-extension", "../extensions/Agentstration.Extensions.Crawl4AI/Agentstration.Extensions.Crawl4AI.csproj")
        .WithEnvironment("Agentstration__Slot", slot)
        .WithEnvironment("Crawl4AI__ContentDirectory", Path.Combine(slotDataPath, "crawl4ai-content"))
        .WithHttpHealthCheck("/health/ready")
        .WithDynamicHostPorts(dynamicApplicationPorts);
    if (crawl4AiManaged)
    {
        var crawl4AiToken = builder.AddParameter(
            $"crawl4ai-token-{instanceId}",
            new GenerateParameterDefault(),
            secret: true,
            persist: true);
        var crawl4AiService = builder.AddContainer(
                "crawl4ai",
                builder.Configuration["Crawl4AI:Image"] ?? "unclecode/crawl4ai")
            .WithImageTag(builder.Configuration["Crawl4AI:ImageTag"] ?? "0.9.4")
            .WithHttpEndpoint(targetPort: 11235, name: "http")
            .WithHttpHealthCheck("/health")
            .WithEnvironment("CRAWL4AI_API_TOKEN", crawl4AiToken)
            .WithDeveloperCertificateTrust(false)
            .WithContainerRuntimeArgs(
                "--shm-size=1g",
                "--cap-drop=ALL",
                "--security-opt=no-new-privileges",
                "--read-only",
                "--tmpfs=/tmp",
                "--tmpfs=/var/lib/redis:uid=999,gid=999,mode=0700",
                "--tmpfs=/var/lib/crawl4ai/outputs:uid=999,gid=999,mode=0700",
                "--tmpfs=/home/appuser/.crawl4ai:uid=999,gid=999,mode=0700",
                "--tmpfs=/home/appuser/.cache/url_seeder:uid=999,gid=999,mode=0700",
                "--tmpfs=/home/appuser/.gunicorn:uid=999,gid=999,mode=0700",
                "--pids-limit=512",
                "--memory=4g");
        crawl4AiExtension
            .WithEnvironment("Crawl4AI__Endpoint", crawl4AiService.GetEndpoint("http"))
            .WithEnvironment("Crawl4AI__ApiToken", crawl4AiToken)
            .WaitFor(crawl4AiService);
    }
    else
    {
        crawl4AiExtension.WithEnvironment("Crawl4AI__Endpoint", crawl4AiEndpoint);
        if (!string.IsNullOrWhiteSpace(crawl4AiTokenFile))
            crawl4AiExtension.WithEnvironment("Crawl4AI__ApiTokenFile", crawl4AiTokenFile);
    }
    for (var index = 0; index < crawl4AiAllowedDomains.Length; index++)
        crawl4AiExtension.WithEnvironment($"Crawl4AI__AllowedDomains__{index}", crawl4AiAllowedDomains[index]);
    for (var index = 0; index < crawl4AiAllowedMediaTypes.Length; index++)
        crawl4AiExtension.WithEnvironment($"Crawl4AI__AllowedMediaTypes__{index}", crawl4AiAllowedMediaTypes[index]);
    for (var index = 0; index < crawl4AiAllowedPorts.Length; index++)
        crawl4AiExtension.WithEnvironment($"Crawl4AI__AllowedPorts__{index}", crawl4AiAllowedPorts[index]);
    foreach (var key in new[]
    {
        "AllowPrivateAddresses", "MaximumDepth", "MaximumPages", "RequestTimeoutSeconds",
        "MaximumResponseBytes", "MaximumContentBytes", "MaximumLinksPerPage", "MaximumReadChunkBytes",
        "ContentRetentionMinutes", "MaximumSpoolBytes"
    })
    {
        if (builder.Configuration[$"Crawl4AI:{key}"] is { } value)
            crawl4AiExtension.WithEnvironment($"Crawl4AI__{key}", value);
    }
    developmentExtensions.Add(new DevelopmentAepExtension(
        "Agentstration.Extensions.Crawl4AI", "crawl4ai-extension", crawl4AiExtension));
}
var hindsight = HindsightDevelopmentOptions.Read(builder.Configuration);
EndpointReference? managedHindsightEndpoint = null;
IResourceBuilder<ParameterResource>? hindsightApiToken = null;
if (hindsight is not null)
{
    const string extensionName = "hindsight-extension";
    const string clientId = "agentstration-development";
    var hindsightSettings = builder.Configuration.GetSection("Hindsight");
    var keyFile = DevelopmentBase64SecretFile.Provision(Path.Combine(slotDataPath, "hindsight-bank-identity"));
    var bankIdentityKey = builder.AddParameter("hindsight-bank-identity-key", () => File.ReadAllText(keyFile).Trim(), secret: true);
    var extension = builder.AddDotnetProject(
        extensionName, "../extensions/Agentstration.Extensions.Hindsight/Agentstration.Extensions.Hindsight.csproj",
        options => options.ExcludeLaunchProfile = true)
        .WithHttpEndpoint(port: hindsight.ExtensionPort, name: "http")
        .WithHttpHealthCheck("/health")
        .WithDynamicHostPorts(dynamicApplicationPorts)
        .WithEnvironment(DevelopmentHostingStartup.ExclusionsKey, extensionHostingStartupExclusions)
        .WithEnvironment("Hindsight__BankIdentityKey", bankIdentityKey)
        .WithEnvironment("Hindsight__ReflectEnabled", hindsight.ReflectEnabled ? "true" : "false")
        .WithEnvironment("Hindsight__RetainEnabled", hindsight.Managed ? "true" : "false")
        .WithEnvironment("Hindsight__AllowPairedClient", usePairingCode ? "true" : "false")
        .WithEnvironment("Hindsight__AllowLoopbackWithoutTls", hindsight.ExternalEndpoint?.Scheme == "https" ? "false" : "true")
        .WithEnvironment("Hindsight__AllowedHosts__0", hindsight.ExternalEndpoint?.IdnHost ?? "localhost");
    if (!usePairingCode)
        extension.WithEnvironment("Hindsight__AllowedClients__0", clientId);

    if (hindsight.Managed)
    {
        extension.WithEnvironment("Hindsight__AllowedHosts__1", "127.0.0.1")
            .WithEnvironment("Hindsight__AllowedHosts__2", "::1");
        var databaseUrl = hindsightSettings["DatabaseUrl"];
        var apiTokenFile = DevelopmentBase64SecretFile.Provision(Path.Combine(slotDataPath, "hindsight-api-auth"));
        hindsightApiToken = builder.AddParameter("hindsight-api-token", () => File.ReadAllText(apiTokenFile).Trim(), secret: true);
        var server = builder.AddContainer("hindsight", "ghcr.io/vectorize-io/hindsight-api", "1.3.2")
            .WithHttpEndpoint(port: hindsight.Port, targetPort: 8888, name: "http")
            .WithHttpHealthCheck("/health")
            .WithDeveloperCertificateTrust(false)
            .WithEnvironment("HINDSIGHT_API_TENANT_EXTENSION", "hindsight_api.extensions.builtin.tenant:ApiKeyTenantExtension")
            .WithEnvironment("HINDSIGHT_API_TENANT_API_KEY", hindsightApiToken)
            .WithEnvironment("HINDSIGHT_API_LLM_PROVIDER", hindsight.LlmProvider)
            .WithBindMount(Path.Combine(builder.AppHostDirectory, "Hindsight", "bank_guard.py"), "/agentstration/bank_guard.py", isReadOnly: true)
            .WithEnvironment("PYTHONPATH", "/agentstration")
            .WithEnvironment("HINDSIGHT_API_OPERATION_VALIDATOR_EXTENSION", "bank_guard:AgentstrationBankGuard")
            .WithEnvironment("HINDSIGHT_API_EXTENSION_PASSTHROUGH_HEADERS", "x-agentstration-bank-create")
            .WithEnvironment("AGENTSTRATION_HINDSIGHT_BANK_KEY", bankIdentityKey);
        if (string.IsNullOrWhiteSpace(databaseUrl))
            server.WithVolume($"agentstration-hindsight-{instanceId}-{slot}", "/home/hindsight/.pg0");
        else
            server.WithEnvironment("HINDSIGHT_API_DATABASE_URL",
                builder.AddParameter("hindsight-database-url", () => databaseUrl, secret: true));

        if (hindsight.ReflectEnabled)
        {
            if (hindsightSettings["Llm:Model"] is { } model)
                server.WithEnvironment("HINDSIGHT_API_LLM_MODEL", model);
            if (hindsightSettings["Llm:BaseUrl"] is { } baseUrl)
                server.WithEnvironment("HINDSIGHT_API_LLM_BASE_URL", baseUrl);
            if (hindsightSettings["Llm:ApiKey"] is { } apiKey)
                server.WithEnvironment("HINDSIGHT_API_LLM_API_KEY",
                    builder.AddParameter("hindsight-llm-api-key", () => apiKey, secret: true));
        }
        managedHindsightEndpoint = server.GetEndpoint("http");
        extension.WaitFor(server);
    }
    else if (hindsight.Bootstrap)
    {
        hindsightApiToken = builder.AddParameter("hindsight-api-token", () => hindsightSettings["ApiToken"]!, secret: true);
    }
    developmentExtensions.Add(new DevelopmentAepExtension("agentstration.extensions.hindsight", extensionName, extension));
}
var sharedKeys = usePairingCode
    ? new Dictionary<string, string>(StringComparer.Ordinal)
    : AepDevelopmentSharedKeys.Provision(
        Path.Combine(slotDataPath, "aep-shared-keys"),
        developmentExtensions.Select(extension => extension.ResourceName).ToArray());
var bffWorkloadCredential = DevelopmentBase64SecretFile.Provision(
    Path.Combine(slotDataPath, "bff-workload", "console-bff"));
var runtimeWorkerCredentials = AwpDevelopmentWorkerCredentials.Provision(
    Path.Combine(slotDataPath, "awp-workers"), instanceId, runtimeWorkerCount);

var console = builder.AddDotnetProject("agentstration-console", "../Agentstration.Web/Agentstration.Web.csproj")
    .WithHttpDiagnostics(builder.Configuration)
    .WithEnvironment("Agentstration__Slot", slot)
    .WithEnvironment("Agentstration__InstanceId", instanceId)
    .WithEnvironment("Agentstration__SlotDataPath", slotDataPath)
    .WithEnvironment("Agentstration__Bootstrap__Path", bootstrapPath)
    .WithEnvironment(
        "Agentstration__Bootstrap__InitialBootstrapEnabled",
        initialBootstrapEnabled ? "true" : "false")
    .WithEnvironment("Data__Directory", slotDataPath)
    .WithEnvironment("Agentstration__BffWorkloadTrust__Enabled", "true")
    .WithEnvironment("Agentstration__BffWorkloadTrust__InstanceId", instanceId)
    .WithEnvironment("Agentstration__BffWorkloadTrust__Credentials__0__WorkloadId", "console-bff")
    .WithEnvironment("Agentstration__BffWorkloadTrust__Credentials__0__CredentialId", "primary")
    .WithEnvironment("Agentstration__BffWorkloadTrust__Credentials__0__SharedKeyFile", bffWorkloadCredential)
    .WithEnvironment("Agentstration__AwpWorkerTrust__Enabled", "true")
    .WithEnvironment("Agentstration__AwpWorkerTrust__InstanceId", instanceId)
    .WithHttpHealthCheck("/health")
    .WithDynamicHostPorts(dynamicApplicationPorts);
if (builder.Configuration["Agentstration:AwpWorkerTrust:MaximumBodyBytes"] is { } maximumWorkerBodyBytes)
    console.WithEnvironment("Agentstration__AwpWorkerTrust__MaximumBodyBytes", maximumWorkerBodyBytes);
foreach (var setting in structuredIngestionSettings)
    if (setting.Value is { } value)
        console.WithEnvironment($"Agentstration__StructuredIngestion__{setting.Key}", value);
foreach (var section in new[] { "ArtifactStorageReferences", "KnowledgeAccess", "DataSourceContent" })
    foreach (var setting in builder.Configuration.GetSection($"Agentstration:{section}").GetChildren())
        if (setting.Value is { } value)
            console.WithEnvironment($"Agentstration__{section}__{setting.Key}", value);
foreach (var setting in BootstrapEnrollmentConfiguration.CreateEnvironment(builder.Configuration))
    console.WithEnvironment(setting.Key, setting.Value);
foreach (var setting in BootstrapEnrollmentConfiguration.SecretEnvironment(builder.Configuration))
{
    var parameterName = "bootstrap-secret-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(setting.Key)))[..16].ToLowerInvariant();
    var parameter = builder.AddParameter(parameterName, () => setting.Value, secret: true);
    console.WithEnvironment(setting.Key, parameter);
}
// AppHost resolves these values relative to its own content root and launch profile.
console.WithEnvironment("Agentstration__Bootstrap__Path", bootstrapPath)
    .WithEnvironment("Agentstration__Bootstrap__InitialBootstrapEnabled", initialBootstrapEnabled.ToString());
console.WithEnvironment("Agentstration__Extensions__DiscoverOnStartup", "false");
if (aepInferenceTimeout is not null)
    console.WithEnvironment("Agentstration__Aep__Inference__Timeout", aepInferenceTimeout);
if (usePairingCode)
{
    foreach (var extension in developmentExtensions)
        ConfigurePairingCode(extension.Resource, console, slotDataPath, extension.ResourceName);
}
else
{
    foreach (var extension in developmentExtensions)
    {
        var sharedKey = sharedKeys[extension.ResourceName];
        ConfigureSharedKey(console, extension.ExtensionId, extension.ResourceName, sharedKey);
        ConfigureSharedKeyExtension(extension.Resource, console, slotDataPath, extension.ResourceName, sharedKey);
    }
}
var allowedAepHosts = new[] { "localhost", "127.0.0.1", "::1" }
    .Concat(developmentExtensions.Select(extension => extension.ResourceName))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();
var configuredHttpHosts = allowedAepHosts
    .Concat(builder.Configuration.GetSection("Agentstration:Aep:Transport:AllowedHttpHosts").Get<string[]>() ?? [])
    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
var configuredPrivateHosts = allowedAepHosts
    .Concat(builder.Configuration.GetSection("Agentstration:Aep:Transport:AllowedPrivateNetworkHosts").Get<string[]>() ?? [])
    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
for (var index = 0; index < configuredHttpHosts.Length; index++)
    console.WithEnvironment($"Agentstration__Aep__Transport__AllowedHttpHosts__{index}", configuredHttpHosts[index]);
for (var index = 0; index < configuredPrivateHosts.Length; index++)
    console.WithEnvironment($"Agentstration__Aep__Transport__AllowedPrivateNetworkHosts__{index}", configuredPrivateHosts[index]);

if (string.Equals(storageProvider, "PostgreSql", StringComparison.OrdinalIgnoreCase))
    console.WithPostgreSqlStorage(builder, slot, instanceId);
else
    console.WithSqliteStorage(slotDataPath);
if (hindsight is { Bootstrap: true })
{
    if (managedHindsightEndpoint is not null)
        console.WithEnvironment("Agentstration__Bootstrap__Parameters__HindsightEndpoint", managedHindsightEndpoint);
    else
        console.WithEnvironment("Agentstration__Bootstrap__Parameters__HindsightEndpoint", hindsight.ExternalEndpoint!.AbsoluteUri);
    console.WithEnvironment("Agentstration__Bootstrap__Secrets__HindsightApiToken", hindsightApiToken!);
    if (initialBootstrapEnabled && !initialBootstrapProfiles.Contains(HindsightDevelopmentOptions.BootstrapProfile, StringComparer.Ordinal))
        initialBootstrapProfiles = [.. initialBootstrapProfiles, HindsightDevelopmentOptions.BootstrapProfile];
    if (initialBootstrapEnabled && hindsight.Managed
        && !initialBootstrapProfiles.Contains(HindsightDevelopmentOptions.MemoryBootstrapProfile, StringComparer.Ordinal))
        initialBootstrapProfiles = [.. initialBootstrapProfiles, HindsightDevelopmentOptions.MemoryBootstrapProfile];
}
for (var index = 0; index < initialBootstrapProfiles.Length; index++)
    console.WithEnvironment($"Agentstration__Bootstrap__InitialProfiles__{index}", initialBootstrapProfiles[index]);
for (var index = 0; index < runtimeWorkerCredentials.Count; index++)
{
    var credential = runtimeWorkerCredentials[index];
    console
        .WithEnvironment($"Agentstration__AwpWorkerTrust__Credentials__{index}__WorkerId", credential.WorkerId.ToString("D"))
        .WithEnvironment($"Agentstration__AwpWorkerTrust__Credentials__{index}__CredentialId", credential.CredentialId.ToString("D"))
        .WithEnvironment($"Agentstration__AwpWorkerTrust__Credentials__{index}__SharedKeyFile", credential.SharedKeyFile);
}
console
    .WithEnvironment("Agentstration__Aep__SecretAccess__PublicBaseUrl", console.GetEndpoint("http"))
    .WithEnvironment("Agentstration__ManagementApi__BaseAddress", console.GetEndpoint("http"))
    .WithEnvironment("Agentstration__ManagementApi__ForwardSessionCookie", "true")
    .WithEnvironment("Agentstration__RuntimeApi__BaseAddress", console.GetEndpoint("http"))
    .WithEnvironment("Agentstration__RuntimeApi__ForwardSessionCookie", "true")
    .WithEnvironment("Agentstration__WorkApi__BaseAddress", console.GetEndpoint("http"))
    .WithEnvironment("Agentstration__WorkApi__ForwardSessionCookie", "true")
    .WithEnvironment("Agentstration__FlowApi__BaseAddress", console.GetEndpoint("http"))
    .WithEnvironment("Agentstration__FlowApi__ForwardSessionCookie", "true");

for (var index = 0; index < runtimeWorkerCredentials.Count; index++)
{
    var credential = runtimeWorkerCredentials[index];
    builder.AddDotnetProject(
        $"runtime-worker-{index + 1}", "../Agentstration.Runtime.Worker.MicrosoftAgentFramework/Agentstration.Runtime.Worker.MicrosoftAgentFramework.csproj")
        .WithHttpDiagnostics(builder.Configuration)
        .WithEnvironment("Agentstration__Slot", slot)
        .WithEnvironment("Agentstration__RuntimeWorker__AuthorityUrl", console.GetEndpoint("http"))
        .WithEnvironment("Agentstration__RuntimeWorker__WorkerId", credential.WorkerId.ToString("D"))
        .WithEnvironment("Agentstration__RuntimeWorker__CredentialId", credential.CredentialId.ToString("D"))
        .WithEnvironment("Agentstration__RuntimeWorker__InstanceId", instanceId)
        .WithEnvironment("Agentstration__RuntimeWorker__SharedKeyFile", credential.SharedKeyFile)
        .WithEnvironment("Agentstration__RuntimeWorker__AllowInsecureHttp", "true")
        .WithHttpHealthCheck("/health")
        .WithDynamicHostPorts(dynamicApplicationPorts)
        .WaitForStart(console);
}

var workplace = builder.AddDotnetProject(
    "agentstration-workplace", "../Agentstration.Workplace.Web/Agentstration.Workplace.Web.csproj")
    .WithHttpDiagnostics(builder.Configuration)
    .WithEnvironment("Agentstration__Slot", slot)
    .WithEnvironment("Agentstration__InstanceId", instanceId)
    .WithEnvironment("Agentstration__ApiBaseUrl", console.GetEndpoint("http"))
    .WithHttpHealthCheck("/health")
    .WaitFor(console)
    .WithDynamicHostPorts(dynamicApplicationPorts);

console.WithEnvironment("Agentstration__WorkplaceBaseUrl", workplace.GetEndpoint("http"));
if (lanEnabled)
{
    // Keep service discovery on the existing loopback endpoints.
    console.WithEnvironment("AllowedHosts", "*")
        .WithHttpsEndpoint(port: 7101, targetPort: 7101, name: "https-lan", isProxied: false)
        .WithEndpoint("https-lan", endpoint => endpoint.TargetHost = "0.0.0.0");
    workplace.WithHttpsEndpoint(port: 7181, targetPort: 7181, name: "https-lan", isProxied: false)
        .WithEndpoint("https-lan", endpoint => endpoint.TargetHost = "0.0.0.0");
    console.WithEnvironment("Agentstration__WorkplaceBaseUrl", new UriBuilder("https", lanHost, 7181).Uri.AbsoluteUri);
}
await builder.Build().RunAsync();

static void ConfigureSharedKeyExtension(
    IResourceBuilder<DotnetProjectResource> resource,
    IResourceBuilder<DotnetProjectResource> authority,
    string slotDataPath,
    string resourceName,
    string path) => resource
    .WithEnvironment("Aep__EnrollmentMode", "SharedKeyFile")
    .WithEnvironment("Aep__SharedKeyFile__Path", path)
    .WithEnvironment("Aep__SharedKeyFile__AuthorityUrl", authority.GetEndpoint("http"))
    .WithEnvironment("Aep__SharedKeyFile__PublicEndpoint", resource.GetEndpoint("http"))
    .WithEnvironment("Aep__SharedKeyFile__StateFile", Path.Combine(slotDataPath, "aep-shared-key", $"{resourceName}.instance"))
    .WithEnvironment("Aep__SharedKeyFile__AllowInsecureHttp", "true");

static void ConfigurePairingCode(
    IResourceBuilder<DotnetProjectResource> extension,
    IResourceBuilder<DotnetProjectResource> authority,
    string slotDataPath,
    string resourceName) => extension
    .WithEnvironment("Aep__EnrollmentMode", "PairingCode")
    .WithEnvironment("Aep__PairingCode__AuthorityUrl", authority.GetEndpoint("http"))
    .WithEnvironment("Aep__PairingCode__PublicEndpoint", extension.GetEndpoint("http"))
    .WithEnvironment("Aep__PairingCode__StateFile", Path.Combine(slotDataPath, "aep-pairing", $"{resourceName}.json"))
    .WithEnvironment("Aep__PairingCode__AllowInsecureHttp", "true");

static void ConfigureSharedKey(
    IResourceBuilder<DotnetProjectResource> resource,
    string extensionId,
    string registrationName,
    string path)
{
    var prefix = $"Agentstration__Extensions__{extensionId}";
    resource
        .WithEnvironment($"{prefix}__RegistrationName", registrationName)
        .WithEnvironment($"{prefix}__AuthenticationMode", "StaticBearer")
        .WithEnvironment($"{prefix}__EnrollmentMode", "SharedKeyFile")
        .WithEnvironment($"{prefix}__SharedKeyFile__Path", path);
}

sealed record DevelopmentAepExtension(
    string ExtensionId,
    string ResourceName,
    IResourceBuilder<DotnetProjectResource> Resource);
