using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

/// <summary>The versioned ASC document profile owns its schema subset, independent of product Schema resource formats.</summary>
public sealed class AscDocumentSchemaDefinitionValidator(AscStructuredIngestionLimits? limits = null) : IStoreCollectionSchemaValidator
{
    public void Validate(StoreDocumentCollection collection, int index)
    {
        try
        {
            DocumentModel.ValidateSchema(collection.Schema, limits: limits);
            AscValidation.Require(DocumentModel.Type(DocumentSchema.Normalize(collection.Schema, limits)) is null or "object",
                "unsupported_schema", "Collection documents must be JSON objects.");
            if (collection.Policy.QueryProfiles?.Contains(ODataDocumentProfile.Id, StringComparer.Ordinal) == true)
                _ = new ODataDocumentProfile(collection.Schema, limits);
        }
        catch (AscException exception)
        {
            throw new StorageException("store_collection_schema_invalid", "The collection schema is incompatible with the ASC document profile.")
            {
                ValidationIssues = [new($"/definition/collections/{index}/schema{exception.SchemaPath}", exception.Code, exception.SchemaKeyword)]
            };
        }
    }
}
