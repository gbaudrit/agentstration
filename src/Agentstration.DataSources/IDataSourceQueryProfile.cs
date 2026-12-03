using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources;

public interface IDataSourceQueryProfile
{
    DataSourceQueryShape Describe(DataSourceQueryProperties definition, StorageDocumentDescription model);
    JsonElement Apply(DataSourceQueryProperties definition, DataSourceQueryShape? shape, DataSourceQueryExecutionRequest request);
    StorageDocumentPage Evaluate(StorageDocumentDescription model, JsonElement query, JsonElement records, int offset, int pageSize);
}
