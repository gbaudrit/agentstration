# POC sur les tests des DataSources

Référence mesurée `integration/structured-data-ingestion` à `b4595d16c82df9b77fc89f2d65ec81ad7202e62e`. Branche de travail `poc/datasource-testing-strategy`.

Le temps médian de validation de la verticale mesurée baisse de 11,5 %. Le changement retire deux passages sur Agentstration et PostgreSQL, et place les variations de seuil et de données dans Fast. Les parcours techniques conservés couvrent notamment l’adoption, la publication et la lecture réelle.

## Audit et périmètre

Le parcours structuré de cette branche part d'une opération de Connected Service. Le Flow d'acquisition transmet son résultat au traitement de publication durable. Pour le RSS, une adaptation technique XML vers JSON porte ses propres versions et preuves de contrat. La validation JSON Schema et le mapping structurel précèdent la préparation ASC. `Agentstration.JsonSchemaToEdm` génère un modèle CSDL 4.01 ou mappe le schéma source vers un modèle existant. Les DataSpaces portent l'adoption du modèle et l'identité de l'entity set. Le provider prépare et scelle la publication. Le produit relit cette publication par preuve exacte et reconstruit sa matérialisation en vérifiant les identités et les digests. Les écritures gouvernées sur la tête d'un DataSpace et les projections Knowledge vers les anciennes collections relèvent de parcours distincts.

L'inventaire ci-dessous est qualitatif pour les composants connexes. Le comptage expérimental se limite aux méthodes filtrées dans la section de reproduction. Une ligne MSTest paramétrée compte pour un cas. Le niveau suit la frontière effectivement exercée.

| Ensemble repéré | Comportements et initialisation | Niveau et déplacement possible |
| --- | --- | --- |
| `Infrastructure.Tests` et `Schemas.Tests` | Acquisition HTTP avec frontière simulée, limites XML, analyse de fonctions, projection et explosion JSON, contrats et sélection de sous-schémas. Instances directes, registres locaux et schémas de fixture. | Unitaires et composants. Réutiliser leurs tests pour la grammaire et les limites élémentaires. |
| `JsonSchemaToEdm.Tests` | Conversion, types, noms, clés, sélection et correspondance à un modèle existant. Modèles et convertisseur réels. | Unitaires. Les parcours hébergés doivent surtout vérifier la publication de la version et son adoption exacte. |
| `Api.DataSources.Tests/OperationContentValidationTests` | Validation du contenu XML destiné à une opération. Registre réel et trois entrées en mémoire. | Unitaires déjà autonomes. Le déplacement dans Fast change la boucle d'exécution. |
| `Api.DataSources.Tests`, autres cas | Sources, samples, filtres, transformations, projection Knowledge, requêtes, accès, idempotence, annulation et reprise du Worker. La majorité emploie le host de test, son bootstrap SQLite et parfois un Worker AWP et un provider ASC. Les invariants statiques de contrat et d'identité constituent aussi des cas unitaires dans ce projet. | Les garanties HTTP, d'isolement et de reprise durable appartiennent à Integration. Analyse de compatibilité des séquences et normalisation des valeurs sont candidates à une migration ultérieure. |
| `Api.DataSources.Rss.Tests`, RSS et matérialisation | Publication RSS via les différentes positions de transformation, lecture d'Artefacts, configuration et adoption de DataSpace, accès structuré. Host, SQLite, fichiers locaux et Worker selon le cas. La famille `StructuredRss` ouvre aussi PostgreSQL. | Intégration. La limite du flux d'origine et le nombre de documents projetés peuvent être testés avant toute écriture. Les variantes des positions de transformation et la lecture réelle gardent des responsabilités propres. |
| `Api.Resources.Tests/DataSourceApiTests` | CRUD, profils, portée, autorisation, versionnement, découverte et promotion de cibles. Endpoints HTTP, SQLite et Worker selon le cas. | Intégration pour les contrats HTTP et les transitions persistées. Isoler la validation déterministe de configuration lorsqu'elle est vérifiée à plusieurs niveaux. |
| `Management.Bootstrap.Startup.Tests/AepDataSourceProfileBundleInstallerTests` | Installation de bundle, résolution de Tool bindings, planning, portée, refus d'appliquer un plan invalide et gestion des conflits. L'installateur est instancié directement avec des handlers d'enregistrement et des manifestes en mémoire. | Composants dans un projet de startup. Candidat à Fast lors d'une migration dédiée. |
| `Management.Storage.Tests/DataSourceQueryPersistenceTests` | Rechargement de brouillons et des versions immuables après redémarrage du store. SQLite réel. | Intégration de persistance. |
| `Asc.Tests` et `Extensions.PostgreSql.Tests` | Contrats ASC, protection du binding, continuations, capacités, publication, transactions et profils OData. Tests de protocole avec host de test et provider mémoire. Cas PostgreSQL avec base jetable, selon le profil. Certaines formes de schéma et de réponse sont vérifiées directement. | Intégration du protocole et du provider, plus règles isolées. Les providers mémoire et PostgreSQL prouvent des frontières distinctes. |
| `Console.Client.Tests` et `Console.Components.Tests` | ETags, rendu, édition, modèle, choix d'une destination et résultat de la requête. Handler HTTP simulé ou bUnit. | Composants. La validation serveur reste de la responsabilité du parcours de publication. |
| Playwright | Parcours gouverné Knowledge identifié dans le catalogue. Le parcours RSS vers DataSpace mesuré ici utilise TestServer et des résultats d'opération préparés par la fixture. | Bout en bout pour le parcours navigateur Knowledge. Aucun parcours navigateur dans le comptage expérimental. |

Sources principales de l'audit [référence sur les documents structurés](../reference/structured-documents.md) · [contrats de modèle et d'ingestion](../decisions/0290-asc-structured-ingress-binds-model-and-publication-evidence.md) · [écritures gouvernées DataSpace](../decisions/0292-dataspace-writes-seal-an-exact-head.md).

## Choix de la verticale

Les huit cas de `DataSourceDatasetTests.StructuredRss.cs` couvrent un même trajet de publication et éprouvent plusieurs points de décision. Ils exécutent l'application, enregistrent le Worker et passent par l'extension PostgreSQL. Cela fournit des observations sur l'assemblage et le stockage, avec un coût répété pour des décisions prises avant la transaction. Les trois cas de validation du XML entrant complètent la verticale en amont. L'acquisition du flux reste représentée par le résultat de l'opération existante et le RSS de fixture. Le POC ne dépend d'aucun flux RSS public.

## Testabilité et changements de production

- `StructuredContentIngestion` réunit autorisation, résolution du DataSpace, adaptation, lecture bornée, preuves et négociation ASC. Les deux opérations de préparation de l'entrée ont une responsabilité autonome à la frontière entre contenu natif et JSON logique. `StructuredIngestionInput` extrait leur code interne. Le service continue de choisir l'adaptation acceptée, de résoudre la cible, de fabriquer les preuves et d'appeler le provider.
- `DataSourceDatasetAcquisitionService` orchestre la publication durable et la persistance de ses transitions. Le contrôle de la décision métier et la validation d'un acquittement perdu requièrent des niveaux différents. Le Workflow et ses ports restent en place dans le POC.
- L'adoption et la résolution de ressources appellent des services concrets qui vérifient portée, permissions et versions. Les parcours de création sont donc coûteux à traverser pour tester uniquement l'adaptation ou la projection. Une réécriture du graphe de dépendances aurait élargi le POC. Les tests appellent le moteur XML, le convertisseur EDM et le moteur CSDL directement.
- La validation déterministe est déjà séparée de la persistance dans `CsdlDocumentModel.Materialize`. Le provider PostgreSQL utilise cette classe avant de préparer sa transaction. Le contrôle du nombre appartient à cette frontière. L'ASC dispose également d'une garde de capacité sur le résultat du provider.
- `TimeProvider` existe déjà dans le serveur ASC et l'orchestration. L'horloge fixe du test couvre la validité de l'échéance. La boucle du Worker et le polling HTTP restent un coût des tests hébergés. L'usage du registre de schémas, de fonctions statiques pures et du conteneur dans les points de composition ne constitue pas un défaut d'isolation.

### Doubles et composants réels

Les tests utilisent MSTest et ses assertions. Le POC ajoute Moq au seul projet `Agentstration.Infrastructure.Tests` pour simuler la frontière de publication ASC. Les tests de composants exécutent les profils RSS du dépôt, `XmlToJsonFunction`, `JsonSchemaConverter`, `CsdlDocumentModel` et `AscDocumentServer` dans le processus de test. La fixture fournit l'autorisation ASC. Le mock délègue la matérialisation au moteur CSDL réel et intercepte la demande de préparation. Les cas de rejet vérifient avec `Times.Never` qu'aucune préparation ne franchit la frontière de persistance.

### Inventaire Moq et revue de la verticale

Les métriques concernent les **14 cas rapides du POC** découverts par MSTest, avec une ligne par variante paramétrée. Le filtre rapide comprend les nouveaux cas et les trois validations XML relocalisées. Les six cas PostgreSQL conservés continuent de mesurer les garanties d'intégration dans le tableau avant/après.

| Indicateur | Valeur |
| --- | ---: |
| Cas utilisant Moq | 4 |
| Cas sans mock | 10 |
| Fakes avec état introduits | 0 |
| Dépendances mockées par cas, moyenne sur les 14 cas | 0,29 (4/14) |
| Dépendances mockées par cas, moyenne sur les 4 cas Moq | 1 |
| Dépendances mockées par cas, maximum | 1 |
| Configurations Moq par cas Moq, moyenne / maximum | 3,5 / 4 |

La dépendance comptée est le provider ASC, matérialisé par un seul proxy par cas. `IAscDocumentProvider` porte le proxy. `IAscStructuredMaterializer` fournit les capacités et l'acceptation de la fixture, puis délègue à `CsdlDocumentModel.Materialize`. `IAscDocumentPublisher` représente la préparation de la publication. Le cas nominal configure cette préparation dans Arrange. Les deux rejets gardent uniquement une vérification d'absence de préparation dans Assert. L'horloge fixe et le grant ASC sont des stubs. Le précédent fake d'enregistrement a été remplacé par le proxy et par la capture d'une copie de la liste des documents.

| Cas Moq dans `RssStructuredIngestionTests` | Résultat et observation de la frontière |
| --- | --- |
| `SelectedFeedItemsReachPublicationWithExactEvidence(0)` | Le flux vide donne un reçu de zéro document. Le reçu rejoué conserve la même empreinte de publication. |
| `SelectedFeedItemsReachPublicationWithExactEvidence(2)` | Le seuil exact est accepté. Le reçu conserve les empreintes et les deux titres sont capturés sans le champ exclu du mapping. La configuration exige la destination ASC et l'identifiant de publication attendus. |
| `RecordLimitRefusesTheBatchBeforePreparingPublication` | Le serveur réel renvoie le code de dépassement et les quantités. `Times.Never()` vérifie l’absence de préparation, quelle que soit sa destination. |
| `InvalidLogicalValueReportsItsSchemaPathWithoutPreparingPublication` | La validation réelle renvoie le chemin et la règle sans inclure la valeur d'entrée. `Times.Never()` vérifie l’absence d’écriture. |

La revue a relevé trois points dans la première version Moq du POC (`a8577c1a`). Le comportement loose était implicite, les matchers n'imposaient aucune identité au provider et la préparation nominale était configurée pour les rejets. L'usage explicite de `MockBehavior.Loose`, les matchers sur le store, la sélection DataSpace et l'identité de publication, ainsi que l'Arrange propre au nominal corrigent ces points. Aucun test de cette verticale n'a justifié un refactoring de production supplémentaire. Le découpage initial de `StructuredIngestionInput` concerne la préparation des données et précède le recours à Moq.

Les matchers génériques sur la requête et le contexte dans `Times.Never()` sont intentionnels. Le rejet interdit toute préparation, y compris vers une autre cible. Le jeton de l'appelant devient un jeton lié dans le serveur ASC. Les scénarios Moq portent sur la publication et transmettent ce jeton au moteur réel. Le cas sans mock `OriginalInputReadHonorsCancellation` exerce séparément l'annulation de lecture. Les garanties de tenants et de workspaces restent exercées par les cas API de portée et d'autorisation du POC. Le mock de publication n'implémente pas une transaction ou une persistance idempotente.

### Vérification NuGet

`Moq` **4.21.0** est la version stable déclarée dans `Directory.Packages.props`, avec une référence dans `Agentstration.Infrastructure.Tests`. Sur `net10.0`, NuGet sélectionne les assemblies `net6.0` de Moq et `Castle.Core`. Le projet compile avec ces versions. La chaîne transitive résolue est `Moq 4.21.0` (BSD-3-Clause) → `Castle.Core 5.2.1` (Apache-2.0) → `System.Diagnostics.EventLog 6.0.0` (MIT). Les versions et licences proviennent du fichier `project.assets.json` et des manifestes NuGet installés. [Moq](https://www.nuget.org/packages/Moq/4.21.0) · [Castle.Core](https://www.nuget.org/packages/Castle.Core/5.2.1) · [System.Diagnostics.EventLog](https://www.nuget.org/packages/System.Diagnostics.EventLog/6.0.0).

Le contrôle des avis NuGet du 7 décembre 2026 n'a retourné aucun paquet vulnérable pour le projet de tests, dépendances transitives incluses. Les archives Moq et Castle.Core ne contiennent ni cible de build, ni analyseur, ni outil à exécuter. La recherche de marqueurs de télémétrie et d’API HTTP dans les DLL sélectionnées est revenue vide. La trace d’exécution a observé uniquement le socket Unix de diagnostic .NET, avec zéro appel réseau IP pour ces cas. Les 14 cas ciblés passent également dans le sandbox sans permission réseau ajoutée. Ces observations portent sur les binaires et scénarios du POC.

```bash
dotnet package list --project tests/Agentstration.Infrastructure.Tests/Agentstration.Infrastructure.Tests.csproj --vulnerable --include-transitive --no-restore
strace -f -qq -e trace=network -o /tmp/poc-rss-network.trace \
  dotnet tests/Agentstration.Infrastructure.Tests/bin/Release/net10.0/Agentstration.Infrastructure.Tests.dll \
  --filter 'FullyQualifiedName~RssStructuredIngestionTests' --minimum-expected-tests 6 --progress off
```

## Matrice comportementale

| Garantie | Avant | Après |
| --- | --- | --- |
| Validation du contenu natif plutôt que de l'enveloppe, racine invalide et XML interdit | Trois lignes de `XmlAdoptionValidatesNativeContentRatherThanTheJsonEnvelope` dans le module API. | Les mêmes trois lignes dans le module Fast. |
| Limite de l'entrée originale avant adaptation, octets UTF-8 et lecture en blocs | Ligne RSS avec deux grandes descriptions et entrée maximale de 100 000 octets. L'acquisition échoue sans publication. | `OriginalInputLimitCountsBytesAcrossChunks` vérifie la limite exacte et le dépassement sur la lecture de production. Le cas RSS de rejet logique conserve l'assertion de transition d'échec et d'absence de Publication, Receipt et Manifest. |
| Limite du nombre avant préparation ASC | Ligne RSS à deux documents pour une limite provider de un. | `RecordLimitRefusesTheBatchBeforePreparingPublication` traverse le vrai serveur et modèle. Il vérifie le code, la catégorie de rejet, les valeurs du diagnostic et l'absence de requête de préparation. Le nominal à limite exacte vérifie l'acceptation. |
| Limite du JSON logique, y compris les champs exclus du mapping | Ligne RSS avec deux grandes descriptions et plafond provider de 100 000 octets. | Ligne conservée pour la configuration et le rejet sur le provider réel. Le composant ajoute la vérification du contrôle local avant publication. |
| Diagnostic de validation du schéma logique, chemin et confidentialité | Cas RSS de date invalide et diagnostic transmis à l'Acquisition et au Flow. | Cas conservé pour la propagation et le résultat durable. Le test de composant vérifie la violation ASC et l'absence de préparation. Le test de conversion XML exerce aussi le rejet d'une date en entrée du moteur. |
| Flux vide, nominal, contenu au-delà de 64 Kio et 101 documents | Quatre lignes RSS nominales avec lecture, mapping et pagination sur PostgreSQL. | Quatre lignes conservées, avec couverture au niveau composant du flux vide et des documents sélectionnés envoyés à la préparation. |
| Prévisualisation, refus d'une génération obsolète, publication et adoption d'un modèle exact | Scénarios RSS hébergés et tests de configuration matérialisation/DataSpace. | Cas hébergés restants, complétés par la génération EDM réelle dans le test de composant. |
| Scellement, identité DataSpace, preuve immuable, reconstruction, OData, lectures bornées | Scénarios RSS et conformance ASC/PostgreSQL. | Cas conservés. Le mock de publication permet de vérifier les preuves produites et leur stabilité pour les mêmes entrées. L'idempotence transactionnelle reste prouvée par les tests de conformance et de publication durable. |
| Annulation, erreurs provider, permissions et reprise durable | Cas `Lifecycle`, `StorageFailures`, `DurablePublication`, `WorkerRecovery`, `OutcomeRecovery`. | Cas conservés. La lecture en flux ajoute un contrôle unitaire d'annulation. |
| Stratégies de matérialisation publiées, mapping inline et alternatives de stockage | Tests de configuration et d'adoption dans `Materialization.cs`, ingestion inline dans `StructuredRss.cs`, conformance ASC/PostgreSQL et stockage local dans les cas RSS adjacents. | Les mêmes frontières d'intégration restent couvertes. Le composant se concentre sur le mapping inline qui génère une clé EDM. |

La suppression porte sur deux lignes du seul test paramétré `RssRunsIntoDataSpaceWithoutTransformationCalls`. Les garanties de traduction commune des erreurs et de publication durable restent exercées par les cas hébergés conservés. La réponse HTTP complète pour chacun des deux codes retirés n'est plus rejouée avec le provider PostgreSQL. Les nouveaux tests inspectent ces codes au point d'émission et vérifient, pour le plafond de documents, la réponse ASC structurée. Les tests de compatibilité relationnelle s'appuient sur les cas PostgreSQL conservés.

## Résultats avant et après

La comparaison initiale porte sur le sous-ensemble décrit par les deux filtres de mesure. La colonne Après du tableau reprend les mesures du premier POC (`ec947760`). La première version avec Moq (`a8577c1a`) a obtenu une médiane de 1,124 s pour le filtre rapide sur trois passages après échauffement. Chaque cas est compté une fois. Les suites complètes servent à la vérification de non-régression et sont rapportées séparément.

| Indicateur | Avant | Après | Évolution |
| --- | ---: | ---: | ---: |
| Tests unitaires | 3 | 8 | +5 |
| Tests de composants | 0 | 6 | +6 |
| Tests d'intégration | 8 | 6 | −2 (−25 %) |
| Tests de bout en bout | 0 | 0 | 0 |
| Nombre total de tests | 11 | 20 | +9 |
| Temps d'exécution des tests rapides, médiane | 0,729 s | 0,953 s | +0,224 s |
| Temps d'exécution du filtre RSS, médiane | 39,572 s | 34,700 s | −4,872 s |
| Temps d'exécution total des deux filtres, médiane des sommes | 40,294 s | 35,653 s | −4,641 s (−11,5 %) |
| Tests nécessitant un host Agentstration | 8 | 6 | −2 |
| Tests nécessitant une base réelle, SQLite et PostgreSQL dans les mêmes cas | 8 | 6 | −2 |
| Tests nécessitant PostgreSQL hors du processus, avec extension ASC locale | 8 | 6 | −2 |
| Tests nécessitant un service distant | 0 | 0 | 0 |
| Couverture de code, lignes instrumentées de la verticale | 676 / 1227 (55,09 %) | 678 / 1228 (55,21 %) | +0,12 point |
| Couverture comportementale | Deux limites prouvées via les parcours hébergés | Deux limites prouvées au niveau unitaire et composant. Frontières communes vérifiées par les cas restants. | Voir la matrice. |

| Temps mur en secondes | Avant, brut | Après, brut |
| --- | --- | --- |
| Filtre RSS, quatre passages | 40,145 · 41,280 · 39,572 · 39,420 | 35,323 · 36,209 · 34,700 · 34,642 |
| Filtre rapide, quatre passages | 0,830 · 0,729 · 0,722 · 0,735 | 1,156 · 0,991 · 0,953 · 0,917 |
| API RSS, module complet avec PostgreSQL | 57,167 (13 cas) | 52,856 (11 cas) |
| Infrastructure, module complet | 2,099 (191 cas) | 2,289 (205 cas) |
| Restauration NuGet | 11,179 | 5,273 |
| Build Release | 218,241 | 57,900 |

Le temps des deux variantes hébergées retirées représente environ 5,0 s par passage en médiane d'après leurs durées TRX. La commande rapide du POC exécute les contrôles correspondants avec les autres contrôles de la verticale en 0,953 s. Pour une boucle qui modifie les règles d'entrée ou de mapping, ce filtre permet d'obtenir un premier verdict sans le délai du Worker. Le temps par module complet est une observation unique. La restauration et le build de référence suivaient le changement de checkout. Le passage final était incrémental. Leur écart décrit deux états du cache de build.

### Validation des garanties

- Après revue Moq, les 205 cas du projet de tests Infrastructure passent. Chaque méthode utilisant Moq passe isolément. Les 14 cas ciblés passent avec quatre workers MSTest au niveau des méthodes.
- Baseline avant tout changement et passage intermédiaire après extraction. Les huit cas RSS avec PostgreSQL ont tous réussi à chaque passage. Le module RSS complet de référence a réussi ses 13 cas.
- Nouveau filtre rapide. Les 14 cas ont réussi dans le sandbox sans permission réseau ajoutée et sans variable PostgreSQL. Les fixtures d'essai n'ouvrent ni SQL, ni transport HTTP, ni processus Worker. Les entrées, l'horloge ASC et l'état du provider d'essai sont propres à chaque test. Les 14 cas ont aussi réussi avec quatre workers MSTest en parallèle au niveau des méthodes.
- Contrôles négatifs. Pour les deux règles, remplacer temporairement `>` par `>=` a fait échouer le contrôle d'acceptation à la limite exacte. Les deux sources ont été rétablies et comparées à leur copie avant la compilation finale.
- Les tests hébergés vérifient encore les vrais endpoints, le binding ASC, l'adoption du modèle, la persistance, le scellement et les lectures. Le refactoring est interne et n'ajoute aucune référence dans les projets de production.
- La solution Fast a réussi 3 531 cas, dont la suite Architecture. La solution Integration a réussi 1 843 cas sur 1 892, avec 49 cas optionnels ignorés lors de l’exécution standard. Ces cas requièrent un PostgreSQL configuré ou un provider de modèles réel.
- Avec PostgreSQL, le module RSS a réussi ses 11 cas. Les deux filtres API DataSources ont réussi 14 cas, dont les 12 ignorés dans le passage standard, sur la publication, la reprise provider et les requêtes. Le filtre de conformance de l’extension PostgreSQL a réussi 38 cas. La suite autonome `JsonSchemaToEdm.Tests` a réussi 15 cas.

## Protocole de mesure

Environnement Cloud Debian 13 x64, quatre vCPU, 16 Gio, SDK .NET 10.0.300 et runtime 10.0.8. Build Release, caches NuGet conservés, Aspire CLI 13.6.5 sur le PATH pour la solution racine. Le PostgreSQL 17.12 de test écoute sur la boucle locale et utilise une base jetable. L’adaptateur PostgreSQL ouvre une base réelle dans les cas RSS mesurés. Le plan de contrôle local utilise SQLite. La fixture démarre dans le processus de test le Worker AWP et un host distinct pour l’extension ASC, joignable via la boucle locale. Aucun service distant ne participe à la mesure.

Les commandes ci-dessous s'exécutent depuis la racine de chaque révision. Exporter `AGENTSTRATION_TEST_ASC_POSTGRES` avec la chaîne de connexion à l’instance PostgreSQL jetable utilisée pour les deux séries. Lancer les deux commandes ciblées en série quatre fois. Les tableaux retiennent la médiane des trois passages qui suivent le premier. `time` mesure le temps mur du processus `dotnet`, incluant découverte, initialisation, cas et nettoyage. TRX donne la durée de chaque cas, qui inclut son initialisation et son nettoyage. Le démarrage du host RSS n'a pas été instrumenté séparément. Compilation, restauration de packages et collecte de couverture sont mesurées à part. La boucle chaude sans compilation est une mesure locale, avec un module à la fois et le parallélisme interne MSTest du dépôt. Le projet RSS porte `DoNotParallelize`.

```bash
export TIMEFORMAT='%3R'
time dotnet restore Agentstration.slnx
time dotnet build Agentstration.slnx -c Release --no-restore -m:4 --disable-build-servers

rss='tests/Agentstration.Api.DataSources.Rss.Tests'
rss_filter='FullyQualifiedName~RssRunsIntoDataSpaceWithoutTransformationCalls|FullyQualifiedName~RejectedLogicalInputReportsItsSchemaPathInTheAcquisitionAndFlowRun'
fast='tests/Agentstration.Api.DataSources.Tests'
fast_filter='FullyQualifiedName~OperationContentValidationTests'
# Sur la branche POC, utiliser les deux valeurs suivantes.
# fast='tests/Agentstration.Infrastructure.Tests'
# fast_filter='FullyQualifiedName~OperationContentValidationTests|FullyQualifiedName~StructuredIngestionInputTests|FullyQualifiedName~RssStructuredIngestionTests'

flags=(-c Release --no-build --max-parallel-test-modules 1 --progress off --report-trx)
time dotnet test --project "$rss" "${flags[@]}" --filter "$rss_filter" --results-directory /tmp/poc-rss
time env -u AGENTSTRATION_TEST_ASC_POSTGRES dotnet test --project "$fast" "${flags[@]}" --filter "$fast_filter" --results-directory /tmp/poc-fast

# Comparaison des modules complets, avec un passage de chaque côté.
time dotnet test --project "$rss" "${flags[@]}" --results-directory /tmp/poc-rss-module
time env -u AGENTSTRATION_TEST_ASC_POSTGRES dotnet test --project tests/Agentstration.Infrastructure.Tests "${flags[@]}" --results-directory /tmp/poc-infra-module

# Collecte à part, avec les exclusions du dépôt.
coverage=(--coverage --coverage-output-format cobertura --coverage-settings "$PWD/scripts/ci/coverage.settings.xml")
dotnet test --project "$rss" "${flags[@]}" --filter "$rss_filter" "${coverage[@]}" --results-directory /tmp/poc-rss-coverage
env -u AGENTSTRATION_TEST_ASC_POSTGRES dotnet test --project "$fast" "${flags[@]}" --filter "$fast_filter" "${coverage[@]}" --results-directory /tmp/poc-fast-coverage

# Validation fonctionnelle générale sur le POC, avec les options par défaut.
unset AGENTSTRATION_TEST_ASC_POSTGRES
dotnet test --solution Agentstration.Tests.Fast.slnx -c Release --no-build --minimum-expected-tests 777 --max-parallel-test-modules 4
dotnet test --solution Agentstration.Tests.Integration.slnx -c Release --no-build --minimum-expected-tests 954 --max-parallel-test-modules 2
```

La couverture ciblée regroupe les lignes instrumentées des sources suivantes. Fusionner les deux rapports Cobertura de la même révision par couple `(filename, number)`, à partir des entrées `class/lines/line`. Une ligne est couverte si au moins un rapport donne `hits > 0`. La configuration de couverture du dépôt exclut certains corps générés, notamment des machines à états async. Le dénominateur peut varier après extraction. Cette mesure décrit la verticale sur cette machine. L’extrapolation à la CI globale demanderait ses propres mesures. Pour la couverture des erreurs et de la publication, la matrice et les contrôles négatifs complètent cette mesure.

- `OperationContentValidation.cs`, `DataSourceDatasetAcquisitionService.Publication.cs`, `XmlToJsonFunction.cs`
- `StructuredContentIngestion.cs`, `StructuredIngestionInput.cs`, `StructuredDataSpaceStorage.cs`, `DataSpaceMaterialization.cs`, `StructuredModelAuthoring.cs`
- `CsdlDocumentModel.cs`, `AscStructuredIngestion.cs`, `PostgreSqlDocumentProvider.cs` et les sources de `Agentstration.JsonSchemaToEdm`

## Proposition de Testing Policy pour le harness

1. Décrire le comportement observable, les garanties existantes concernées et la frontière qui peut le faire échouer. Consulter les tests en place avant d'en ajouter.
2. Choisir le niveau le plus bas qui exerce cette frontière. Utiliser MSTest et les assertions du dépôt. Qualifier la portée selon les dépendances effectives du test.
3. Garder réels les modèles, validateurs, transformations, mappings et autres règles déterministes. Simuler les systèmes distants, l'accès aux stores et l'horloge lorsque ces frontières n'appartiennent pas à la garantie. Privilégier Moq pour les frontières exposées par une interface. Utiliser un handler pour la frontière HTTP et un fake local pour un état réutilisé. Réserver les vérifications d'interactions aux effets qui font partie du contrat.
4. Mettre les tests sans host, SQL, processus enfant ou réseau dans Fast. Conserver en Integration les tests de composition, de transport, de persistance et de reprise. Réserver les parcours bout en bout aux cheminements complets qui justifient un environnement représentatif. Indiquer comment lancer chaque suite.
5. Conserver les intégrations qui vérifient le provider réel, les transactions, l'autorisation, les versions et le transport. Une fixture mémoire peut vérifier le contrat applicatif. La preuve SQL exige un moteur relationnel et le provider concernés.
6. Justifier chaque remplacement en faisant correspondre assertions et scénarios. Vérifier le remplacement avant de réduire le test d'origine. Exécuter un contrôle négatif ciblé lorsque son coût le permet et rétablir les sources avant la validation finale.
7. Livrer les commandes, les résultats obtenus, les scénarios optionnels et les limites de mesure. Documenter les obstacles d'isolation avec les responsables du code avant d'élargir un refactoring.

### Conventions Moq proposées

- Instancier le système sous test avec ses implémentations métier réelles et ses ports existants. Organiser Arrange, Act, Assert. Utiliser une fixture locale par cas, avec des préconditions visibles et des setups limités au comportement exercé.
- Déclarer `MockBehavior.Loose` explicitement et configurer les réponses dont dépend le scénario. Choisir `Strict` lorsque les appels imprévus constituent une anomalie fonctionnelle. Réserver les partial mocks, `CallBase` et les mocks récursifs aux cas historiques justifiés. La conception des ports reste guidée par la cohésion et la frontière métier.
- Utiliser des égalités ou des prédicats courts pour les identités qui comptent. Capturer avec `Callback` les arguments complexes et copier leur état s'il peut changer. Examiner les comportements successifs avec `SetupSequence` ou l'ordre via `MockSequence` uniquement lorsque le protocole ou le retry en dépend.
- Vérifier d'abord les résultats. Utiliser `Verify` avec une attente explicite pour les effets observables et `Times.Never()` pour une écriture interdite. Réserver `VerifyNoOtherCalls` aux garanties d'exclusivité. Garder les setups de données indépendants des vérifications globales comme `VerifyAll`.
- Attendre les opérations avec `await` et respecter leur type de retour. Utiliser une horloge contrôlée et la complétion explicite des tâches pour tester l'annulation ou les retries. Vérifier la propagation du jeton lorsque cette garantie est testée. Préférer les mécanismes natifs adaptés comme `HttpMessageHandler`, `TimeProvider`, `NullLogger<T>` et `Options.Create()`.
- Employer un stub pour une donnée fixe et un fake dédié lorsqu'un état réutilisable simplifie le scénario. Une configuration profonde ou des callbacks riches justifient un examen du couplage. Garder les requêtes `IQueryable`, les contraintes et les transactions à leur frontière relationnelle réelle, sans mock de `DbContext` ou de `DbSet`.
- Vérifier versions, dépendances, licences, avis et comportement réseau lors d'un changement de version. Réserver la référence Moq aux projets de tests.

Ces conventions complètent les exemples officiels et le choix de stratégie pour EF Core. [Moq Quickstart](https://github.com/devlooped/moq/wiki/Quickstart) · [Stratégies de tests EF Core](https://learn.microsoft.com/en-us/ef/core/testing/choosing-a-testing-strategy).

### Checklist appliquée aux quatre cas Moq

- [x] Le serveur ASC et les moteurs RSS, EDM et CSDL sont des instances réelles.
- [x] Le proxy représente le provider qui reçoit les écritures ASC.
- [x] Les règles de validation, mapping et matérialisation s'exécutent dans le code de production.
- [x] Chaque scénario dispose des seuls setups nécessaires. La préparation est configurée dans les deux cas nominaux.
- [x] Chaque cas crée son proxy, ses données et sa capture.
- [x] Les configurations contrôlent le store, la sélection DataSpace et l'identité de publication lorsque ces arguments sont significatifs.
- [x] Les assertions portent d'abord sur les reçus, les documents et les diagnostics.
- [x] Les vérifications Moq protègent la frontière d'écriture. Les lectures de capacités et l'ordre interne restent libres.
- [x] Les cas de dépassement et de schéma invalide vérifient explicitement l'absence de préparation.
- [x] La valeur exacte des jetons liés et le nombre d'appels de préparation en nominal restent libres. L'annulation de lecture a son propre cas.
- [x] Les données, l'horloge et la réponse de la frontière sont déterministes.
- [x] Le filtre rapide passe sans accès réseau ajouté ni base réelle. La trace confirme l'absence d'appel réseau IP dans les cas RSS.
- [x] Les cas réussissent par méthode isolée et dans une exécution avec quatre workers au niveau des méthodes.
- [x] Le choix tient compte de l'ancien fake d'enregistrement, remplacé par un proxy simple. Les cas purement déterministes du filtre restent sans mock.
- [x] Les tests PostgreSQL conservés exercent l'adoption, le scellement, la relecture et la pagination réelle.

### Checklist de review des tests d'agents

- Le nom et les assertions désignent-ils un comportement observable, avec une cause d'échec identifiable ?
- Le choix du niveau correspond-il à la frontière effectivement exercée ?
- La fixture réutilise-t-elle le vrai moteur métier et simule-t-elle seulement les frontières appropriées ?
- Les cas pertinents de données absentes ou invalides, de seuil, d'annulation et d'échec sont-ils attribués à un niveau précis ?
- Les horloges, identités, ressources et données temporaires sont-elles sous le contrôle du test ? L'exécution isolée et dans la suite donne-t-elle le même résultat ?
- Les contrats HTTP, d'autorisation, de persistance et d'idempotence durable ont-ils toujours un test à leur frontière réelle ?
- Chaque suppression est-elle reliée à des assertions de remplacement déjà validées ?
- Le test est-il enregistrable dans la solution de sa lane, reproductible via une commande locale et couvert par l'inventaire CI applicable ?

## Recommandations de généralisation

- Conserver les solutions Fast et Integration comme inventaires d'exécution. Pour les nouveaux modules justifiant une séparation, utiliser `Agentstration.<Domaine>.Tests` pour les règles et composants sans infrastructure, `Agentstration.<Domaine>.Api.Tests` pour HTTP, `Agentstration.<Domaine>.Storage.Tests` pour la persistance et le catalogue Playwright pour les parcours. Ajouter des catégories `Unit` et `Component` uniquement lorsqu'un consommateur en a besoin dans un module mixte. Les tags existants d'intégrations optionnelles conservent leur sens.
- Migrer par familles de variantes. Les premiers candidats repérés sont les validations natives déjà autonomes dans les projets API, et le composant d'installation de bundles déjà isolé, puis la compatibilité des séquences et la normalisation pure testées après bootstrap. Conserver une preuve de transport ou de transaction par contrat technique réellement distinct et attribuer les variations de données au composant propriétaire.
- Séparer la préparation déterministe des entrées, les décisions métier, les effets durables et leur traduction au transport. Exposer ces responsabilités par les points d'entrée et les ports existants. Réserver une nouvelle abstraction aux frontières qui ont des responsabilités propres.
- Lors d'une suite du POC, mesurer Fast et Integration sur des runners comparables et préserver les vérifications d'inventaire, la couverture et les diagnostics par module. Exécuter Fast tôt dans la boucle des agents et réserver les tests hébergés aux changements exigeant leurs frontières. Garder en CI une voie obligatoire pour les deux suites fonctionnelles et des preuves provider sur un PostgreSQL jetable.
- Suivre la médiane et le p95 par module, les temps de build, de démarrage et d'exécution, le nombre de cas qui ouvrent un host ou une base, les reprises, les inconclusifs, les échecs intermittents et les comportements couverts à plusieurs niveaux. Lire les évolutions avec la matrice et la composition des tests. Les résultats du POC ne fixent aucun ratio cible.
