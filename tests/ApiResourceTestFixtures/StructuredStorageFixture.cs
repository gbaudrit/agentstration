using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Aep;
using Agentstration.Asc.OData;
using Agentstration.Asc.Server;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Extensions.PostgreSql;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Storage;
using Agentstration.JsonSchemaToEdm;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Asc.Samples.StructuredDocuments;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Agentstration.Management.Tests;

/// <summary>Loopback AEP/MCP + actual late-bound product Secrets; deterministic memory or explicit local PostgreSQL.</summary>
internal sealed class StructuredStorageFixture(WebApplication extension, StorageResource storage,
    StorageRevisionReference reference, StoreResource? documentStore, StructuredStorageFixture.BindingFactory bindings) : IAsyncDisposable
{
    // Public disposable fixture credentials, confined to loopback tests.
    private const string Credential = "public-disposable-structured-product-fixture";
    internal static JsonElement Json(string value) { using var json = JsonDocument.Parse(value); return json.RootElement.Clone(); }
    internal static JsonElement Schema => Json("""{"type":"object","properties":{"status":{"type":"string"},"value":{"type":"number"}}}""");
    public StorageResource Storage { get; } = storage;
    public StorageRevisionReference Reference { get; } = reference;
    internal StoreProfileProperties Profile(string displayName) => ProfileFor(Reference, displayName);

    private static StoreProfileProperties ProfileFor(StorageRevisionReference storage, string displayName)
    {
        var type = PostgreSqlStorageTypes.StoreType;
        var version = type.Versions.Single();
        return new(displayName, storage, new(type.Id, version.Version, AepStoreTypeProtocol.Digest(version)), Json("{}"),
            version.Profiles.SelectMany(profile => profile.Operations.Select(operation =>
                new StoreOperationRequirement(operation.Operation, profile.Profile, profile.Version))).ToArray());
    }

    public StoreResource DocumentStore => documentStore ?? throw new InvalidOperationException("The fixture has no document Store.");
    public BindingFactory Bindings { get; } = bindings;
    public Guid Collection => DocumentStore.Definition.Collections.Single(c => c.Name == "shared").Uid;
    public StorageDocumentTarget Target(ResourceScopeRef consumer) => new(Reference, new(consumer, DocumentStore.Address),
        new(new(DocumentStore.ScopeRef!.Value, DocumentStore.Namespace, DocumentStore.Kind, DocumentStore.Name), DocumentStore.Uid, Collection),
        DocumentStore.Definition.Collections.Single(c => c.Uid == Collection).Policy);
    internal async Task<StructuredIngestionDesign> AdoptAsync(IServiceProvider services, ResourceScopeRef owner, string name,
        SchemaBinding schema, IReadOnlyList<string> properties, string materializationPath = "", SchemaBinding? sharedModel = null,
        IReadOnlyList<PropertySelection>? selectedFields = null, bool pinProfileModel = false)
    {
        var models = services.GetRequiredService<IStructuredModelAuthoring>();
        var draft = new StructuredModelPreviewRequest(schema,
            new(materializationPath, selectedFields ?? properties.Select(property => new PropertySelection(property)).ToArray()), "Record", "Records");
        var preview = await models.PreviewAsync(draft, default);
        Assert.IsNotNull(preview.Model, JsonSerializer.Serialize(preview.Diagnostics));
        Assert.IsNotNull(preview.Mapping, JsonSerializer.Serialize(preview.Diagnostics));
        var spaces = services.GetRequiredService<StoreService>();
        var model = sharedModel ?? InlineSchema(preview.Model.Value, preview.Format, preview.Dialect);
        var profile = Profile(name) with { ExpectedModel = pinProfileModel ? model : null };
        var space = await spaces.CreateAsync(new(name, name, owner, NewProfile: profile), default);
        var adopted = await spaces.AdoptAsync(owner, space.Value.Namespace, space.Value.Name,
            new("1.0.0", preview.Format, model), space.ETag, default);
        var revision = adopted.Value.ModelRevisions.Single();
        return new(new(new(owner, space.Value.Namespace, space.Value.Kind, space.Value.Name), space.Value.Uid, revision.Uid),
            revision.EntitySets.Single().Uid, schema, JsonSerializer.SerializeToElement(preview.Mapping, JsonSerializerOptions.Web));
    }

    internal static SchemaBinding InlineSchema(JsonElement schema, string format = SchemaFormatIds.JsonSchema, string? dialect = null) =>
        new() { Inline = new() { Format = format, Dialect = dialect, Content = schema } };

    public async ValueTask DisposeAsync() { await extension.StopAsync(); await extension.DisposeAsync(); }

    internal static string RequirePostgreSql()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection)) Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the disposable local provider.");
        return connection;
    }

    internal static async Task<StructuredStorageFixture> StartAsync(IServiceProvider services, HttpClient secretClient,
        ResourceScopeRef owner, bool postgres, JsonElement? documentSchema = null,
        Agentstration.Schemas.Contracts.SchemaBinding? schemaBinding = null, bool legacyCollections = true,
        IReadOnlyDictionary<string, string?>? extensionSettings = null, TimeProvider? clock = null)
    {
        var connectionText = postgres ? RequirePostgreSql() : Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        var connection = new NpgsqlConnectionStringBuilder(connectionText ?? "Host=127.0.0.1;Port=1;Database=fixture;Username=fixture;SslMode=Disable");
        if (postgres) await new PostgreSqlDocumentProvider(connection.ConnectionString, Schema).InitializeAsync(default);
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aep:EnrollmentMode"] = "Disabled",
            ["PostgreSqlDocuments:AllowedClients:0"] = "product",
            ["PostgreSqlDocuments:AllowLoopbackWithoutTls"] = "true"
        });
        if (extensionSettings is not null)
            builder.Configuration.AddInMemoryCollection(extensionSettings);
        builder.Services.AddPostgreSqlDocuments(builder.Configuration);
        if (clock is not null) builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        builder.Services.AddAepStaticBearerAuthentication(o => o.AddToken("fixture", "product", Credential));
        var factory = new BindingFactory(postgres, secretClient,
            builder.Configuration.GetSection(AscStructuredIngestionLimits.SectionName).Get<AscStructuredIngestionLimits>(), clock);
        builder.Services.Replace(ServiceDescriptor.Singleton<IAscDocumentAepBindingFactory>(factory));
        var app = builder.Build(); app.MapPostgreSqlDocuments(); await app.StartAsync();
        try
        {
            using var http = new HttpClient(); http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Credential);
            var endpoint = new Uri(app.Urls.Single());
            var manifest = (await http.GetFromJsonAsync<AepManifest>(new Uri(endpoint, AepProtocol.DiscoveryPath), AepProtocol.JsonOptions))!;
            Assert.IsEmpty(AepDescriptorValidator.Validate(manifest));
            var secrets = services.GetRequiredService<SecretManagementService>();
            var suffix = Guid.NewGuid().ToString("N");
            var vault = "documents-vault-" + suffix;
            await secrets.CreateVaultAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Vault,
                ScopeRef = owner,
                Metadata = new() { Name = vault },
                Definition = new() { DisplayName = "Fixture", ProviderType = "local" }
            }, default);
            async Task<string> Secret(string key, string value)
            {
                var name = key + "-" + suffix;
                await secrets.CreateSecretAsync(new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = SecretResourceKinds.Secret,
                    ScopeRef = owner,
                    Metadata = new() { Name = name },
                    Definition = new() { DisplayName = key, Vault = new(vault, owner), Key = key }
                }, default);
                using var bytes = new SecretValue(Encoding.UTF8.GetBytes(value)); await secrets.SetValueExactAsync(owner, name, bytes, default); return name;
            }
            var transportSecret = await Secret("transport", Credential);
            var passwordSecret = await Secret("password", (postgres ? connection.Password : null) ?? "public-disposable-database-fixture");
            var resources = services.GetRequiredService<IResourceStore>();
            var registration = await resources.PutExactAsync(owner, new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                ScopeRef = owner,
                Metadata = new() { Name = "documents-" + suffix },
                Generation = 1,
                Definition = new()
                {
                    DisplayName = "Structured fixture",
                    Endpoint = endpoint,
                    ExpectedExtensionId = PostgreSqlStorageTypes.ExtensionId,
                    AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                    Credential = new(transportSecret, owner)
                }
            }, null, true, default);
            foreach (var provisioner in services.GetServices<IAepEnrollmentResourceProvisioner>().Where(p => p is AepStorageTypeProvisioner or AepEnrollmentConnectedServiceTypeProvisioner))
                await provisioner.ProvisionAsync(registration.Value, manifest, default);
            var ns = ResourceNamespace.Parse(PostgreSqlStorageTypes.ExtensionId);
            var type = (await services.GetRequiredService<StorageTypeManagementService>().GetExactAsync(owner, ns, PostgreSqlStorageTypes.TypeId, default))!.Value;
            var serviceType = (await services.GetRequiredService<ConnectedServiceTypeManagementService>().GetExactAsync(owner, ns, "postgresql", default))!.Value;
            var serviceVersion = serviceType.Definition.Versions.Single();
            var literals = new Dictionary<string, JsonElement>
            {
                ["host"] = JsonSerializer.SerializeToElement(connection.Host),
                ["port"] = JsonSerializer.SerializeToElement(connection.Port),
                ["database"] = JsonSerializer.SerializeToElement(connection.Database),
                ["username"] = JsonSerializer.SerializeToElement(connection.Username)
            };
            var service = (await services.GetRequiredService<ConnectedServiceManagementService>().CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ConnectedServiceResourceKinds.ConnectedService,
                ScopeRef = owner,
                Metadata = new() { Name = "documents-connection-" + suffix },
                Definition = new()
                {
                    DisplayName = "Independent typed exports",
                    Options = Json("{}"),
                    Type = new() { Type = new(serviceType.Name, owner, ns), TypeUid = serviceType.Uid, Version = serviceVersion.Version, SchemaDigest = serviceVersion.SchemaDigest },
                    Bindings = [.. literals.Select(p => new ConnectedServiceValueBinding { InputId = p.Key, Kind = ConnectedServiceBindingKind.Literal, Literal = p.Value }),
                        new() { InputId = "password", Kind = ConnectedServiceBindingKind.Secret,
                            Secret = new(new(ResourceNamespace.Default, SecretResourceKinds.Secret, passwordSecret), owner) }]
                }
            }, default)).Value;
            var version = type.Definition.Versions.Single(v => v.Version == (legacyCollections ? PostgreSqlStorageTypes.LegacyVersion : PostgreSqlStorageTypes.Version));
            var storage = (await services.GetRequiredService<StorageManagementService>().CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.Storage,
                ScopeRef = owner,
                Metadata = new() { Name = "documents-" + suffix },
                Definition = new()
                {
                    DisplayName = "Structured fixture",
                    Type = new()
                    {
                        Type = new(type.Name, owner, ns),
                        TypeUid = type.Uid,
                        Version = version.Version,
                        SchemaDigest = version.SchemaDigest,
                        ContractDigest = version.ContractDigest
                    },
                    ConnectedService = new() { Service = new(service.Address, owner), ServiceUid = service.Uid, Generation = service.Generation },
                    ConnectedServiceType = service.Definition.Type,
                    Bindings = version.Requirements.Select(r => new StorageExportBinding(r.Id, serviceVersion.Exports.Single(e => e.Id == r.Id))).ToArray(),
                    Configuration = Json("{}"),
                    Envelope = Json("""{"get":true,"put":true,"delete":true,"query":true,"publish":true,"queryProfiles":["odata/4.01"]}""")
                }
            }, default)).Value;
            var reference = new StorageRevisionReference(new(owner, storage.Namespace, storage.Kind, storage.Name), storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
            StoreResource? documentStore = null;
            if (legacyCollections)
                documentStore = (await services.GetRequiredService<StoreService>().CreateAsync(new("document-store-" + suffix,
                    "Document Store fixture", owner,
                    Collections: [new() { Name = "shared", DisplayName = "Shared", Schema = documentSchema ?? Schema, SchemaBinding = schemaBinding,
                            Policy = new(Put: true, Delete: true, Publish: true, QueryProfiles: ["odata/4.01"]) },
                            new() { Name = "private", DisplayName = "Private", Schema = Schema,
                                Policy = new(Put: true, QueryProfiles: ["odata/4.01"]) }],
                    NewProfile: ProfileFor(reference, "Document Store fixture")), default)).Value;
            return new(app, storage, reference, documentStore, factory);
        }
        catch { await app.StopAsync(); await app.DisposeAsync(); throw; }
    }

    internal sealed class BindingFactory(bool postgres, HttpClient secrets, AscStructuredIngestionLimits? limits = null,
        TimeProvider? clock = null) : IAscDocumentAepBindingFactory
    {
        private readonly ConcurrentDictionary<string, MemoryDocumentProvider> providers = new(StringComparer.Ordinal);
        public int Configurations { get; private set; }
        public HttpClient SecretClient { get; set; } = secrets;
        public bool UseWrongDocumentSchema { get; set; }
        public AscDocumentError? Failure { get; set; }
        public AepStorageBindingRequest? Last { get; private set; }
        public IReadOnlyList<AepStorageTypeContribution> Contributions => PostgreSqlStorageTypes.Contributions;
        public Func<AepStorageBindingRequest, CancellationToken, Task>? BeforeBindAsync { get; set; }

        public async ValueTask<AscDocumentBinding> CreateAsync(AepStorageBindingRequest request, ClaimsPrincipal caller, CancellationToken ct)
        {
            Configurations++; Last = request;
            if (BeforeBindAsync is { } beforeBind) await beforeBind(request, ct);
            if (Failure is { } failure)
                throw new AscException(failure.Code, failure.Message) { ProviderFailure = failure.ProviderFailure };
            var production = new PostgreSqlBindingFactory(new Options(), new Clients(SecretClient), clock, limits);
            var binding = await production.CreateAsync(request, caller, ct);
            if (postgres) return binding;
            if (binding.ModelBinding is { } model)
            {
                var csdl = new CsdlDocumentModel(model, limits);
                var recordSchema = JsonSerializer.SerializeToElement(ODataRecordSchema.ObjectSchema(csdl.Query.RootType));
                var memory = providers.GetOrAdd(model.Target.EntitySetId + ":" + model.Model.Digest, _ => new(recordSchema, clock ?? TimeProvider.System, csdl.Query));
                return binding with { Provider = new MemoryIdentity(memory, (PostgreSqlDocumentProvider)binding.Provider) };
            }
            var declared = request.DocumentCollections!.Value.Deserialize<AscDocumentCollectionDeclaration[]>(AscContract.JsonOptions)!.Single();
            var schema = UseWrongDocumentSchema ? Schema : declared.Schema;
            var legacy = providers.GetOrAdd(declared.Id + ":" + AscDocumentValidation.Digest(schema), _ => new(schema, clock ?? TimeProvider.System));
            return binding with { Provider = new MemoryIdentity(legacy) };
        }
    }
    private sealed class Options : IOptionsMonitor<PostgreSqlOptions>
    {
        public PostgreSqlOptions CurrentValue { get; } = new() { AllowedClients = ["product"], AllowLoopbackWithoutTls = true };
        public PostgreSqlOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PostgreSqlOptions, string?> listener) => null;
    }
    private sealed class Clients(HttpClient client) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(new ForwardingHandler(client), true); }
    private sealed class ForwardingHandler(HttpClient client) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var header in request.Headers) forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (request.Content is not null)
            {
                forwarded.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(ct));
                foreach (var header in request.Content.Headers) forwarded.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return await client.SendAsync(forwarded, ct);
        }
    }
    private sealed class MemoryIdentity(MemoryDocumentProvider inner, PostgreSqlDocumentProvider? modelProvider = null)
        : IAscDocumentProvider, IAscDocumentPublisher, IAscDocumentSubsetProvider, IAscStructuredMaterializer
    {
        public string ProviderId => "postgresql-jsonb";
        public string ProviderVersion => "1.0.0";
        public JsonElement ConfigurationSchema => PostgreSqlStorageTypes.ConfigurationSchema;
        public JsonElement DocumentSchema => modelProvider?.DocumentSchema ?? inner.DocumentSchema;
        public IReadOnlyList<AscQueryProfileDescriptor> QueryProfiles => modelProvider?.QueryProfiles ?? inner.QueryProfiles;
        public IReadOnlyList<AscStructuredCapability> StructuredCapabilities => modelProvider?.StructuredCapabilities ?? [];
        public ValueTask<AscStructuredCheck> CheckModelAsync(AscDocumentContext context, CancellationToken ct) =>
            ModelProvider().CheckModelAsync(context, ct);
        public ValueTask<IReadOnlyList<AscDocumentInput>> MaterializeAsync(AscDocumentContext context, AscStructuredIngest input, CancellationToken ct) =>
            ModelProvider().MaterializeAsync(context, input, ct);

        private PostgreSqlDocumentProvider ModelProvider() => modelProvider
            ?? throw new AscException("unsupported_capability", "This fixture has no adopted Store model.");
        public ValueTask<AscDocument> GetAsync(AscDocumentContext c, AscDocumentGet r, CancellationToken ct) => inner.GetAsync(c, r, ct);
        public ValueTask<AscDocument> PutAsync(AscDocumentContext c, AscDocumentPut r, CancellationToken ct) => inner.PutAsync(c, r, ct);
        public ValueTask<AscDocumentDeleted> DeleteAsync(AscDocumentContext c, AscDocumentDelete r, CancellationToken ct) => inner.DeleteAsync(c, r, ct);
        public ValueTask<AscDocumentProviderPage> QueryAsync(AscDocumentContext c, AscDocumentQuery r, string? p, CancellationToken ct) => inner.QueryAsync(c, r, p, ct);
        public ValueTask<AscDocumentPublication> PrepareAsync(AscDocumentContext c, AscDocumentPrepare r, CancellationToken ct) => inner.PrepareAsync(c, r, ct);
        public ValueTask<AscDocumentPublication> SealAsync(AscDocumentContext c, AscDocumentPublicationRequest r, CancellationToken ct) => inner.SealAsync(c, r, ct);
        public ValueTask<AscDocumentPublication> InspectAsync(AscDocumentContext c, AscDocumentPublicationRequest r, CancellationToken ct) => inner.InspectAsync(c, r, ct);
        public ValueTask RetireAsync(AscDocumentContext c, AscDocumentPublicationRequest r, CancellationToken ct) => inner.RetireAsync(c, r, ct);
    }
}
