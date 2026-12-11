namespace Agentstration.DataSpaces;

public static class DataSpaceProviderDiagnostics
{
    public static string? Message(string? code) => code switch
    {
        "data_space_provider_timeout" => "The Storage operation timed out. Check the extension's connectivity and load.",
        "data_space_provider_stale" => "The Storage's pinned extension registration or capability changed. Review the Storage's provider in the Console.",
        "data_space_provider_unavailable" or "data_space_provider_provider_unavailable" => "The Storage extension is unavailable. Check its runtime status and connection to the authority.",
        "data_space_provider_failure" => "The Storage extension failed unexpectedly. Inspect the extension trace.",
        "data_space_provider_binding_refused" => "The Storage extension rejected the protected binding. Review the Storage and its connection configuration.",
        "data_space_provider_forbidden" => "The Storage extension refused authorization for this operation. Check the extension's authorized callers and Storage access.",
        _ => null
    };
}
