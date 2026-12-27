namespace Agentstration.Stores;

public static class StoreProviderDiagnostics
{
    public static string? Message(string? code) => code switch
    {
        "store_provider_timeout" => "The Storage operation timed out. Check the extension's connectivity and load.",
        "store_provider_stale" => "The Storage's pinned extension registration or capability changed. Review the Storage's provider in the Console.",
        "store_provider_unavailable" or "store_provider_provider_unavailable" => "The Storage extension is unavailable. Check its runtime status and connection to the authority.",
        "store_provider_failure" => "The Storage extension failed unexpectedly. Inspect the extension trace.",
        "store_provider_binding_refused" => "The Storage extension rejected the protected binding. Review the Storage and its connection configuration.",
        "store_provider_forbidden" => "The Storage extension refused authorization for this operation. Check the extension's authorized callers and Storage access.",
        _ => null
    };
}
