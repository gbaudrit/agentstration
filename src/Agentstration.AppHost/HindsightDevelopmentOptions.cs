using Microsoft.Extensions.Configuration;

namespace Agentstration.AppHost;

public sealed record HindsightDevelopmentOptions(Uri? ExternalEndpoint, bool Bootstrap, string LlmProvider, bool ReflectEnabled, int Port, int ExtensionPort)
{
    public const string BootstrapProfile = "hindsight-development";
    public const string MemoryBootstrapProfile = "hindsight-memory-development";
    public bool Managed => ExternalEndpoint is null;

    public static HindsightDevelopmentOptions? Read(IConfiguration configuration)
    {
        var settings = configuration.GetSection("Hindsight");
        if (!settings.GetValue("Enabled", false))
            return null;

        var provisioning = settings["Provisioning"] ?? "Managed";
        var managed = provisioning.Equals("Managed", StringComparison.OrdinalIgnoreCase);
        if (!managed && !provisioning.Equals("External", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Hindsight:Provisioning must be either 'Managed' or 'External'.");

        Uri? endpoint = null;
        if (!managed && (!Uri.TryCreate(settings["Endpoint"], UriKind.Absolute, out endpoint)
            || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback)
            || endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0))
            throw new InvalidOperationException("Hindsight:Endpoint must be an HTTPS origin or a loopback HTTP origin.");

        var llmProvider = settings["Llm:Provider"]?.Trim().ToLowerInvariant() ?? "none";
        if (managed && llmProvider.Length == 0)
            throw new InvalidOperationException("Hindsight:Llm:Provider must be 'none' or a Hindsight LLM provider.");
        var reflectEnabled = managed ? llmProvider != "none" : settings.GetValue("ReflectEnabled", false);
        var bootstrap = settings.GetValue("Bootstrap", managed);
        if (bootstrap && !managed && string.IsNullOrWhiteSpace(settings["ApiToken"]))
            throw new InvalidOperationException("Hindsight:ApiToken is required to bootstrap an external Hindsight service.");
        var port = settings.GetValue("Port", 18888);
        if (managed && port is < 1 or > 65535)
            throw new InvalidOperationException("Hindsight:Port must be between 1 and 65535.");
        var extensionPort = settings.GetValue("ExtensionPort", 5191);
        if (extensionPort is < 1 or > 65535)
            throw new InvalidOperationException("Hindsight:ExtensionPort must be between 1 and 65535.");
        return new(endpoint, bootstrap, llmProvider, reflectEnabled, port, extensionPort);
    }
}
