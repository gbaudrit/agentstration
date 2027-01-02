using System.Text;
using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Web.Hosting;

public sealed class BootstrapCompositionLoader
{
    private const int MaximumDeclarations = 512;
    private const long MaximumExpandedBytes = 32 * 1024 * 1024;
    private const string DirectRootLabel = "unit/roots";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly BootstrapProfileCatalog catalog;
    private readonly Func<BootstrapSourceProfileSelection, long, CancellationToken, Task<LoadedBootstrapSelection>> loadSource;
    private readonly Func<BootstrapCatalogUnitPin, ResourceScopeRef, CancellationToken, Task<BootstrapLoadedUnit>> loadUnit;
    private readonly ResourceManifestBindingPreparer bindings;
    private readonly Func<BootstrapPackProfilePin, ResourceScopeRef, long, CancellationToken, Task<LoadedBootstrapProfile>>? loadPack;
    private readonly BootstrapCompositionDependencyPlanner? dependencies;
    private readonly BootstrapAepCompositionReader? aepReader;
    private readonly BootstrapPackCompositionReader? bundledPacks;
    private readonly Func<BootstrapCatalogUnitPin, ResourceScopeRef, CancellationToken, Task<BootstrapLoadedUnit>>? loadProspectiveUnit;

    internal BootstrapCompositionLoader(BootstrapProfileCatalog catalog,
        Func<BootstrapSourceProfileSelection, long, CancellationToken, Task<LoadedBootstrapSelection>> loadSource,
        Func<BootstrapCatalogUnitPin, ResourceScopeRef, CancellationToken, Task<BootstrapLoadedUnit>> loadUnit,
        ResourceManifestBindingPreparer bindings,
        Func<BootstrapPackProfilePin, ResourceScopeRef, long, CancellationToken, Task<LoadedBootstrapProfile>>? loadPack = null,
        BootstrapCompositionDependencyPlanner? dependencies = null,
        BootstrapAepCompositionReader? aepReader = null,
        Func<BootstrapCatalogUnitPin, ResourceScopeRef, CancellationToken, Task<BootstrapLoadedUnit>>? loadProspectiveUnit = null,
        BootstrapPackCompositionReader? bundledPacks = null)
    {
        this.catalog = catalog;
        this.loadSource = loadSource;
        this.loadUnit = loadUnit;
        this.bindings = bindings;
        this.loadPack = loadPack;
        this.dependencies = dependencies;
        this.aepReader = aepReader;
        this.loadProspectiveUnit = loadProspectiveUnit;
        this.bundledPacks = bundledPacks;
    }

    internal async Task<LoadedBootstrapSelection> LoadAsync(
        BootstrapVersionedComposition composition, BootstrapApplicationTarget? target, CancellationToken cancellationToken,
        bool prepareResources = true, string? variant = null,
        Func<ScopedResourceAddress, string?, CancellationToken, Task<BootstrapCatalogUnitPin?>>? findPolicyUnit = null,
        IReadOnlyList<BootstrapBindingSelection>? profileBindings = null)
    {
        ValidateComposition(composition);
        var targetScope = composition.Scope switch
        {
            BootstrapProfileScope.Instance when target is null => ResourceScopeRef.Instance,
            BootstrapProfileScope.Tenant when target is { TenantId: { } tenant, WorkspaceId: null } && tenant != Guid.Empty
                => ResourceScopeRef.Tenant(tenant),
            BootstrapProfileScope.Workspace when target is { TenantId: { } owner, WorkspaceId: { } workspace }
                && owner != Guid.Empty && workspace != Guid.Empty => ResourceScopeRef.Workspace(workspace),
            _ => throw Invalid("The composition requires a concrete target matching its scope.")
        };
        return await LoadWithScopeAsync(composition, targetScope, prepareResources, prospective: false, variant, cancellationToken, findPolicyUnit, profileBindings);
    }

    internal Task<LoadedBootstrapSelection> InspectWorkspacePlanAsync(BootstrapVersionedComposition composition,
        ResourceScopeRef tenant, string? variant, CancellationToken cancellationToken)
    {
        ValidateComposition(composition);
        if (composition.Scope != BootstrapProfileScope.Workspace || tenant == default || tenant.Kind != ResourceScopeKind.Tenant)
            throw Invalid("A future Workspace plan requires its exact authorized Tenant.");
        return LoadWithScopeAsync(composition, tenant, prepareResources: false, prospective: true, variant, cancellationToken);
    }

    internal async Task<BootstrapProfileSummary> ReadAepProfileSummaryAsync(BootstrapAepProfilePreviewRequest request, ResourceScopeRef target,
        CancellationToken cancellationToken)
    {
        if (aepReader is null || (request.Enrolled is null) == (request.Provisional is null))
            throw Invalid("Choose one exact staged or enrolled AEP profile.");
        if (request.Provisional is { } provisional && BootstrapAepCompositionReader.IsValid(provisional))
            return (await aepReader.ReadProfileAsync(provisional, target, MaximumExpandedBytes, cancellationToken)).Native.Summary;
        if (request.Enrolled is { } enrolled && BootstrapAepCompositionReader.IsValid(enrolled))
            return (await aepReader.ReadProfileAsync(enrolled, target, MaximumExpandedBytes, cancellationToken)).Native.Summary;
        throw Invalid("The AEP profile does not identify an exact catalogue revision.");
    }

    internal async Task<BootstrapProfileSummary> ReadPackProfileAsync(BootstrapPinnedProfile selection, CancellationToken cancellationToken)
    {
        if (selection is not { Pack: { } pack, LocalProfile: null, Source: null, Aep: null, ProvisionalAep: null })
            throw Invalid("Choose one exact Pack profile.");
        var target = pack.Build?.Owner ?? pack.Selection?.Source?.Selection?.ScopeRef ?? ResourceScopeRef.Instance;
        var profile = await (loadPack ?? throw Invalid("Pack profile selection is unavailable."))
            (pack, target, MaximumExpandedBytes, cancellationToken);
        if (selection.Version != profile.Summary.Version || selection.Digest != profile.Summary.Digest)
            throw Invalid("The Pack profile differs from its selected immutable version and digest.");
        return profile.Summary;
    }

    private void ValidateComposition(BootstrapVersionedComposition composition)
    {
        if (composition.Format != BootstrapCompositionContract.Format || !Enum.IsDefined(composition.Scope)
            || composition.Profiles is null || composition.UnitRoots is null
            || composition.Profiles.Count > catalog.MaximumSelectedProfiles || composition.UnitRoots.Count > MaximumDeclarations
            || composition.Profiles.Count == 0 && composition.UnitRoots.Count == 0)
            throw Invalid("Choose a supported composition format and a bounded ordered set of profile revisions or unit roots.");
    }

    private async Task<LoadedBootstrapSelection> LoadWithScopeAsync(BootstrapVersionedComposition composition, ResourceScopeRef targetScope,
        bool prepareResources, bool prospective, string? variant, CancellationToken cancellationToken,
        Func<ScopedResourceAddress, string?, CancellationToken, Task<BootstrapCatalogUnitPin?>>? findPolicyUnit = null,
        IReadOnlyList<BootstrapBindingSelection>? profileBindings = null)
    {
        var retained = new List<LoadedBootstrapSelection>();
        try
        {
            return await LoadCoreAsync(composition, targetScope, retained, prepareResources, prospective, variant, findPolicyUnit, profileBindings, cancellationToken);
        }
        catch (Exception exception)
        {
            foreach (var source in retained) await source.DisposeAsync();
            if (exception is ResourceValidationException resource)
                throw new DeclarativeBootstrapException($"A composition unit failed validation ({string.Join(", ", resource.Issues.Select(issue => issue.Code).Distinct())}).", resource);
            if (exception is SourceValidationException sourceError)
                throw new DeclarativeBootstrapException($"A composition Source pin failed validation ({sourceError.Code}).", sourceError);
            if (exception is AepProtocolException aepError)
                throw new DeclarativeBootstrapException($"A composition AEP pin failed validation ({aepError.Code}).", aepError);
            if (exception is AepEnrollmentException enrollment)
                throw new DeclarativeBootstrapException(enrollment.Code, enrollment);
            if (exception is BootstrapDependencyException dependency)
                throw new DeclarativeBootstrapException($"A composition dependency is unavailable ({dependency.Code}).", dependency);
            if (exception is ResourceNotFoundException)
                throw new DeclarativeBootstrapException("An exact resource or Source pin in the composition is unavailable.", exception);
            throw;
        }
    }

    private async Task<LoadedBootstrapSelection> LoadCoreAsync(
        BootstrapVersionedComposition composition, ResourceScopeRef target,
        List<LoadedBootstrapSelection> retained, bool prepareResources, bool prospective, string? variant,
        Func<ScopedResourceAddress, string?, CancellationToken, Task<BootstrapCatalogUnitPin?>>? findPolicyUnit,
        IReadOnlyList<BootstrapBindingSelection>? profileBindings, CancellationToken cancellationToken)
    {
        var profiles = new List<LoadedBootstrapProfile>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var profilePins = new Dictionary<string, BootstrapPinnedProfile>(StringComparer.Ordinal);
        var candidates = composition.DependencyCandidates;
        if (candidates is { } && !prepareResources && !prospective)
            throw Invalid("Version registration cannot declare additional dependency candidates.");
        var declared = composition.UnitRoots.Count + (candidates?.Count ?? 0);
        CheckBudget(declared, 0);
        long length = 0;
        foreach (var pin in composition.Profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pin is null || !HasSingleOrigin(pin.LocalProfile is not null, pin.Source is not null, pin.Pack is not null,
                pin.Aep is not null, pin.ProvisionalAep is not null)
                || string.IsNullOrEmpty(pin.Version) || !ProfileDigest(pin.Digest)
                || !(pin.Pack is null ? BootstrapProfileCatalog.IsVersion(pin.Version) : SourceSemanticVersion.TryParse(pin.Version, out _)))
                throw Invalid("Each profile requires one exact Local, Source, Pack or enrolled AEP selection, a version and a content digest.");
            if (pin.Aep is { } aepPin && (!BootstrapAepCompositionReader.IsValid(aepPin) || aepPin.Version != pin.Version))
                throw Invalid("An AEP profile requires an exact installation, catalogue release, profile version, locale and digest.");
            if (pin.ProvisionalAep is { } provisionalPin && (!BootstrapAepCompositionReader.IsValid(provisionalPin)
                || provisionalPin.Version != pin.Version))
                throw Invalid("A provisional AEP profile requires an exact stage, catalogue release, profile version, locale and digest.");
            if ((pin.Aep is not null || pin.ProvisionalAep is not null) && !prepareResources && !prospective)
                throw Invalid("AEP profiles are available through composition preview.");
            LoadedBootstrapProfile profile;
            BootstrapSourceProvenance? origin = null;
            BootstrapAepProfileEvidence? aep = null;
            BootstrapProvisionalAepProfileEvidence? provisional = null;
            string? aepIndexDigest = null;
            if (pin.Source is { } source)
            {
                var loaded = await loadSource(source, MaximumExpandedBytes - length, cancellationToken);
                retained.Add(loaded);
                profile = loaded.Profiles.Single();
                origin = loaded.SourceProvenance ?? throw Invalid("The selected Source profile has no verified provenance.");
            }
            else if (pin.Pack is { } pack)
                profile = await (loadPack ?? throw Invalid("Pack profile selection is unavailable."))(
                    pack, target, MaximumExpandedBytes - length, cancellationToken);
            else if (pin.Aep is { } aepProfile)
                (profile, aep, aepIndexDigest) = await (aepReader ?? throw Invalid("AEP profile selection is unavailable."))
                    .ReadProfileAsync(aepProfile, target, MaximumExpandedBytes - length, cancellationToken);
            else if (pin.ProvisionalAep is { } stagedProfile)
                (profile, provisional, aepIndexDigest) = await (aepReader ?? throw Invalid("AEP profile selection is unavailable."))
                    .ReadProfileAsync(stagedProfile, target, MaximumExpandedBytes - length, cancellationToken);
            else
                profile = await catalog.LoadPinnedAsync(pin.LocalProfile!, MaximumExpandedBytes - length, cancellationToken);
            if (pin.Version != profile.Summary.Version || pin.Digest != profile.Summary.Digest)
                throw Invalid($"Bootstrap profile '{profile.Summary.Name}' does not match the selected immutable version and digest.");
            if (profile.Summary.Scope != composition.Scope || !names.Add(profile.Summary.Name))
                throw Invalid($"Bootstrap profile '{profile.Summary.Name}' has an incompatible scope or an ambiguous composition name.");
            profilePins.Add(profile.Summary.Name, pin);
            var unitRoots = profile.Summary.UnitRoots ?? [];
            declared += profile.Resources.Count + unitRoots.Count
                + (profile.Summary.Infrastructure?.Variants.Sum(choice => choice.UnitRoots?.Count ?? 0) ?? 0);
            length += profile.ByteCount;
            CheckBudget(declared, length);
            if (aep is not null)
                unitRoots = BootstrapAepCompositionReader.ResolveProfileUnitRoots(unitRoots, aep.Pin.Catalogue, aepIndexDigest, composition.UnitRoots);
            else if (provisional is not null)
                unitRoots = BootstrapAepCompositionReader.ResolveProfileUnitRoots(unitRoots, provisional.Pin.Catalogue, aepIndexDigest, composition.UnitRoots);
            var packIntent = pin.Pack is null ? (BootstrapPackDistributionIntent?)null : BootstrapPackDistributionIntent.PackDeployment;
            var revisionDigest = aep is not null
                ? Digest(new { composition.Format, profile.Summary.Scope, profile.Summary.Name, pin.Version, pin.Digest, Aep = aep })
                : provisional is not null
                    ? Digest(new { composition.Format, profile.Summary.Scope, profile.Summary.Name, pin.Version, pin.Digest, ProvisionalAep = provisional })
                : pin.Pack is null
                    ? Digest(new { composition.Format, profile.Summary.Scope, profile.Summary.Name, pin.Version, pin.Digest, Source = origin })
                    : Digest(new { composition.Format, profile.Summary.Scope, profile.Summary.Name, pin.Version, pin.Digest, Pack = pin.Pack, PackIntent = packIntent });
            var revision = new BootstrapProfileRevisionEvidence(profile.Summary.Name, pin.Version, pin.Digest,
                revisionDigest, origin, unitRoots)
            { Pack = pin.Pack, PackIntent = packIntent, Aep = aep, ProvisionalAep = provisional };
            profiles.Add(profile with
            {
                CompositionRevision = revision,
                VariantOverride = pin.Variant,
                AepIndexDigest = aepIndexDigest
            });
        }

        if (prepareResources || prospective)
        {
            if (profiles.Any(profile => profile.Resources.Any(IsBundledPack)))
            {
                if (profiles.Any(profile => profile.Summary.Infrastructure is not null))
                    profiles = BootstrapVariantSelection.Select(profiles, variant, out _).ToList();
                var expanded = new List<LoadedBootstrapProfile>();
                foreach (var profile in profiles)
                {
                    expanded.Add(profile with { Resources = profile.Resources.Where(resource => !IsBundledPack(resource)).ToArray() });
                    foreach (var resource in profile.Resources.Where(IsBundledPack))
                    {
                        var request = profilePins[profile.Summary.Name];
                        var bundled = await (bundledPacks ?? throw Invalid("Bundled Pack selection is unavailable."))
                            .ExpandBundledPackAsync(request, profile, resource, MaximumExpandedBytes - length, cancellationToken);
                        if (!names.Add(bundled.Summary.Name))
                            throw Invalid("The bundled Pack has a profile name already selected by the composition.");
                        declared += bundled.Resources.Count;
                        length += bundled.ByteCount;
                        CheckBudget(declared, length);
                        expanded.Add(bundled);
                    }
                }
                profiles = expanded;
            }
            profiles = BootstrapVariantSelection.Select(profiles, variant, out _).ToList();
        }
        for (var index = 0; index < profiles.Count; index++)
        {
            var profile = profiles[index];
            if (profile.SelectedVariant is not { UnitRoots: { Count: > 0 } activeRoots } active) continue;
            var exact = profile.CompositionRevision switch
            {
                { Aep: { } aep } => BootstrapAepCompositionReader.ResolveProfileUnitRoots(activeRoots, aep.Pin.Catalogue,
                    profile.AepIndexDigest, composition.UnitRoots),
                { ProvisionalAep: { } staged } => BootstrapAepCompositionReader.ResolveProfileUnitRoots(activeRoots, staged.Pin.Catalogue,
                    profile.AepIndexDigest, composition.UnitRoots),
                _ => activeRoots
            };
            profiles[index] = profile with { SelectedVariant = active with { UnitRoots = exact } };
        }
        var profileUnits = profiles.SelectMany(BootstrapVariantSelection.UnitRoots).ToArray();
        foreach (var root in profileUnits)
            if (root is null) throw Invalid("A profile unit root requires an exact catalogue pin.");
        var allPins = profileUnits.Select(root => root.Pin).Concat(composition.UnitRoots).ToArray();
        var selectablePins = allPins.Concat(candidates ?? []).ToHashSet();
        foreach (var pin in selectablePins) ValidatePin(pin);
        var selected = ReadSelections(composition.Selections, selectablePins);
        var overrides = MergeOverrides(profileUnits);
        if (prospective)
        {
            var inspected = new List<BootstrapProspectiveRoot>();
            var verified = new Dictionary<BootstrapCatalogUnitPin, BootstrapProspectiveRoot>();
            var eligible = (candidates ?? []).Distinct().ToLookup(pin => new ResourceAddress(pin.Reference.Manifest.Namespace,
                pin.Reference.Manifest.Kind, pin.Reference.Manifest.Name));
            foreach (var profile in profiles)
                foreach (var source in profile.Resources)
                    inspected.Add(new(source.Resource, new(Digest(source.Resource), null, null, null, Pack: profile.CompositionRevision?.Pack),
                        profile.Summary.Name));
            foreach (var pin in allPins.Distinct())
                inspected.Add(await InspectAsync(pin, cancellationToken));
            return new(profiles.AsReadOnly(), retainedSources: retained.AsReadOnly())
            {
                ProspectiveRoots = inspected.AsReadOnly(),
                ReadProspectiveCandidates = ReadEligibleAsync
            };

            async Task<BootstrapProspectiveRoot> InspectAsync(BootstrapCatalogUnitPin pin, CancellationToken token)
            {
                if (verified.TryGetValue(pin, out var cached)) return cached;
                var unit = await ReadPinnedUnitAsync(pin, target, token, prospective: true);
                var prepared = bindings.PrepareSymbolic(unit.Manifest, overrides.GetValueOrDefault(pin), selected.GetValueOrDefault(pin));
                length += Math.Max(Encoding.UTF8.GetByteCount(unit.Manifest.Manifest.GetRawText()),
                    Encoding.UTF8.GetByteCount(prepared.Document.Definition.GetRawText()));
                CheckBudget(declared, length);
                var root = new BootstrapProspectiveRoot(prepared.Document, new(pin.ContentDigest, pin, unit.Source, prepared.EvidenceDigest,
                    unit.Manifest.Entry.ManagementIntent), null);
                verified.Add(pin, root);
                return root;
            }

            async Task<IReadOnlyList<BootstrapProspectiveRoot>> ReadEligibleAsync(ResourceAddress address, CancellationToken token)
            {
                var result = new List<BootstrapProspectiveRoot>();
                foreach (var pin in eligible[address])
                {
                    token.ThrowIfCancellationRequested();
                    try { result.Add(await InspectAsync(pin, token)); }
                    catch (Exception exception) when (exception is Agentstration.Identity.Contracts.AuthorizationDeniedException
                        or ResourceScopeAccessDeniedException or ResourceValidationException or SourceValidationException)
                    {
                        // Denied and missing publications cannot be used to expand a prospective target.
                    }
                    if (result.Count > 1) break;
                }
                return result;
            }
        }
        if (!prepareResources)
        {
            if (allPins.Any(pin => pin.Aep is not null || pin.ProvisionalAep is not null))
                throw Invalid("AEP unit roots are available through composition preview.");
            foreach (var pin in allPins)
            {
                var loaded = await ReadPinnedUnitAsync(pin, target, cancellationToken);
                length += Encoding.UTF8.GetByteCount(loaded.Manifest.Manifest.GetRawText());
                CheckBudget(declared, length);
            }
            return new(profiles.AsReadOnly(), retainedSources: retained.AsReadOnly());
        }
        var loadedUnits = new Dictionary<BootstrapCatalogUnitPin, (BootstrapResourceDocument Resource, BootstrapCompositionRootEvidence Evidence, int Length)>();
        var merged = new Dictionary<ScopedResourceAddress, BootstrapCompositionRootEvidence>();
        var roots = new List<BootstrapCompositionRootEvidence>();
        BootstrapPinnedDependencyCatalog? dependencyCatalog = null;
        if (candidates is not null)
        {
            if (dependencies is null) throw Invalid("The Bootstrap dependency planner is not available.");
            var declaredRoots = profiles.SelectMany(profile => profile.Resources).Select(source =>
                    new ScopedResourceAddress(target, source.Resource.Metadata.Namespace, source.Resource.Kind, source.Resource.Metadata.Name))
                .Concat(allPins.Select(pin => new ScopedResourceAddress(target, pin.Reference.Manifest.Namespace,
                    pin.Reference.Manifest.Kind, pin.Reference.Manifest.Name))).ToHashSet();
            dependencyCatalog = new(target, candidates, selected, declaredRoots, ReadDependencyAsync, bindings, ChargeBytes, findPolicyUnit);
        }

        async Task<BootstrapLoadedUnit> ReadDependencyAsync(BootstrapCatalogUnitPin pin, ResourceScopeRef scope, CancellationToken token)
        {
            var loaded = await ReadPinnedUnitAsync(pin, scope, token);
            ChargeBytes(Encoding.UTF8.GetByteCount(loaded.Manifest.Manifest.GetRawText()));
            return loaded;
        }

        void ChargeBytes(int bytes)
        {
            length += bytes;
            CheckBudget(declared, length);
        }

        async Task<BootstrapResourceSource?> AddUnitAsync(BootstrapCatalogUnitPin pin, string label)
        {
            if (!loadedUnits.TryGetValue(pin, out var unit))
            {
                var loaded = await ReadPinnedUnitAsync(pin, target, cancellationToken);
                var manifest = loaded.Manifest;
                var prepared = dependencyCatalog is null
                    ? await bindings.PrepareAsync(manifest, target, overrides.GetValueOrDefault(pin), selected.GetValueOrDefault(pin), cancellationToken)
                    : await bindings.PrepareForGraphAsync(manifest, target, overrides.GetValueOrDefault(pin), selected.GetValueOrDefault(pin),
                        dependencyCatalog, cancellationToken);
                var evidence = new BootstrapCompositionRootEvidence(prepared.Target, pin.ContentDigest, pin, loaded.Source,
                    loaded.Source is null && pin.Aep is null && pin.ProvisionalAep is null ? null : manifest.Entry.Path,
                    manifest.Entry.ManagementIntent, prepared.EvidenceDigest);
                unit = (prepared.Document, evidence, Math.Max(Encoding.UTF8.GetByteCount(manifest.Manifest.GetRawText()),
                    Encoding.UTF8.GetByteCount(prepared.Document.Definition.GetRawText())));
                loadedUnits.Add(pin, unit);
            }
            length += unit.Length;
            CheckBudget(declared, length);
            if (merged.TryGetValue(unit.Evidence.Target, out var prior))
                return prior == unit.Evidence ? null : throw Conflict(unit.Evidence.Target);
            merged.Add(unit.Evidence.Target, unit.Evidence);
            roots.Add(unit.Evidence);
            return new(unit.Resource, $"{label}/{unit.Resource.Kind}/{unit.Resource.Metadata.Name}");
        }

        for (var index = 0; index < profiles.Count; index++)
        {
            var profile = profiles[index];
            var resources = profile.Resources.ToList();
            foreach (var inline in profile.Resources)
            {
                var address = new ScopedResourceAddress(target, inline.Resource.Metadata.Namespace, inline.Resource.Kind, inline.Resource.Metadata.Name);
                var evidence = new BootstrapCompositionRootEvidence(address, Digest(inline.Resource));
                if (!merged.TryAdd(address, evidence)) throw Conflict(address);
                roots.Add(evidence);
            }
            foreach (var root in BootstrapVariantSelection.UnitRoots(profile))
                if (await AddUnitAsync(root.Pin, profile.Summary.Name) is { } resource)
                    resources.Add(resource);
            profiles[index] = profile with { Resources = resources.AsReadOnly() };
        }

        var direct = new List<BootstrapResourceSource>();
        foreach (var pin in composition.UnitRoots)
            if (await AddUnitAsync(pin, DirectRootLabel) is { } resource)
                direct.Add(resource);
        var revisions = profiles.Select(profile => profile.CompositionRevision!).ToArray();
        var activeVariant = BootstrapVariantSelection.Active(profiles);
        var digest = activeVariant is null
            ? Digest(new { composition.Format, Target = target, Profiles = revisions, Roots = roots })
            : Digest(new { composition.Format, Target = target, Profiles = revisions, Roots = roots, ActiveVariant = activeVariant });
        if (direct.Count > 0)
            profiles.Add(new(new(DirectRootLabel, "Unit roots", null, composition.Scope, 0, direct.Count, digest, []),
                string.Empty, direct.AsReadOnly())
            { UnitOnly = true });
        var dependencyEvidence = dependencyCatalog is null ? null
            : await dependencies!.ResolveAsync(target, profiles, dependencyCatalog, cancellationToken, profileBindings);
        if (dependencyEvidence is not null)
            digest = Digest(new { CompositionDigest = digest, Dependencies = dependencyEvidence });
        return new(profiles.AsReadOnly(), retainedSources: retained.AsReadOnly())
        {
            CompositionScope = composition.Scope,
            Composition = new(composition.Format, digest, revisions, roots.AsReadOnly()) { Dependencies = dependencyEvidence },
            DependencyDocuments = dependencyCatalog?.Resolved
        };
    }

    private async Task<BootstrapLoadedUnit> ReadPinnedUnitAsync(
        BootstrapCatalogUnitPin pin, ResourceScopeRef target, CancellationToken cancellationToken, bool prospective = false)
    {
        var read = prospective ? loadProspectiveUnit : loadUnit;
        var loaded = pin.ProvisionalAep is not null
            ? await (aepReader ?? throw Invalid("A provisional AEP catalogue is unavailable.")).ReadUnitAsync(pin, target, cancellationToken)
            : await (read ?? throw Invalid("Prospective catalogue reads are unavailable."))(pin, target, cancellationToken);
        var manifest = loaded.Manifest;
        if (manifest.Catalog != new ResourceManifestCatalogPin(pin.Reference.Catalog, pin.IndexDigest)
            || manifest.Entry.Identity != pin.Reference.Manifest || manifest.Entry.ContentDigest != pin.ContentDigest
            || manifest.Entry.CanonicalDigest != pin.CanonicalDigest)
            throw Invalid("A unit does not match its selected catalogue identity or digest.");
        return loaded;
    }

    private static bool IsBundledPack(BootstrapResourceSource source) => source.Resource.Kind == PackBootstrapKinds.PackInstallation;

    private static Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>> MergeOverrides(
        IReadOnlyList<BootstrapProfileUnitRoot> roots)
    {
        var result = new Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>>();
        foreach (var unit in roots.GroupBy(root => root.Pin))
        {
            var bindings = new Dictionary<string, ResourceManifestBindingSelection>(StringComparer.Ordinal);
            var digests = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var profileRoot in unit)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                var profilePins = new Dictionary<string, BootstrapPinnedProfile>(StringComparer.Ordinal);
                foreach (var choice in profileRoot.Bindings ?? [])
                {
                    if (choice?.Name is null || choice.Value is null || !names.Add(choice.Name)
                        || choice.Value.Reference is { } reference && reference.ScopeRef == default)
                        throw Invalid("A profile unit root requires unique named binding overrides.");
                    var digest = Digest(choice.Value);
                    if (digests.TryGetValue(choice.Name, out var prior) && prior != digest)
                        throw Invalid($"Selected profiles disagree on a unit binding '{choice.Name}'.");
                    digests[choice.Name] = digest;
                    bindings[choice.Name] = choice;
                }
            }
            result.Add(unit.Key, bindings.Values.OrderBy(binding => binding.Name, StringComparer.Ordinal).ToArray());
        }
        return result;
    }

    private static Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>> ReadSelections(
        IReadOnlyList<BootstrapUnitBindingSelections>? selections, IReadOnlySet<BootstrapCatalogUnitPin> pins)
    {
        var result = new Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>>();
        if (selections is null) return result;
        if (selections.Count > MaximumDeclarations)
            throw Invalid("The composition exceeds its limit of selected unit bindings.");
        foreach (var selection in selections)
            if (selection?.Pin is null || selection.Bindings is null || !pins.Contains(selection.Pin)
                || !result.TryAdd(selection.Pin, selection.Bindings))
                throw Invalid("Unit binding selections must refer to one declared catalogue pin without peer conflicts.");
        return result;
    }

    private static void ValidatePin(BootstrapCatalogUnitPin? pin)
    {
        if (pin?.Reference is not { Catalog: not null, Manifest: not null }
            || !HasSingleOrigin(pin.LocalInstallationUid is not null, pin.Source is not null, pin.Aep is not null, pin.ProvisionalAep is not null)
            || pin.LocalInstallationUid == Guid.Empty
            || !CatalogDigest(pin.IndexDigest) || !CatalogDigest(pin.ContentDigest) || !CatalogDigest(pin.CanonicalDigest))
            throw Invalid("Each unit root requires a fully qualified reference, digest pins and one concrete origin.");
        if (pin.Source is { } source && (source.Selection is not { } selection || source.SourceUid == Guid.Empty
            || selection.ScopeRef == default || selection.SourceVersionUid == Guid.Empty || selection.SnapshotUid == Guid.Empty
            || selection.CatalogKind != SourceCatalogKinds.ResourceManifest || selection.CatalogName != pin.Reference.Catalog.Name
            || !ProfileDigest(source.SnapshotDigest)))
            throw Invalid("A Source unit requires an exact Source Version, Channel Snapshot and catalogue pin.");
        if (pin.Aep is { } aep && (!BootstrapAepCompositionReader.IsValid(aep)
            || pin.Reference.Catalog.Provider != $"aep.{aep.Installation.ExtensionId}"))
            throw Invalid("An AEP unit requires an exact enrolled installation and catalogue release for its logical provider.");
        if (pin.ProvisionalAep is { } staged && (!BootstrapAepCompositionReader.IsValid(staged)
            || pin.Reference.Catalog.Provider != $"aep.{staged.Installation.ExtensionId}"))
            throw Invalid("A provisional AEP unit requires an exact stage and catalogue release for its logical provider.");
    }

    private static bool HasSingleOrigin(params bool[] origins) => origins.Count(present => present) == 1;

    private static void CheckBudget(int declarations, long length)
    {
        if (declarations > MaximumDeclarations || length > MaximumExpandedBytes)
            throw Invalid("The composition exceeds 512 resource declarations or 32 MiB of expanded content.");
    }

    private static bool CatalogDigest(string? digest) =>
        digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) && ProfileDigest(digest[7..]);

    private static bool ProfileDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(value => value is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Digest<T>(T value) => ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(value, Json));

    private static DeclarativeBootstrapException Invalid(string message) => new(message);

    private static DeclarativeBootstrapException Conflict(ScopedResourceAddress address) =>
        new($"Bootstrap composition contains incompatible declarations for '{address}'.");
}
