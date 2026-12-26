using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

internal static class BootstrapConnectedServiceBindingFixture
{
    internal static WebApplicationFactory<Program> BindingFactory(string path) =>
        new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Authentication:Mode", "Development");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", path);
            builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "false");
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IStorageTypeAvailabilityProvider>(new BindingStorageAvailability()));
                services.Replace(ServiceDescriptor.Singleton<IStoreProfileImplementationResolver>(new BindingStoreType()));
            });
        });

    private static string Profile(string name, string level) =>
        $"apiVersion: {ResourceApiVersions.CoreV1}\nkind: BootstrapProfile\nmetadata: {{name: {name}}}\ndefinition:\n  displayName: {name}\n  targetScope: {level}";

    internal static async Task WriteConnectionBindingProfilesAsync(string root, string level, bool includeCollectionSchema = false)
    {
        var producer = Directory.CreateDirectory(Path.Combine(root, "binding-infrastructure")).FullName;
        var consumer = Directory.CreateDirectory(Path.Combine(root, "binding-consumer")).FullName;
        await File.WriteAllTextAsync(Path.Combine(producer, "profile.yaml"), Profile("binding-infrastructure", level));
        await File.WriteAllTextAsync(Path.Combine(consumer, "profile.yaml"), Profile("binding-consumer", level) + "\n  bindings:\n    - {name: database, targetKind: connectedService, required: true}\n");
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        await File.WriteAllTextAsync(Path.Combine(producer, "10-type.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: StorageType
            metadata: {name: binding-storage}
            definition:
              displayName: Binding storage
              preferredVersion: 1.0.0
              versions:
                - version: 1.0.0
                  schemaDigest: {{StorageDigests.Schema(schema)}}
                  configurationSchema: {type: object}
                  envelopeSchemaDigest: {{StorageDigests.Schema(schema)}}
                  envelopeSchema: {type: object}
                  requiresConnectedService: true
            """);
        var serviceType = level == "instance" ? "{name: http-endpoint, scopeRef: /instance, version: 1.0.0}" : "{name: binding-http-type, version: 1.0.0}";
        await File.WriteAllTextAsync(Path.Combine(producer, "20-service.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: ConnectedService
            metadata: {name: binding-http}
            definition:
              displayName: Binding HTTP
              type: {resourceRef: {{serviceType}}}
              options: {}
              bindings:
                - {inputId: baseUrl, kind: literal, literal: 'https://example.invalid/'}
            """);
        await File.WriteAllTextAsync(Path.Combine(consumer, "10-storage.yaml"), """
            apiVersion: agentstration.io/v1
            kind: Storage
            metadata: {name: binding-content}
            definition:
              displayName: Binding content
              type: {resourceRef: {name: binding-storage, version: 1.0.0}}
              configuration: {}
              envelope: {}
              connectedService: {binding: database}
            """);
        if (includeCollectionSchema)
        {
            var typePath = Path.Combine(producer, "10-type.yaml");
            await File.WriteAllTextAsync(typePath, (await File.ReadAllTextAsync(typePath)).Replace(
                "requiresConnectedService: true",
                "requiresConnectedService: true\n      documents: {get: true, put: false, delete: false, query: false, immutablePublications: false, queryProfiles: []}",
                StringComparison.Ordinal));
            await File.WriteAllTextAsync(Path.Combine(consumer, "05-schema.yaml"), """
                apiVersion: agentstration.io/v1
                kind: Schema
                metadata: {name: binding-document-schema}
                definition:
                  displayName: Binding document schema
                  format: json-schema
                  dialect: https://json-schema.org/draft/2020-12/schema
                  publishVersion: 1.0.0
                  content: {type: object, properties: {id: {type: string}}, required: [id]}
                """);
            await File.WriteAllTextAsync(Path.Combine(consumer, "20-store.yaml"), """
                apiVersion: agentstration.io/v1
                kind: Store
                metadata: {name: binding-documents}
                definition:
                  displayName: Binding documents
                  storage: {name: binding-content}
                  storeType: {id: binding-documents, version: 1.0.0}
                  collections:
                    - name: documents
                      displayName: Bound documents
                      schemaBinding:
                        reference: {name: binding-document-schema, scopeRef: /instance, namespace: default, version: 1.0.0}
                """);
        }
    }

    private sealed class BindingStorageAvailability : IStorageTypeAvailabilityProvider
    {
        public Task<bool> IsAvailableAsync(StorageTypeResource type, StorageTypeVersionDescriptor version, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class BindingStoreType : IStoreProfileImplementationResolver
    {
        private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        private static readonly StoreTypeVersionReference Type = new("binding-documents", "1.0.0", StorageDigests.Schema(Schema));

        public Task<IReadOnlyList<StoreProfileTypeOption>> ListAsync(ProtectedStorageContext storage, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StoreProfileTypeOption>>([new(Type, "Fixture documents", Schema, [])]);

        public Task<StoreProfileImplementation> ValidateAsync(ProtectedStorageContext storage, StoreTypeVersionReference storeType,
            JsonElement options, IReadOnlyList<StoreOperationRequirement> operations, CancellationToken cancellationToken)
        {
            Assert.AreEqual(Type, storeType);
            Assert.IsEmpty(operations);
            Assert.IsFalse(options.EnumerateObject().Any());
            return Task.FromResult(new StoreProfileImplementation(storage.Type, null, StorageDigests.Schema(Schema), operations));
        }
    }
}
