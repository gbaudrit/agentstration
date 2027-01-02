import { formAdoptionCoverage, type FormAdoptionCoverage } from './form-adoption-coverage.js';

export type ProductHost = 'console' | 'workplace';
export type SurfaceCoverageState = 'covered' | 'partial' | 'planned';

export interface ApplicationSurface {
  id: string;
  host: ProductHost;
  source: string;
  routes: readonly string[];
  fixtureKeys: readonly string[];
  pageObject: string;
  journey?: string;
  specification: string;
  coverage: SurfaceCoverageState;
  trackingIssue?: number;
  /** Independent field-contract evidence; does not upgrade business journey coverage. */
  formContract?: FormAdoptionCoverage;
  /** Additional maintained assertions on this route; never another route declaration. */
  relatedSpecifications?: readonly string[];
}

const consolePages = 'src/Agentstration.Console.Components/Components/Pages';
const razorPages = 'src/Agentstration.Web/Pages';
const workplacePages = 'src/Agentstration.Workplace.Web/Components/Pages';

function planned(
  id: string,
  source: string,
  routes: readonly string[],
  trackingIssue: number,
  fixtureKeys: readonly string[] = [],
  host: ProductHost = 'console',
): ApplicationSurface {
  return {
    id,
    host,
    source,
    routes,
    fixtureKeys,
    pageObject: `src/pages/${id}.page.ts`,
    specification: `tests/${id}.spec.ts`,
    coverage: 'planned',
    trackingIssue,
  };
}

function coveredDistribution(
  id: string,
  source: string,
  routes: readonly string[],
  fixtureKeys: readonly string[] = [],
  journey?: string,
): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys,
    pageObject: 'src/pages/distribution.page.ts',
    ...(journey ? { journey } : {}),
    specification: 'tests/distribution.spec.ts',
    coverage: 'covered',
  };
}

function coveredFlow(
  id: string,
  source: string,
  routes: readonly string[],
  fixtureKeys: readonly string[] = [],
  journey?: string,
): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys,
    pageObject: 'src/pages/flow-observability.page.ts',
    ...(journey ? { journey } : {}),
    specification: 'tests/flow-observability.spec.ts',
    coverage: 'covered',
  };
}

function coveredConsoleAdministration(
  id: string,
  source: string,
  routes: readonly string[],
  fixtureKeys: readonly string[] = [],
  journey = 'inspect-console-administration',
): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys,
    pageObject: 'src/pages/console-administration.page.ts', journey,
    specification: 'tests/console-administration.spec.ts', coverage: 'covered',
  };
}

function coveredOperations(id: string, source: string, routes: readonly string[]): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys: [],
    pageObject: 'src/pages/operations.page.ts',
    specification: 'tests/operations.spec.ts', coverage: 'covered',
  };
}

function partialResourceAdministration(
  id: string,
  source: string,
  routes: readonly string[],
  trackingIssue: number,
  fixtureKeys: readonly string[] = [],
): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys,
    pageObject: 'src/pages/resource-administration.page.ts',
    journey: 'inspect-resource-administration',
    specification: 'tests/resource-administration.spec.ts',
    coverage: 'partial', trackingIssue,
  };
}

function coveredModelAdministration(id: string, source: string, routes: readonly string[], fixtureKeys: readonly string[] = []): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys,
    pageObject: 'src/pages/model-administration.page.ts',
    journey: 'exercise-model-administration',
    specification: 'tests/model-administration.spec.ts', coverage: 'covered',
  };
}

function coveredOperationalTriggers(
  id: string,
  source: string,
  routes: readonly string[],
  fixtureKeys: readonly string[] = [],
): ApplicationSurface {
  return {
    id, host: 'console', source, routes, fixtureKeys,
    pageObject: 'src/pages/operational-triggers.page.ts',
    journey: 'exercise-operational-triggers',
    specification: 'tests/operational-triggers.spec.ts', coverage: 'covered',
  };
}

function lifecycleSurface(id: string, component: string, routes: readonly string[], issueNumber: number, fixtureKeys: readonly string[] = []): ApplicationSurface {
  return {
    id, host: 'console', source: `${consolePages}/${component}.razor`, routes, fixtureKeys,
    pageObject: 'src/pages/source-lifecycle.page.ts', specification: 'tests/source-lifecycle.spec.ts',
    journey: issueNumber === 731 ? 'administer-data-sources' : 'project-knowledge-sources',
    coverage: 'covered',
  };
}

const baseApplicationSurfaces: readonly ApplicationSurface[] = [
  {
    id: 'console-conversations', host: 'console', source: `${consolePages}/ConsoleConversations.razor`,
    routes: ['/conversations'], fixtureKeys: [], pageObject: 'src/pages/console-entry-interaction.page.ts',
    specification: 'tests/console-entry-interaction.spec.ts', coverage: 'covered',
  },
  {
    id: 'console-entry-interaction', host: 'console', source: `${consolePages}/ConsoleEntryInteraction.razor`,
    routes: ['/entry-interactions/{WorkspaceId:guid}/{EntryNamespace}/{EntryName}'], fixtureKeys: ['workspaceId', 'entryNamespace', 'entryName'],
    pageObject: 'src/pages/console-entry-interaction.page.ts', specification: 'tests/console-entry-interaction.spec.ts', coverage: 'covered',
  },
  coveredModelAdministration('model-details', `${consolePages}/ModelDetails.razor`, ['/models/{Name}'], ['name']),
  {
    id: 'parameter-editor', host: 'console', source: `${consolePages}/ParameterEditor.razor`,
    routes: ['/parameters/new', '/parameters/{Name}'], fixtureKeys: ['name'],
    pageObject: 'src/pages/shared-forms.page.ts', specification: 'tests/shared-forms.spec.ts', coverage: 'partial', trackingIssue: 1128,
  },
  {
    id: 'parameters', host: 'console', source: `${consolePages}/Parameters.razor`, routes: ['/parameters'], fixtureKeys: [],
    pageObject: 'src/pages/resource-administration.page.ts', specification: 'tests/resource-administration.spec.ts', coverage: 'partial', trackingIssue: 1121,
  },
  {
    id: 'tool-category-editor', host: 'console', source: `${consolePages}/ToolCategoryEditor.razor`,
    routes: ['/tools/categories/new', '/tools/categories/{Name}'], fixtureKeys: ['name'],
    pageObject: 'src/pages/shared-forms.page.ts', specification: 'tests/shared-forms.spec.ts', coverage: 'partial', trackingIssue: 1128,
  },
  {
    id: 'tool-categories', host: 'console', source: `${consolePages}/ToolCategories.razor`, routes: ['/tools/categories'], fixtureKeys: [],
    pageObject: 'src/pages/resource-administration.page.ts', specification: 'tests/resource-administration.spec.ts', coverage: 'partial', trackingIssue: 1121,
  },
  planned('resource-lifecycle-inventory', `${consolePages}/ResourceLifecycleInventory.razor`, ['/resource-lifecycle'], 1624),
  coveredDistribution('resource-plans', `${consolePages}/ResourcePlans.razor`, ['/resource-plans']),
  coveredDistribution('resource-plan-details', `${consolePages}/ResourcePlanDetails.razor`, ['/resource-plans/{Id:guid}'], ['id']),
  {
    id: 'console-home', host: 'console', source: `${consolePages}/Home.razor`, routes: ['/'], fixtureKeys: [],
    pageObject: 'src/pages/product.pages.ts', journey: 'authenticate-console',
    specification: 'tests/console-authentication.spec.ts', coverage: 'covered',
  },
  {
    id: 'login', host: 'console', source: `${razorPages}/Login.cshtml`, routes: ['/login'], fixtureKeys: [],
    pageObject: 'src/pages/login.page.ts', journey: 'authenticate-console',
    specification: 'tests/console-authentication.spec.ts', coverage: 'covered',
  },
  {
    id: 'organization-workspaces', host: 'console', source: `${consolePages}/OrganizationWorkspaces.razor`,
    routes: ['/settings/organization/workspaces', '/settings/organization/structure'], fixtureKeys: [], pageObject: 'src/pages/organization-workspaces.page.ts',
    journey: 'exercise-organization-structure', specification: 'tests/organization-structure.spec.ts', coverage: 'covered',
  },
  {
    id: 'agent-editor', host: 'console', source: `${consolePages}/AgentEditor.razor`,
    routes: ['/agents/new', '/agents/{Name}'], fixtureKeys: ['name'], pageObject: 'src/pages/schema-contracts.page.ts',
    journey: 'exercise-schema-contract-bindings', specification: 'tests/schema-contract-bindings.spec.ts', coverage: 'covered',
  },
  {
    id: 'new-flow', host: 'console', source: `${consolePages}/NewFlow.razor`, routes: ['/flows/new'], fixtureKeys: [],
    pageObject: 'src/pages/flow-editor.page.ts', journey: 'create-handoff-flow',
    specification: 'tests/create-flow-entry.spec.ts', coverage: 'covered',
  },
  {
    id: 'flow-orchestration-editor', host: 'console', source: `${consolePages}/FlowOrchestrationEditor.razor`,
    routes: ['/flows/{FlowId}/orchestration', '/namespaces/{FlowNamespace}/flows/{FlowId}/orchestration'],
    fixtureKeys: ['flowId', 'flowNamespace'], pageObject: 'src/pages/flow-editor.page.ts',
    journey: 'create-handoff-flow', specification: 'tests/create-flow-entry.spec.ts', coverage: 'covered',
  },
  {
    id: 'entry-editor', host: 'console', source: `${consolePages}/EntryEditor.razor`,
    routes: ['/entries/{Name}', '/namespaces/{EntryNamespace}/entries/{Name}'], fixtureKeys: ['name', 'entryNamespace'],
    pageObject: 'src/pages/entry-editor.page.ts', journey: 'exercise-bootstrap-provenance',
    specification: 'tests/bootstrap-provenance.spec.ts', coverage: 'covered',
  },

  coveredOperations('access-denied', `${razorPages}/AccessDenied.cshtml`, ['/access-denied']),
  coveredConsoleAdministration('account-pat', `${razorPages}/Account/Pat.cshtml`, ['/account/pat']),
  coveredConsoleAdministration('account-security', `${razorPages}/Account/Security.cshtml`, ['/account/security']),
  coveredConsoleAdministration('bootstrap-account', `${razorPages}/Bootstrap.cshtml`, ['/bootstrap']),
  coveredConsoleAdministration('logout', `${razorPages}/Logout.cshtml`, ['/logout']),

  partialResourceAdministration('agents', `${consolePages}/Agents.razor`, ['/agents'], 412),
  {
    id: 'agent-runner', host: 'console', source: `${consolePages}/AgentRunner.razor`, routes: ['/agents/{Name}/run', '/runs/{RunId}'], fixtureKeys: ['name', 'runId'],
    pageObject: 'src/pages/execution-scopes.page.ts', journey: 'exercise-execution-scopes',
    specification: 'tests/execution-scopes.spec.ts', relatedSpecifications: ['tests/flow-observability.spec.ts'], coverage: 'covered',
  },
  coveredFlow('agent-runs', `${consolePages}/AgentRuns.razor`, ['/agent-runs'], [], 'inspect-flow-observability'),
  {
    id: 'namespaced-agent-details', host: 'console', source: `${consolePages}/NamespacedAgentDetails.razor`,
    routes: ['/namespaces/{AgentNamespace}/agents/{Name}'], fixtureKeys: ['agentNamespace', 'name'],
    pageObject: 'src/pages/agent-editor.page.ts', journey: 'exercise-bootstrap-provenance',
    specification: 'tests/bootstrap-provenance.spec.ts', coverage: 'covered',
  },
  {
    id: 'agent-instances', host: 'console', source: `${consolePages}/Deployments.razor`, routes: ['/agent-instances', '/deployments'], fixtureKeys: [],
    pageObject: 'src/pages/agent-instance-observability.page.ts', journey: 'inspect-agent-instance-observability',
    specification: 'tests/agent-instance-observability.spec.ts', coverage: 'covered',
  },

  coveredFlow('flows', `${consolePages}/Flows.razor`, ['/flows']),
  {
    id: 'flow-details', host: 'console', source: `${consolePages}/FlowDetails.razor`,
    routes: ['/flows/{FlowId}', '/namespaces/{FlowNamespace}/flows/{FlowId}'], fixtureKeys: ['flowId', 'flowNamespace'],
    pageObject: 'src/pages/schema-driven-flow-inputs.page.ts', journey: 'exercise-schema-driven-flow-inputs',
    specification: 'tests/schema-driven-flow-inputs.spec.ts', coverage: 'covered',
  },
  {
    id: 'flow-designer', host: 'console', source: `${consolePages}/FlowDesigner.razor`,
    routes: ['/flows/{FlowId}/designer', '/namespaces/{FlowNamespace}/flows/{FlowId}/designer'], fixtureKeys: ['flowId', 'flowNamespace'],
    pageObject: 'src/pages/schema-contracts.page.ts', journey: 'exercise-flow-connection-contracts',
    specification: 'tests/flow-connection-contracts.spec.ts', coverage: 'covered',
  },
  coveredFlow('flow-runs', `${consolePages}/FlowRuns.razor`, ['/flow-runs'], [], 'inspect-flow-observability'),
  {
    id: 'flow-run-details', host: 'console', source: `${consolePages}/FlowRunDetails.razor`, routes: ['/flow-runs/{RunId}'], fixtureKeys: ['runId'],
    pageObject: 'src/pages/execution-scopes.page.ts', journey: 'exercise-execution-scopes',
    specification: 'tests/execution-scopes.spec.ts', relatedSpecifications: ['tests/flow-observability.spec.ts'], coverage: 'covered',
  },
  planned('execution-comparison', `${consolePages}/ExecutionComparisonPage.razor`, ['/execution-comparison'], 1990),
  coveredFlow('run-events', `${consolePages}/RunEvents.razor`, ['/run-events'], [], 'inspect-flow-observability'),
  coveredFlow('tasks', `${consolePages}/Tasks.razor`, ['/tasks', '/work'], [], 'inspect-flow-observability'),
  coveredFlow('task-details', `${consolePages}/TaskDetails.razor`, ['/tasks/{TaskId:guid}'], ['taskId'], 'inspect-flow-observability'),
  coveredFlow('task-flow-run-details', `${consolePages}/TaskFlowRunDetails.razor`, ['/tasks/{TaskId:guid}/flowruns/{RunId}'], ['taskId', 'runId'], 'inspect-flow-observability'),

  {
    id: 'schemas', host: 'console', source: `${consolePages}/Schemas.razor`, routes: ['/schemas'], fixtureKeys: [],
    pageObject: 'src/pages/schema-administration.page.ts', journey: 'exercise-schema-administration',
    specification: 'tests/schema-administration.spec.ts', coverage: 'covered',
  },
  {
    id: 'schema-editor', host: 'console', source: `${consolePages}/SchemaEditor.razor`,
    routes: ['/schemas/new', '/schemas/{Name}'], fixtureKeys: ['name'],
    pageObject: 'src/pages/schema-administration.page.ts', journey: 'exercise-schema-administration',
    specification: 'tests/schema-administration.spec.ts', coverage: 'covered',
  },

  partialResourceAdministration('entries', `${consolePages}/Entries.razor`, ['/entries'], 415),
  coveredModelAdministration('model-profiles', `${consolePages}/ModelProfiles.razor`, ['/modelprofiles']),
  coveredModelAdministration('model-profile-editor', `${consolePages}/ModelProfileEditor.razor`, ['/modelprofiles/new', '/modelprofiles/{Name}'], ['name']),
  coveredModelAdministration('model-providers', `${consolePages}/ModelProviders.razor`, ['/modelproviders']),
  coveredModelAdministration('model-provider-details', `${consolePages}/ModelProviderDetails.razor`, ['/modelproviders/new', '/modelproviders/{Name}'], ['name']),
  coveredModelAdministration('runtime-profiles', `${consolePages}/RuntimeProfiles.razor`, ['/runtimeprofiles']),
  coveredModelAdministration('runtime-profile-editor', `${consolePages}/RuntimeProfileEditor.razor`, ['/runtimeprofiles/new', '/runtimeprofiles/{Name}'], ['name']),
  partialResourceAdministration('secrets', `${consolePages}/Secrets.razor`, ['/secrets'], 416),
  partialResourceAdministration('secret-editor', `${consolePages}/SecretEditor.razor`, ['/secrets/new', '/secrets/{Name}'], 417, ['name']),
  partialResourceAdministration('vaults', `${consolePages}/Vaults.razor`, ['/vaults'], 418),
  partialResourceAdministration('vault-editor', `${consolePages}/VaultEditor.razor`, ['/vaults/new', '/vaults/{Name}'], 419, ['name']),
  // Existing administration routes retain their owning feature as the coverage-gap tracker.
  {
    id: 'storages', host: 'console', source: `${consolePages}/Storages.razor`, routes: ['/storages'], fixtureKeys: [],
    pageObject: 'src/pages/connected-storage-collection.page.ts', specification: 'tests/connected-storage-collection.spec.ts',
    coverage: 'partial', trackingIssue: 1122,
  },
  partialResourceAdministration('storage-details', `${consolePages}/StorageDetails.razor`, ['/storages/{Name}'], 1033, ['name']),
  {
    id: 'storage-editor', host: 'console', source: `${consolePages}/StorageEditor.razor`, routes: ['/storages/new', '/storages/{Name}/edit'], fixtureKeys: ['name'],
    pageObject: 'src/pages/connected-storage-collection.page.ts', specification: 'tests/connected-storage-collection.spec.ts',
    coverage: 'partial', trackingIssue: 1122,
  },
  {
    id: 'storage-types', host: 'console', source: `${consolePages}/StorageTypes.razor`, routes: ['/storage-types'], fixtureKeys: [],
    pageObject: 'src/pages/connected-storage-collection.page.ts', specification: 'tests/connected-storage-collection.spec.ts',
    coverage: 'partial', trackingIssue: 1122,
  },
  planned('storage-type-details', `${consolePages}/StorageTypeDetails.razor`, ['/storage-types/{Name}'], 1065, ['name']),
  planned('storage-type-editor', `${consolePages}/StorageTypeEditor.razor`, ['/storage-types/new', '/storage-types/{Name}/edit', '/storage-types/{Name}/versions/new'], 1065, ['name']),
  {
    id: 'connected-services', host: 'console', source: `${consolePages}/ConnectedServices.razor`, routes: ['/connected-services'], fixtureKeys: [],
    pageObject: 'src/pages/connected-storage-collection.page.ts', specification: 'tests/connected-storage-collection.spec.ts',
    coverage: 'partial', trackingIssue: 1122,
  },
  planned('connected-service-operation-details', `${consolePages}/ConnectedServiceOperationDetails.razor`, ['/connected-service-operations/{Name}'], 1258, ['name']),
  partialResourceAdministration('connected-service-details', `${consolePages}/ConnectedServiceDetails.razor`, ['/connected-services/{Name}'], 1048, ['name']),
  {
    id: 'connected-service-editor', host: 'console', source: `${consolePages}/ConnectedServiceEditor.razor`, routes: ['/connected-services/new', '/connected-services/{Name}/edit'], fixtureKeys: ['name'],
    pageObject: 'src/pages/connected-storage-collection.page.ts', specification: 'tests/connected-storage-collection.spec.ts',
    coverage: 'partial', trackingIssue: 1122,
  },
  partialResourceAdministration('tools', `${consolePages}/Tools.razor`, ['/tools'], 420),
  {
    id: 'tool-sets', host: 'console', source: `${consolePages}/ToolSets.razor`, routes: ['/tools/sets'], fixtureKeys: [],
    pageObject: 'src/pages/governed-knowledge.page.ts', journey: 'administer-governed-toolsets',
    specification: 'tests/governed-knowledge.spec.ts', coverage: 'covered',
  },
  {
    id: 'tool-set-details', host: 'console', source: `${consolePages}/ToolSetDetails.razor`, routes: ['/tools/sets/{Name}'], fixtureKeys: ['name'],
    pageObject: 'src/pages/governed-knowledge.page.ts', journey: 'administer-governed-toolsets',
    specification: 'tests/governed-knowledge.spec.ts', coverage: 'covered',
  },
  {
    id: 'tool-details', host: 'console', source: `${consolePages}/ToolDetails.razor`, routes: ['/tools/{Name}'], fixtureKeys: ['name'],
    pageObject: 'src/pages/tool-execution.page.ts', journey: 'exercise-tool-execution',
    specification: 'tests/tool-execution.spec.ts', coverage: 'covered',
  },
  partialResourceAdministration('tool-providers', `${consolePages}/ToolProviders.razor`, ['/tools/providers'], 422),
  partialResourceAdministration('tool-provider-editor', `${consolePages}/ToolProviderEditor.razor`, ['/tools/providers/new', '/tools/providers/{Name}'], 423, ['name']),
  partialResourceAdministration('tool-definitions', `${consolePages}/ToolDefinitions.razor`, ['/tools/definitions'], 424),
  planned('tool-definition-editor', `${consolePages}/ToolDefinitionEditor.razor`, ['/tools/definitions/{Name}'], 1122, ['name']),
  {
    id: 'new-tool-definition', host: 'console', source: `${consolePages}/NewToolDefinition.razor`,
    routes: ['/tools/definitions/new'], fixtureKeys: [],
    pageObject: 'src/pages/schema-contracts.page.ts', journey: 'exercise-schema-contract-bindings',
    specification: 'tests/schema-contract-bindings.spec.ts', coverage: 'partial', trackingIssue: 1122,
    relatedSpecifications: ['tests/shared-forms.spec.ts'],
  },
  // Inventory only: reusable System journeys retain their maintainer validation gates.
  planned('system-explorer', `${consolePages}/SystemExplorer.razor`, ['/system-explorer'], 1201),
  planned('system-reconciliation', `${consolePages}/SystemReconciliation.razor`, ['/system-explorer/reconciliation'], 1202),
  planned('transformation-functions', `${consolePages}/TransformationFunctions.razor`, ['/transformation-functions', '/function-kinds'], 1122),
  planned('function-kind-details', `${consolePages}/FunctionKindDetails.razor`, ['/function-kinds/{Name}'], 1258, ['name']),
  planned('transformation-function-editor', `${consolePages}/TransformationFunctionEditor.razor`, ['/transformation-functions/{Name}'], 1122, ['name']),
  planned('tool-governance-audit', `${consolePages}/ToolGovernanceAudit.razor`, ['/tool-governance/{Owner}/{RunId}'], 426, ['owner', 'runId']),
  coveredOperationalTriggers('triggers', `${consolePages}/Triggers.razor`, ['/triggers']),
  coveredOperationalTriggers('trigger-details', `${consolePages}/TriggerDetails.razor`, ['/triggers/{Name}', '/triggers/{Name}/edit'], ['name']),
  coveredOperationalTriggers('trigger-editor', `${consolePages}/TriggerEditor.razor`, ['/triggers/new'], []),

  coveredDistribution('extensions', `${consolePages}/Extensions.razor`, ['/extensions']),
  {
    id: 'extension-details', host: 'console', source: `${consolePages}/ExtensionDetails.razor`,
    routes: ['/extensions/{RegistrationName}', '/extensions/enrollment/{EnrollmentInstanceId:guid}'],
    fixtureKeys: ['registrationName', 'enrollmentInstanceId'],
    pageObject: 'src/pages/governed-extension-inventory.page.ts', journey: 'inspect-governed-extension-inventory',
    specification: 'tests/governed-extension-inventory.spec.ts', coverage: 'covered',
  },
  coveredDistribution('source-providers', `${consolePages}/SourceProviders.razor`, ['/sourceproviders']),
  coveredDistribution('source-provider-details', `${consolePages}/SourceProviderDetails.razor`, ['/sourceproviders/new', '/sourceproviders/{Name}'], ['name']),
  coveredDistribution('source-registries', `${consolePages}/SourceRegistries.razor`, ['/settings/source-registries', '/settings/source-registries/new', '/settings/source-registries/{Name}'], ['name']),
  coveredDistribution('source-registry-discovery', `${consolePages}/SourceRegistryDiscovery.razor`, ['/settings/source-registries/discovery']),
  coveredDistribution('sources', `${consolePages}/Sources.razor`, ['/settings/sources'], [], 'import-source'),
  planned('source-details', `${consolePages}/SourceDetails.razor`, ['/settings/sources/{Publisher}/{Name}'], 1258, ['publisher', 'name']),
  lifecycleSurface('knowledge-sources', 'KnowledgeSources', ['/data-projections'], 732),
  lifecycleSurface('knowledge-source-details', 'KnowledgeSourceDetails', ['/data-projections/{Name}'], 732, ['name']),
  lifecycleSurface('knowledge-source-editor', 'KnowledgeSourceEditor', ['/data-projections/new', '/data-projections/{Name}/edit'], 732, ['name']),
  planned('knowledge-definitions', `${consolePages}/KnowledgeDefinitionsPage.razor`, ['/knowledge', '/knowledge/definitions'], 1608),
  planned('knowledge-definition-details', `${consolePages}/KnowledgeDefinitionDetails.razor`, ['/knowledge/definitions/new', '/knowledge/definitions/{Name}'], 1608, ['name']),
  lifecycleSurface('data-source-profiles', 'DataSourceProfiles', ['/data-source-profiles'], 731),
  lifecycleSurface('data-source-profile-editor', 'DataSourceProfileEditor', ['/data-source-profiles/new', '/data-source-profiles/{Name}'], 731, ['name']),
  lifecycleSurface('data-sources', 'DataSources', ['/data-sources'], 731),
  lifecycleSurface('data-source-editor', 'DataSourceEditor', ['/data-sources/new', '/data-sources/{Name}'], 731, ['name']),
  planned('data-source-query-details', `${consolePages}/DataSourceQueryDetails.razor`, ['/data-source-queries/new', '/data-source-queries/{Name}'], 1180, ['name']),
  planned('stores', `${consolePages}/Stores.razor`, ['/stores'], 1457),
  planned('store-binding', `${consolePages}/StoreBindingPage.razor`, ['/stores/provision', '/stores/bind'], 1605),
  planned('store-details', `${consolePages}/StoreDetails.razor`, ['/stores/new', '/stores/{Name}'], 1457, ['name']),
  planned('data-materializations', `${consolePages}/DataMaterializations.razor`, ['/data-materializations'], 1471),
  planned('data-materialization-details', `${consolePages}/DataMaterializationDetails.razor`, ['/data-materializations/new', '/data-materializations/{Name}'], 1471, ['name']),
  {
    id: 'artifacts', host: 'console', source: `${consolePages}/Artifacts.razor`, routes: ['/artifacts'], fixtureKeys: [],
    pageObject: 'src/pages/artifact-administration.page.ts', journey: 'inspect-artifact-content',
    specification: 'tests/artifact-content.spec.ts', coverage: 'covered',
  },
  {
    id: 'staged-artifact-details', host: 'console', source: `${consolePages}/StagedArtifactDetails.razor`,
    routes: ['/artifacts/staged/{Id}'], fixtureKeys: ['id'], pageObject: 'src/pages/artifact-administration.page.ts',
    journey: 'inspect-artifact-content', specification: 'tests/artifact-content.spec.ts', coverage: 'covered',
  },
  {
    id: 'flow-run-artifact-details', host: 'console', source: `${consolePages}/FlowRunArtifactDetails.razor`,
    routes: ['/artifacts/durable/{Id}'], fixtureKeys: ['id'], pageObject: 'src/pages/artifact-administration.page.ts',
    journey: 'inspect-artifact-content', specification: 'tests/artifact-content.spec.ts', coverage: 'covered',
  },
  coveredDistribution('bootstrap-profiles', `${consolePages}/BootstrapProfiles.razor`, ['/settings/bootstrap']),
  planned('scoped-bootstrap-application', `${consolePages}/ScopedBootstrapApplicationDetails.razor`, ['/settings/bootstrap/applications/{ApplicationId:guid}'], 2935, ['applicationId']),
  planned('applied-bootstrap-profiles', `${consolePages}/AppliedBootstrapProfiles.razor`, ['/settings/bootstrap/applied', '/settings/bootstrap/applied/{ProfileId}'], 1277, ['profileId']),
  planned('bootstrap-startup-progress', `${consolePages}/BootstrapStartupProgress.razor`, ['/startup/progress'], 1251),
  coveredDistribution('packs', `${consolePages}/Packs.razor`, ['/packs']),
  planned('pack-import', `${consolePages}/PackImport.razor`, ['/packs/import'], 2946),
  planned('pack-available-versions', `${consolePages}/PackAvailableVersions.razor`,
    ['/packs/available', '/pack-projects/{ProjectId:guid}/builds/{BuildId:guid}/profiles'], 2954, ['projectId', 'buildId']),
  planned('pack-deployments', `${consolePages}/PackDeployments.razor`, ['/packs/deployments'], 2955),
  planned('pack-deployment-details', `${consolePages}/PackDeploymentDetails.razor`,
    ['/packs/deployments/{Publisher}/{PackName}/{DeploymentUid:guid}'], 2955, ['publisher', 'packName', 'deploymentUid']),
  planned('installed-pack-details', `${consolePages}/InstalledPackDetails.razor`, ['/packs/resources/{Name}'], 1258, ['name']),
  coveredDistribution('pack-composer', `${consolePages}/PackComposer.razor`, ['/pack-projects/new'], [], 'create-pack-project'),
  coveredDistribution('pack-project-details', `${consolePages}/PackProjectDetails.razor`, ['/pack-projects/{ProjectId:guid}'], ['projectId'], 'create-pack-project'),
  {
    id: 'resource-scopes', host: 'console', source: `${consolePages}/ResourceScopes.razor`,
    routes: ['/settings/resource-scopes'], fixtureKeys: [],
    pageObject: 'src/pages/resource-scopes.page.ts', journey: 'inspect-resource-scopes',
    specification: 'tests/resource-scopes.spec.ts', coverage: 'covered',
  },

  coveredOperations('management', `${consolePages}/Management.razor`, ['/management']),
  coveredOperations('cleanup', `${consolePages}/Cleanup.razor`, ['/cleanup']),
  coveredConsoleAdministration('settings', `${consolePages}/Settings.razor`, ['/settings']),
  coveredConsoleAdministration('profile-settings', `${consolePages}/ProfileSettings.razor`, ['/settings/profile']),
  coveredConsoleAdministration('organization', `${consolePages}/Organization.razor`, ['/settings/organization']),
  coveredConsoleAdministration('organization-access', `${consolePages}/OrganizationAccess.razor`, ['/settings/organization/access']),
  coveredConsoleAdministration('organization-members', `${consolePages}/OrganizationMembers.razor`, ['/settings/organization/members']),
  coveredConsoleAdministration('organization-member-details', `${consolePages}/OrganizationMemberDetails.razor`, ['/settings/organization/members/{UserId:guid}'], ['userId']),
  coveredConsoleAdministration('organization-security-audit', `${consolePages}/OrganizationSecurityAudit.razor`, ['/settings/organization/security-audit']),
  coveredConsoleAdministration('workspaces', `${consolePages}/Workspaces.razor`, ['/workspaces']),
  {
    id: 'runtime-workers', host: 'console', source: `${consolePages}/RuntimeWorkers.razor`,
    routes: ['/settings/runtime-workers'], fixtureKeys: [],
    pageObject: 'src/pages/runtime-worker-observability.page.ts', journey: 'inspect-runtime-worker-observability',
    specification: 'tests/runtime-worker-observability.spec.ts', coverage: 'covered',
  },
  {
    id: 'runtime-worker-details', host: 'console', source: `${consolePages}/RuntimeWorkerDetails.razor`,
    routes: ['/settings/runtime-workers/{WorkerId:guid}'], fixtureKeys: ['workerId'],
    pageObject: 'src/pages/runtime-worker-observability.page.ts', journey: 'inspect-runtime-worker-observability',
    specification: 'tests/runtime-worker-observability.spec.ts', coverage: 'covered',
  },

  {
    id: 'workplace-home', host: 'workplace', source: `${workplacePages}/Home.razor`,
    routes: ['/', '/w/{WorkspaceName}', '/w/{WorkspaceName}/d/{DashboardName}', '/w/{WorkspaceName}/d/{DashboardName}/conversations/{ConversationId:guid}'],
    fixtureKeys: ['workspaceName', 'dashboardName', 'conversationId'], pageObject: 'src/pages/workplace.page.ts',
    journey: 'submit-workplace-prompt', specification: 'tests/workplace.spec.ts', coverage: 'covered',
  },
  {
    id: 'workplace-entry-start', host: 'workplace', source: `${workplacePages}/EntryStart.razor`,
    routes: ['/w/{WorkspaceName}/d/{DashboardName}/start/{EntryNamespace}/{EntryName}'],
    fixtureKeys: ['workspaceName', 'dashboardName', 'entryNamespace', 'entryName'], pageObject: 'src/pages/workplace.page.ts',
    journey: 'submit-workplace-prompt', specification: 'tests/workplace.spec.ts', coverage: 'covered',
  },
  {
    id: 'workplace-notifications', host: 'workplace', source: `${workplacePages}/Notifications.razor`,
    routes: ['/w/{WorkspaceName}/notifications'], fixtureKeys: ['workspaceName'], pageObject: 'src/pages/workplace.page.ts',
    journey: 'submit-workplace-prompt', specification: 'tests/workplace.spec.ts', coverage: 'covered',
  },
  {
    id: 'workplace-tasks', host: 'workplace', source: `${workplacePages}/Tasks.razor`, routes: ['/w/{WorkspaceName}/tasks'],
    fixtureKeys: ['workspaceName'], pageObject: 'src/pages/workplace.page.ts', journey: 'submit-workplace-prompt',
    specification: 'tests/workplace.spec.ts', coverage: 'covered',
  },
  {
    id: 'workplace-task-details', host: 'workplace', source: `${workplacePages}/TaskDetails.razor`,
    routes: ['/w/{WorkspaceName}/tasks/{TaskId:guid}'], fixtureKeys: ['workspaceName', 'taskId'],
    pageObject: 'src/pages/workplace.page.ts', journey: 'submit-workplace-prompt',
    specification: 'tests/workplace.spec.ts', coverage: 'covered',
  },
] as const;

export const applicationSurfaces: readonly ApplicationSurface[] = baseApplicationSurfaces.map(surface => {
  const formContract = formAdoptionCoverage.find(form => form.source === surface.source);
  const relatedSpecifications = ['data-source-editor', 'knowledge-source-details', 'knowledge-source-editor', 'flow-designer'].includes(surface.id)
    ? ['tests/source-policies.spec.ts'] : [];
  return { ...surface, ...(formContract ? { formContract } : {}), ...(relatedSpecifications.length ? { relatedSpecifications } : {}) };
});

export interface CoverageSummary {
  surfaces: number;
  coveredSurfaces: number;
  routes: number;
  coveredRoutes: number;
}

export function summarizeCoverage(surfaces: readonly ApplicationSurface[] = applicationSurfaces): CoverageSummary {
  const covered = surfaces.filter(surface => surface.coverage === 'covered');
  return {
    surfaces: surfaces.length,
    coveredSurfaces: covered.length,
    routes: surfaces.reduce((total, surface) => total + surface.routes.length, 0),
    coveredRoutes: covered.reduce((total, surface) => total + surface.routes.length, 0),
  };
}
