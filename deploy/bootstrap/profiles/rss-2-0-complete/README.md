# Nantes — RSS, OpenAPI et connaissances

Dans **Système → Profils Bootstrap**, sélectionnez **Nantes — RSS, OpenAPI et connaissances** (`rss-2-0-complete@2.0.1`). Choisissez un Workspace existant ou demandez sa création. À l’étape **Infrastructure**, choisissez **Ollama** ou **Foundry**, puis liez un fournisseur de modèles existant. L’assistant affiche ses modèles compatibles pour la conversation avec outils et la classification JSON. Prévisualisez le plan et approuvez-le pour déployer le Pack Nantes dans le Workspace.

Le plan installe les flux RSS et OpenAPI, leurs Stores et requêtes, les connaissances, la mémoire privée Hindsight, le classifieur et la Projection du corpus. Il journalise la découverte des opérations et la publication des requêtes. Le déploiement conserve la variante sélectionnée et les références exactes de ses dépendances.

## Prérequis d’Instance

Configurez les dépendances suivantes sur le déploiement et autorisez le Workspace cible à les utiliser.

- La connexion PostgreSQL `default/nantes-alertes-postgresql`, avec le Secret protégé de son propriétaire et les types du catalogue `postgresql-types@1.0.0`. Le profil d’administration `nantes-postgresql` fournit un exemple de connexion locale.
- Les types OpenAPI `openapi-connected-service-types@1.0.0`, les Flows publiés de l’extension OpenAPI et un Worker autorisé pour la découverte RSS et OpenAPI.
- Le Runtime Profile `default/maf-builtin` et la publication Hindsight `hindsight-memory@1.0.0`.
- Un Model Provider Ollama ou Foundry à l’Instance. Accordez `Discover` et `Use` au Workspace sélectionné. Pour un nouveau Workspace, accordez ces droits au Tenant en incluant ses descendants. La conversation exige un modèle avec appels d’outils et la classification un modèle avec sortie JSON structurée.

En développement, `dotnet run --project src/Agentstration.AppHost --launch-profile https-Nantes` démarre le Worker et les extensions nécessaires au scénario. Configurez la connexion PostgreSQL et le fournisseur choisi avant de prévisualiser. Ollama utilise `NantesOllamaModel` avec `qwen3:1.7b` par défaut. Foundry accepte `NantesFoundryChatModel` et `NantesFoundryClassificationModel`. Ces valeurs se trouvent sous `Agentstration:Bootstrap:Parameters` et peuvent être sélectionnées dans l’assistant.

## Utiliser le déploiement

Ouvrez **Nantes - Assistant de veille avec mémoire** dans le Workspace. Les requêtes sur les actualités et les alertes utilisent les connaissances Nantes. Une requête peut déclencher l’acquisition quand la publication est absente ou a dépassé l’heure de fraîcheur. La mémoire Hindsight est attribuée à l’initiateur.

Lancez la Projection `nantes-classified-records` pour produire le corpus, puis interrogez **Nantes — Corpus classé**. Le corpus contient les documents originaux, leur catégorie et leur provenance.

Les manifestes du Pack se trouvent dans [deploy/bootstrap/packs/nantes](../../packs/nantes/pack.json). Après modification des manifestes et de leur version, régénérez l’archive du profil avec `python3 scripts/bootstrap/build-nantes-pack.py`. L’option `--check` vérifie la correspondance avec ces sources.

[Qualification du Pack Nantes](../../../../docs/qualification/nantes-workspace-pack.md)
