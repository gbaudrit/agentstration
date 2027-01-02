export const SupportedTestLocales = ['en-US', 'fr-FR'] as const;
export type SupportedTestLocale = typeof SupportedTestLocales[number];

export const WorkspaceDestinationTitleByLocale = {
  'en-US': 'Prepare a new Workspace',
  'fr-FR': 'Préparer un nouvel espace de travail',
} satisfies Record<SupportedTestLocale, string>;

export const ExecutionInspectionTextByLocale = {
  'en-US': { tokens: 'Tokens', toolCalls: 'Tool calls', openInGraph: 'Open in the graph', runDraft: 'Run draft', retainToolArguments: 'Retain tool arguments', retainToolResponse: 'Retain tool responses', retainModelPrompt: 'Retain model prompts' },
  'fr-FR': { tokens: 'Tokens', toolCalls: 'Appels d’outils', openInGraph: 'Ouvrir dans le graphe', runDraft: 'Exécuter le brouillon', retainToolArguments: 'Conserver les arguments des outils', retainToolResponse: 'Conserver les réponses des outils', retainModelPrompt: 'Conserver les prompts du modèle' },
} satisfies Record<SupportedTestLocale, { tokens: string; toolCalls: string; openInGraph: string; runDraft: string; retainToolArguments: string; retainToolResponse: string; retainModelPrompt: string }>;

export const AgentOverviewMetricsByLocale = {
  'en-US': ['Desired generation', 'Active generation', 'Deployment'],
  'fr-FR': ['Génération souhaitée', 'Génération active', 'Déploiement'],
} as const;

export const ResourceSectionTextByLocale = {
  'en-US': { agentList: 'Back to agents', identity: 'Identity', labels: 'Labels', required: '* Required fields', actions: 'Section actions', applyYaml: 'Apply to form' },
  'fr-FR': { agentList: 'Retour aux agents', identity: 'Identité', labels: 'Étiquettes', required: '* Champs obligatoires', actions: 'Actions de la section', applyYaml: 'Appliquer au formulaire' },
} as const;

export const AgentValidationTextByLocale = {
  'en-US': { displayNameRequired: 'Display name is required.', instructionsRequired: 'Instructions is required.' },
  'fr-FR': { displayNameRequired: 'Le champ Nom d’affichage est obligatoire.', instructionsRequired: 'Le champ Instructions est obligatoire.' },
} as const;

export const GovernedInventoryTextByLocale = {
  'en-US': {
    resources: 'Managed resources', contributions: 'Contributions', installed: 'Installed', degraded: 'Degraded',
    managed: 'Managed · read-only', managedBadge: 'Managed / read-only', technical: 'Technical details', publications: 'Published versions',
    available: 'Available', unavailable: 'Unavailable', missing: 'Not materialized', conflict: 'Conflict',
    enabled: 'Enabled', disabled: 'Disabled',
    definition: 'Definition', revisions: 'Revisions', yaml: 'YAML', deployments: 'Deployments',
    kinds: ['ToolSet', 'Flow', 'Data Source Profile'], scope: 'Instance',
    bundleVersion: 'Bundle version', extensionVersion: 'Extension version',
    mutations: ['Delete', 'Save', 'Save changes', 'Publish', 'Activate', 'Apply YAML'],
    yamlEditor: 'Open Flow editor',
    delete: 'Delete', save: 'Save',
  },
  'fr-FR': {
    resources: 'Ressources gérées', contributions: 'Contributions', installed: 'Installée', degraded: 'Dégradée',
    managed: 'Gérée · lecture seule', managedBadge: 'Géré / lecture seule', technical: 'Détails techniques', publications: 'Versions publiées',
    available: 'Disponible', unavailable: 'Indisponible', missing: 'Non matérialisée', conflict: 'En conflit',
    enabled: 'Activé', disabled: 'Désactivé',
    definition: 'Définition', revisions: 'Révisions', yaml: 'YAML', deployments: 'Déploiements',
    kinds: ['ToolSet', 'Flow', 'Profil de source de données'], scope: 'Instance',
    bundleVersion: 'Version du bundle', extensionVersion: 'Version de l’extension',
    mutations: ['Supprimer', 'Enregistrer', 'Enregistrer les modifications', 'Publier', 'Activer', 'Appliquer le YAML'],
    yamlEditor: 'Ouvrir l’éditeur du Flow',
    delete: 'Supprimer', save: 'Enregistrer',
  },
} as const;

export interface ExpectedText {
  navigation: {
    main: string;
    overview: string;
    settings: string;
    profile: string;
    groups: readonly {
      heading: string;
      links: readonly { label: string; url: string }[];
    }[];
  };
  organizationWorkspaces: {
    title: string;
    createWorkspace: string;
    displayName: string;
    technicalName: string;
    currentWorkspace: string;
  };
  flowEditor: {
    createOrchestration: string;
  };
  entryEditor: {
    createEntry: string;
    publishPinnedVersion: string;
  };
  platformHealth: {
    label: string;
    connecting: string;
    operational: string;
    partiallyUnavailable: string;
  };
  platformOverview: {
    groups: readonly string[];
    labels: readonly string[];
  };
  toolExecution: {
    overview: string;
    execution: string;
    simulation: string;
    realExecution: string;
    runTool: string;
    input: string;
    severity: string;
    severityOptions: readonly string[];
  };
  acquisitionFailure: { errorLegend: string; showErrorDetails: string };
  governedKnowledge: {
    accessDenied: string; resourceForbidden: string;
    projectionDisabled: string;
    deleteToolSet: string; confirmToolSetDelete: string; draftSaved: string; publishExposure: string; publishedTools: string; openToolSet: string; pinnedHelp: string; activeHelp: string;
    newExpiration: string; extendRetention: string; cancel: string; confirmDelete: string;
  };
  sourceLifecycle: {
    displayName: string; technicalName: string; acquisitionFlow: string; configurationSchema: string;
    save: string; yaml: string; revisions: string; definition: string; version: string;
    publish: string; activate: string; enabled: string; requiredInput: string; addDataSource: string; notReady: string;
    updateDependencies: string; confirmDependencyUpdate: string; dependencyUpdateHelp: string; cancel: string;
  };
  schemaDrivenSources: {
    formMode: string;
    rawMode: string;
  };
  contextSelector: {
    change: string;
    choose: string;
    close: string;
    search: string;
    instance: string;
    tenant: string;
    workspace: string;
    globalAdministration: string;
    tenantAdministration: string;
    unavailableTitle: string;
    resourceList: string;
    confirmDiscard: string;
    cancel: string;
    discard: string;
  };
  inheritedResource: {
    title: string;
    message: string;
    definitionTitle: string;
    definitionMessage: string;
    changeScope: string;
  };
  flowDiagnostics: {
    modelProfileUnavailable: string;
    showErrorDetails: string;
  };
}

export const ExpectedTextByLocale = {
  'en-US': {
    navigation: {
      main: 'Main navigation',
      overview: 'Overview',
      settings: 'Settings',
      profile: 'Profile',
      groups: [
        { heading: '', links: [{ label: 'Overview', url: '/' }] },
        { heading: 'Design', links: [{ label: 'Agents', url: '/agents' }, { label: 'Knowledge', url: '/knowledge' }, { label: 'Flows', url: '/flows' }, { label: 'Schemas', url: '/schemas' }, { label: 'Transformation functions', url: '/transformation-functions' }, { label: 'Entries', url: '/entries' }, { label: 'System Explorer', url: '/system-explorer' }, { label: 'Resource plans', url: '/resource-plans' }, { label: 'Model profiles', url: '/modelprofiles' }, { label: 'Data Source Profiles', url: '/data-source-profiles' }] },
        { heading: 'Automate', links: [{ label: 'Triggers', url: '/triggers' }] },
        { heading: 'Operate', links: [{ label: 'Conversations', url: '/conversations' }, { label: 'Tasks', url: '/tasks' }] },
        { heading: 'Observe', links: [{ label: 'Agent instances', url: '/agent-instances' }, { label: 'Agent runs', url: '/agent-runs' }, { label: 'Flow runs', url: '/flow-runs' }, { label: 'Comparison', url: '/execution-comparison' }, { label: 'Run events', url: '/run-events' }] },
        { heading: 'Workplace', links: [{ label: 'Configuration', url: '/workspaces' }] },
        { heading: 'Resources', links: [{ label: 'Packs', url: '/packs' }, { label: 'Data Sources', url: '/data-sources' }, { label: 'Stores', url: '/stores' }, { label: 'Data Projections', url: '/data-projections' }, { label: 'Artifacts', url: '/artifacts' }, { label: 'Sources', url: '/settings/sources' }, { label: 'Source registries', url: '/settings/source-registries' }] },
        { heading: 'Integrations', links: [{ label: 'MCP & Tools', url: '/tools' }, { label: 'Extensions', url: '/extensions' }, { label: 'Connected Services', url: '/connected-services' }, { label: 'Storages', url: '/storages' }, { label: 'Storage types', url: '/storage-types' }, { label: 'Model providers', url: '/modelproviders' }, { label: 'Source providers', url: '/sourceproviders' }] },
        { heading: 'Configuration', links: [{ label: 'Runtime profiles', url: '/runtimeprofiles' }, { label: 'Secrets', url: '/secrets' }, { label: 'Resource scopes', url: '/settings/resource-scopes' }] },
        { heading: 'System', links: [{ label: 'Workers', url: '/settings/runtime-workers' }, { label: 'Organization', url: '/settings/organization' }, { label: 'Bootstrap', url: '/settings/bootstrap' }, { label: 'Cleanup', url: '/cleanup' }, { label: 'Settings', url: '/settings' }] },
      ],
    },
    organizationWorkspaces: {
      title: 'Workspaces',
      createWorkspace: 'Create Workspace',
      displayName: 'Display name',
      technicalName: 'Technical name',
      currentWorkspace: 'Current workspace',
    },
    flowEditor: {
      createOrchestration: 'Create Orchestration',
    },
    entryEditor: {
      createEntry: 'Create entry',
      publishPinnedVersion: 'Publish pinned version',
    },
    platformHealth: {
      label: 'Platform',
      connecting: 'Connecting',
      operational: 'Operational',
      partiallyUnavailable: 'Partially unavailable',
    },
    platformOverview: {
      groups: ['Build / Configure', 'Operate', 'Supervise'],
      labels: ['Defined agents', 'Defined flows', 'Extensions', 'Model providers', 'Enabled triggers', 'Agent runs', 'Flow runs', 'Tasks running', 'Active Agent instances', 'Needs attention', 'Notifications'],
    },
    toolExecution: {
      overview: 'Overview',
      execution: 'Execution',
      simulation: 'Simulation',
      realExecution: 'Real execution',
      runTool: 'Run this tool',
      input: 'Input',
      severity: 'Severity',
      severityOptions: ['Information', 'Success', 'Warning', 'Error'],
    },
    acquisitionFailure: { errorLegend: 'Error', showErrorDetails: 'Show error details' },
    governedKnowledge: { accessDenied: 'Access denied', resourceForbidden: 'You do not have permission to view this resource in the selected context.', projectionDisabled: 'This Data Projection is disabled. Enable it before starting a projection.', deleteToolSet: 'Delete', confirmToolSetDelete: 'Delete ToolSet', draftSaved: 'saved without changing the active deployment.', publishExposure: 'Publish Tool exposure', publishedTools: 'Published Tools (6)', openToolSet: 'Open ToolSet', pinnedHelp: 'Version 1.0.0 will be pinned; later additions do not extend a published Agent revision.', activeHelp: 'This immutable evidence controls the Tools available to the active Agent revision.', newExpiration: 'New expiration', extendRetention: 'Extend retention', cancel: 'Cancel', confirmDelete: 'Delete permanently' },
    sourceLifecycle: { displayName: 'Display name', technicalName: 'Technical name', acquisitionFlow: 'Acquisition Flow', configurationSchema: 'Configuration schema (JSON)', save: 'Save', yaml: 'YAML', revisions: 'Revisions', definition: 'Definition', version: 'Version', publish: 'Publish', activate: 'Activate', enabled: 'Enabled', requiredInput: 'Required input', addDataSource: 'Add a Data Source', notReady: 'Not ready', updateDependencies: 'Update dependencies', confirmDependencyUpdate: 'Save and update', dependencyUpdateHelp: 'Published Snapshots keep their original references.', cancel: 'Cancel' },
    schemaDrivenSources: {
      formMode: 'Form',
      rawMode: 'Raw JSON',
    },
    contextSelector: {
      change: 'Change Console context',
      choose: 'Choose a context',
      close: 'Close context selector',
      search: 'Search Instances, Tenants or Workspaces…',
      instance: 'Instance',
      tenant: 'Tenant',
      workspace: 'Workspace',
      globalAdministration: 'Global administration',
      tenantAdministration: 'Tenant administration',
      unavailableTitle: 'Resource unavailable in this context',
      resourceList: 'Go to the resource list',
      confirmDiscard: 'Your unsaved changes will be lost.',
      cancel: 'Cancel',
      discard: 'Discard',
    },
    inheritedResource: {
      title: 'View only',
      message: 'To modify this resource, go to its owner scope.',
      definitionTitle: 'Read-only definition',
      definitionMessage: 'This resource belongs to another scope. Switch to its owner scope to edit its definition.',
      changeScope: 'Change scope',
    },
    flowDiagnostics: {
      showErrorDetails: 'Show error details',
      modelProfileUnavailable: 'An Agent model profile required by this Flow is unavailable in the execution context. Check its access policy and republish the Agent if its pinned revision changed.',
    },
  },
  'fr-FR': {
    navigation: {
      main: 'Navigation principale',
      overview: 'Vue d’ensemble',
      settings: 'Paramètres',
      profile: 'Profil',
      groups: [
        { heading: '', links: [{ label: 'Vue d’ensemble', url: '/' }] },
        { heading: 'Concevoir', links: [{ label: 'Agents', url: '/agents' }, { label: 'Connaissances', url: '/knowledge' }, { label: 'Flows', url: '/flows' }, { label: 'Schémas', url: '/schemas' }, { label: 'Fonctions de transformation', url: '/transformation-functions' }, { label: 'Entrées', url: '/entries' }, { label: 'Explorateur de systèmes', url: '/system-explorer' }, { label: 'Plans de ressources', url: '/resource-plans' }, { label: 'Profils de modèle', url: '/modelprofiles' }, { label: 'Profils de source de données', url: '/data-source-profiles' }] },
        { heading: 'Automatiser', links: [{ label: 'Déclencheurs', url: '/triggers' }] },
        { heading: 'Exploiter', links: [{ label: 'Conversations', url: '/conversations' }, { label: 'Tâches', url: '/tasks' }] },
        { heading: 'Observer', links: [{ label: 'Instances d’agent', url: '/agent-instances' }, { label: 'Exécutions d’agents', url: '/agent-runs' }, { label: 'Exécutions de Flows', url: '/flow-runs' }, { label: 'Comparaison', url: '/execution-comparison' }, { label: 'Événements d’exécution', url: '/run-events' }] },
        { heading: 'Workplace', links: [{ label: 'Configuration', url: '/workspaces' }] },
        { heading: 'Ressources', links: [{ label: 'Packs', url: '/packs' }, { label: 'Sources de données', url: '/data-sources' }, { label: 'Espaces de stockage', url: '/stores' }, { label: 'Projections de données', url: '/data-projections' }, { label: 'Artefacts', url: '/artifacts' }, { label: 'Sources', url: '/settings/sources' }, { label: 'Registres de Sources', url: '/settings/source-registries' }] },
        { heading: 'Intégrations', links: [{ label: 'MCP & Outils', url: '/tools' }, { label: 'Extensions', url: '/extensions' }, { label: 'Services connectés', url: '/connected-services' }, { label: 'Stockages', url: '/storages' }, { label: 'Types de stockage', url: '/storage-types' }, { label: 'Fournisseurs de modèles', url: '/modelproviders' }, { label: 'Fournisseurs de Sources', url: '/sourceproviders' }] },
        { heading: 'Configuration', links: [{ label: 'Profils d’exécution', url: '/runtimeprofiles' }, { label: 'Secrets', url: '/secrets' }, { label: 'Périmètres', url: '/settings/resource-scopes' }] },
        { heading: 'Système', links: [{ label: 'Workers', url: '/settings/runtime-workers' }, { label: 'Organisation', url: '/settings/organization' }, { label: 'Bootstrap', url: '/settings/bootstrap' }, { label: 'Nettoyage', url: '/cleanup' }, { label: 'Paramètres', url: '/settings' }] },
      ],
    },
    organizationWorkspaces: {
      title: 'Espaces de travail',
      createWorkspace: 'Créer un espace de travail',
      displayName: 'Nom affiché',
      technicalName: 'Nom technique',
      currentWorkspace: 'Espace de travail actuel',
    },
    flowEditor: {
      createOrchestration: 'Créer l’orchestration',
    },
    entryEditor: {
      createEntry: 'Créer une entrée',
      publishPinnedVersion: 'Publier la version épinglée',
    },
    platformHealth: {
      label: 'Plateforme',
      connecting: 'Connexion en cours',
      operational: 'Opérationnelle',
      partiallyUnavailable: 'Partiellement indisponible',
    },
    platformOverview: {
      groups: ['Créer / Configurer', 'Exploiter', 'Superviser'],
      labels: ['Agents définis', 'Flows définis', 'Extensions', 'Fournisseurs de modèles', 'Déclencheurs actifs', 'Exécutions d’agents', 'Exécutions de Flows', 'Tâches en cours', 'Instances d’agent actives', 'Nécessite votre attention', 'Notifications'],
    },
    toolExecution: {
      overview: 'Vue d’ensemble',
      execution: 'Exécution',
      simulation: 'Simulation',
      realExecution: 'Exécution réelle',
      runTool: 'Exécuter cet outil',
      input: 'Entrées',
      severity: 'Gravité',
      severityOptions: ['Information', 'Succès', 'Avertissement', 'Erreur'],
    },
    acquisitionFailure: { errorLegend: 'Erreur', showErrorDetails: 'Afficher les détails de l’erreur' },
    governedKnowledge: { accessDenied: 'Accès refusé', resourceForbidden: 'Vous n’avez pas l’autorisation de consulter cette ressource dans le contexte sélectionné.', projectionDisabled: 'Cette projection de données est désactivée. Activez-la avant de lancer une projection.', deleteToolSet: 'Supprimer', confirmToolSetDelete: 'Supprimer le ToolSet', draftSaved: 'enregistrée sans modifier le déploiement actif.', publishExposure: 'Publier l’exposition des Tools', publishedTools: 'Tools publiés (6)', openToolSet: 'Ouvrir le ToolSet', pinnedHelp: 'La version 1.0.0 sera figée ; les ajouts ultérieurs n’étendent pas une révision d’Agent déjà publiée.', activeHelp: 'Cette preuve immuable contrôle les outils disponibles pour la révision active de l’Agent.', newExpiration: 'Nouvelle expiration', extendRetention: 'Prolonger la rétention', cancel: 'Annuler', confirmDelete: 'Supprimer définitivement' },
    sourceLifecycle: { displayName: 'Nom d’affichage', technicalName: 'Nom technique', acquisitionFlow: 'Flow d’acquisition', configurationSchema: 'Schéma de configuration (JSON)', save: 'Enregistrer', yaml: 'YAML', revisions: 'Révisions', definition: 'Définition', version: 'Version', publish: 'Publier', activate: 'Activer', enabled: 'Activée', requiredInput: 'Entrée requise', addDataSource: 'Ajouter une source de données', notReady: 'Non prête', updateDependencies: 'Mettre à jour les dépendances', confirmDependencyUpdate: 'Enregistrer et mettre à jour', dependencyUpdateHelp: 'Les Snapshots déjà publiés conservent leurs références d’origine.', cancel: 'Annuler' },
    schemaDrivenSources: {
      formMode: 'Formulaire',
      rawMode: 'JSON brut',
    },
    contextSelector: {
      change: 'Changer de contexte Console',
      choose: 'Choisir un contexte',
      close: 'Fermer le sélecteur de contexte',
      search: 'Rechercher une Instance, un Tenant ou un Workspace…',
      instance: 'Instance',
      tenant: 'Tenant',
      workspace: 'Workspace',
      globalAdministration: 'Administration globale',
      tenantAdministration: 'Administration du Tenant',
      unavailableTitle: 'Ressource indisponible dans ce périmètre',
      resourceList: 'Allez à la liste des ressources',
      confirmDiscard: 'Vos modifications non enregistrées seront perdues.',
      cancel: 'Annuler',
      discard: 'Abandonner',
    },
    inheritedResource: {
      title: 'Consultation uniquement',
      message: 'Pour modifier cette ressource, acc\u00e9dez \u00e0 son p\u00e9rim\u00e8tre propri\u00e9taire.',
      definitionTitle: 'Définition en lecture seule',
      definitionMessage: 'Cette ressource appartient à un autre périmètre. Passez dans son périmètre propriétaire pour modifier sa définition.',
      changeScope: 'Changer de p\u00e9rim\u00e8tre',
    },
    flowDiagnostics: {
      showErrorDetails: 'Afficher les détails de l’erreur',
      modelProfileUnavailable: 'Un profil de mod\u00e8le requis par un agent de ce Flow est indisponible dans le p\u00e9rim\u00e8tre d\u2019ex\u00e9cution. V\u00e9rifiez sa politique d\u2019acc\u00e8s et republiez l\u2019agent si sa r\u00e9vision \u00e9pingl\u00e9e a chang\u00e9.',
    },
  },
} as const satisfies Record<SupportedTestLocale, ExpectedText>;

// Independent browser expectations for the inventory contract.
export const ResourceScopeTextByLocale = {
  'en-US': {
    count: (visible: number, total: number) => `Showing ${visible} of ${total} resources`,
    allKinds: (total: number) => `All kinds (${total})`,
    empty: 'No matching resources',
  },
  'fr-FR': {
    count: (visible: number, total: number) => `Affichage de ${visible} ressource(s) sur ${total}`,
    allKinds: (total: number) => `Tous les types (${total})`,
    empty: 'Aucune ressource correspondante',
  },
} as const;


export const OrganizationStructureTextByLocale = {
  'en-US': {
    tenantConflict: 'A Tenant with this technical name already exists.', workspaceConflict: 'A Workspace with this technical name already exists in this Tenant.',
    invalid: 'Check the names and parent. Technical names require 2–64 letters, digits or hyphens; reserved names are unavailable.',
    title: 'Structure', current: 'Current context', parentInstance: 'PARENT INSTANCE', parentTenant: 'PARENT TENANT',
    search: 'Search the structure', empty: 'This Tenant has no business Workspaces.',
    openTenant: (name: string) => `Open Tenant ${name}`,
    openWorkspace: (name: string) => `Open Workspace ${name}`,
  },
  'fr-FR': {
    tenantConflict: 'Un tenant portant ce nom technique existe déjà.', workspaceConflict: 'Un espace de travail portant ce nom technique existe déjà dans ce tenant.',
    invalid: 'Vérifiez les noms et le parent. Le nom technique doit contenir entre 2 et 64 lettres, chiffres ou tirets ; les noms réservés sont indisponibles.',
    title: 'Structure', current: 'Contexte actuel', parentInstance: 'INSTANCE PARENTE', parentTenant: 'TENANT PARENT',
    search: 'Rechercher dans la structure', empty: 'Ce tenant ne contient aucun espace de travail métier.',
    openTenant: (name: string) => `Ouvrir le tenant ${name}`,
    openWorkspace: (name: string) => `Ouvrir l’espace de travail ${name}`,
  },
} as const;

/** Independent collection vocabulary; deliberately not derived from product RESX. */
export const CollectionTextByLocale = {
  'en-US': { scope: 'Owner scope', state: 'State', actions: 'Actions', unknown: 'Unknown', scopeTypes: ['Instance', 'Tenant', 'Workspace'], joinedScopeTypes: ['Instance', 'Tenant', 'Workspace'] },
  'fr-FR': { scope: 'Périmètre propriétaire', state: 'État', actions: 'Actions', unknown: 'Inconnu', scopeTypes: ['Instance', 'Tenant', 'Espace de travail'], joinedScopeTypes: ['Instance', 'Tenant', 'Workspace'] },
} as const;

export const CopyFeedbackByLocale = {
  'en-US': { denied: 'Copy unavailable. Select the value to copy it.', copied: 'Copied' },
  'fr-FR': { denied: 'Copie indisponible. Sélectionnez la valeur pour la copier.', copied: 'Copié' },
} as const;

export const CollectionVersionTextByLocale = {
  'en-US': { version: 'Version', active: 'Published version', draft: 'Draft version', generation: 'Generation', targetArchive: 'Target archive version', open: 'Open', editDefinition: 'Edit definition', configure: 'Configure' },
  'fr-FR': { version: 'Version', active: 'Version publiée', draft: 'Version du brouillon', generation: 'Génération', targetArchive: 'Version cible de l’archive', open: 'Ouvrir', editDefinition: 'Modifier la définition', configure: 'Configurer' },
} as const;

/** Independent field expectations; do not import product resource files. */
export const BuiltInRoleTextByLocale = {
  'en-US': ['Owner', 'Admin', 'Member', 'Viewer'],
  'fr-FR': ['Propriétaire (Owner)', 'Administrateur (Admin)', 'Membre (Member)', 'Lecteur (Viewer)'],
} as const;

export const SharedFormTextByLocale = {
  'en-US': { clear: 'Clear', emptyOption: 'Select a value', selectionRequired: 'Select a value' },
  'fr-FR': { clear: 'Vider', emptyOption: 'Sélectionner une valeur', selectionRequired: 'Sélectionnez une valeur' },
} as const;

export const FlowCollectionTextByLocale = {
  'en-US': { resource: 'Resource', version: 'Version', updated: 'Updated', actions: 'Actions', pageSize: 'Rows per page', previous: 'Previous', next: 'Next', pageOne: 'Page 1', pageTwo: 'Page 2', draft: 'Draft, revision 1', inheritedReadOnly: 'Read-only in this scope' },
  'fr-FR': { resource: 'Ressource', version: 'Version', updated: 'Mis à jour', actions: 'Actions', pageSize: 'Lignes par page', previous: 'Précédent', next: 'Suivant', pageOne: 'Page 1', pageTwo: 'Page 2', draft: 'Brouillon, révision 1', inheritedReadOnly: 'Lecture seule dans ce périmètre' },
} as const;

/** Independent acceptance text for the #1116/#1118 lifecycle/composition delta. */
export const SourcePolicyTextByLocale = {
  'en-US': { wizardIdentityRequired: 'Enter a display name, technical name, valid namespace and owner scope.', wizardIncomplete: 'Incomplete', wizardComplete: 'Complete', datasetStorageRequired: 'Freshness and acquisition history require an input Storage.', wizardEditAcquisition: 'Edit acquisition', wizardStorageRequired: 'Configure a Store or select a Content Storage. You can also explicitly allow direct acquisition.', createTransformation: 'Create a transformation Flow', createdTransformation: 'Draft created.', ttl: 'Freshness duration (hh:mm:ss)', history: 'Keep previous successful versions',
    direct: 'Direct result', composition: 'Flow composition', failed: 'Failed', retired: 'Retired',
    storageRequired: 'Freshness and history require an input Storage.', fallback: 'Allow an older acquisition after a failed refresh' },
  'fr-FR': { wizardIdentityRequired: 'Renseignez le nom d’affichage, le nom technique, un espace de noms valide et le périmètre propriétaire.', wizardIncomplete: 'À compléter', wizardComplete: 'Complète', datasetStorageRequired: 'La fraîcheur et l’historique des acquisitions nécessitent un Storage d’entrée.', wizardEditAcquisition: 'Modifier : acquisition', wizardStorageRequired: 'Configurez un espace de stockage ou sélectionnez un Storage de contenu. Vous pouvez aussi autoriser explicitement l’acquisition directe.', createTransformation: 'Créer un flow de transformation', createdTransformation: 'Brouillon créé.', ttl: 'Durée de fraîcheur (hh:mm:ss)', history: 'Conserver les versions précédentes réussies',
    direct: 'Résultat direct', composition: 'Composition des Flows', failed: 'Échec', retired: 'Retiré',
    storageRequired: 'La fraîcheur et la conservation nécessitent un Storage d’entrée.', fallback: 'Autoriser une ancienne acquisition après un échec de rafraîchissement' },
} as const;

export const ConnectedStorageCollectionTextByLocale = {
  'en-US': { deactivate: 'Deactivate', cancel: 'Cancel' },
  'fr-FR': { deactivate: 'Désactiver', cancel: 'Annuler' },
} as const;
