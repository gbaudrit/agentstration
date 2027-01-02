using System.Net;
using System.Net.Http.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Extensions.PostgreSql;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private sealed class NantesOfflineStorageProtocol(NantesOfflineDocumentTransport? documents = null)
    {
        private Uri? discovery;
        private Uri? bind;
        private Uri? mcp;
        private AepManifest? descriptor;
        private int responses;

        public int DescriptorResponses => Volatile.Read(ref responses);

        internal void RegisterDescriptor(Uri endpoint, AepManifest manifest)
        {
            Assert.AreEqual("nantes-offline-postgresql.invalid", endpoint.IdnHost);
            Assert.AreEqual(PostgreSqlStorageTypes.ExtensionId, manifest.Extension.Id);
            discovery = new(endpoint, AepProtocol.DiscoveryPath);
            bind = new(endpoint, AepStorageProtocol.BindingPath);
            mcp = new(endpoint, manifest.Mcp!.Servers.Single().Endpoint);
            descriptor = manifest;
        }

        internal async Task<HttpResponseMessage?> RespondAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (descriptor is null) return null;
            if (request.Method == HttpMethod.Get && request.RequestUri == discovery)
            {
                Interlocked.Increment(ref responses);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(descriptor, options: AepProtocol.JsonOptions) };
            }
            if (documents is null) return null;
            if (request.Method == HttpMethod.Post && request.RequestUri == bind)
                return await documents.BindAsync(request, descriptor, token);
            return request.RequestUri == mcp ? await documents.CallAsync(request, token) : null;
        }
    }

    private sealed class NantesOfflineModelValidation(IStorageResolver storages, StoreProfileManagementService profiles, TimeProvider time)
        : IStoreProviderValidation
    {
        private int checks;
        public int Checks => Volatile.Read(ref checks);

        public async Task CheckAsync(StoreModelTarget target, StorageResolutionContext consumer, CancellationToken cancellationToken)
        {
            var profileReference = target.Space.Definition.ProfileVersion;
            Assert.IsNotNull(profileReference);
            var profile = (await profiles.ResolveAsync(profileReference, consumer, cancellationToken)).Snapshot;
            Assert.AreEqual(target.Space.Definition.Storage, profile.Storage);
            Assert.AreEqual(PostgreSqlStorageTypes.StoreTypeId, profile.StoreType.ContributionId);
            Assert.IsTrue(profile.Implementation.Operations.Any(operation => operation.Profile == AscDocuments.Profile && operation.Operation == "check_model"));
            var storage = await storages.ResolveAsync(profile.Storage, consumer, cancellationToken);
            var model = target.Revision.Model;
            Assert.AreEqual(PostgreSqlStorageTypes.TypeId, storage.Type.Type.Name);
            Assert.IsTrue(storage.Documents?.Structured?.Any(item => item.ModelFormat == model.Format && item.ModelDialect == model.Dialect));
            var definition = new AscModelDefinition(model.Format, model.Dialect!, target.Revision.Version, AscStructuredEvidence.Digest(model.Content), model.Content);
            var selected = new AscStoreTarget(target.Space.Uid.ToString("N"), target.EntitySet.Uid.ToString("N"), target.Revision.Uid.ToString("N"), definition.Digest);
            var binding = new AscModelBinding(selected, target.EntitySet.Name, definition);
            var context = new AscDocumentContext(new(storage.Reference.StorageUid.ToString("N"), storage.Type.TypeUid.ToString("N"),
                storage.Reference.BindingDigest), new(selected.EntitySetId) { Target = selected },
                "nantes-offline", "nantes-offline", new(selected.EntitySetId))
            { ModelBinding = binding };
            // CheckModelAsync executes the provider's CSDL validation without opening a connection.
            var provider = new PostgreSqlDocumentProvider(string.Empty, binding, time);
            var result = await provider.CheckModelAsync(context, cancellationToken);
            Assert.IsTrue(result.Accepted);
            Assert.AreEqual(definition.Digest, result.ModelDigest);
            Interlocked.Increment(ref checks);
        }
    }
}
