# POC MockServer pour les tests d’intégration agentiques

## Analyse préalable

Base de référence `07465c2d24b0b90f1baef4f5db7d98be4a3b28a7` (`origin/main`).

| Couche | Existant et réutilisation |
| --- | --- |
| Tests rapides | `DeterministicChatClient`, les clients scriptés et les doubles Moq couvrent les décisions locales. Les garder dans les suites fonctionnelles sans Docker. |
| AEP / fournisseurs | Les tests `AepVerticalTests` vérifient les contrats et les options avec des contributions en mémoire. `OllamaReasoningPropagationTests` exerce le vrai résolveur, l’extension et OllamaSharp avec un `HttpMessageHandler` synthétique. Le POC remplace ce dernier point par un serveur TCP et conserve le protocole natif. |
| AWP / MAF | `AwpAssignmentExecutorTests` couvre le Worker et les protocoles avec des réponses d’inférence locales. `ApiResourceTestFixtures/AwpTestWorker.cs` fournit le Worker réel et le transport AWP via TestServer. Sur le chemin managé, l’autorité résout le Model Profile et exécute les opérations d’inférence et d’outils par le gateway AWP. Voir ADR-0168. |
| Configuration | L’extension Ollama accepte `Ollama:Endpoint` puis la chaîne de connexion Aspire `ollama`. Le Model Provider désigne l’extension et sa contribution AEP. L’inventaire passe par `/api/tags` et `/api/show` puis le Model Profile référence le modèle découvert. LocalAI prend `LocalAI:Endpoint` et utilise Chat Completions, `/v1/models` et `/v1/models/capabilities`. |
| Foundry | `FoundryConnection` exige une URL DNS HTTPS et des chemins projet et inférence précis. `FoundrySecureTransport` conserve la validation TLS, refuse les redirections, ignore le proxy et filtre les adresses privées selon une allowlist explicite. Le mode ApiKey accepte une valeur fictive. Une validation complète demande un certificat de test approuvé par le client pour un nom local autorisé. Voir ADR-0128 à 0134. |
| Usage | Ollama expose `prompt_eval_count` et `eval_count`. L’adaptateur les transmet via AEP à `UsageDetails`, à la passerelle AWP puis au Run. `RuntimeWorkerAssignmentTests.ModelUsage` et `FlowRunTokenUsageTests` isolent l’ingestion et la consolidation des preuves. Les ADR-0326 et 0327 décrivent l’attribution et la couverture. |
| Durabilité | `main` contient les Tools différés publiés, les checkpoints et le Worker de reprise. Voir les commits `25f7e158` (#1556), `f6a3e664` (#1688), `77bd5ac3` (#2726), les ADR-0302 à 0307 et le [dossier de qualification](deferred-tool-qualification.md). Le POC expérimental de l’ADR-0308 et les branches `integration/durable-agent-execution`, `codex/durable-tool-qualification` et `poc/awp-deferred-knowledge-tool` servent de références historiques. L’ADR-0362 (#2885) propose une évolution des métriques. La campagne se fonde sur les capacités au commit ci-dessus. |
| Playwright | Le projet Console historique démarre un serveur Web isolé en mode Deterministic. La campagne produit sous `automation/playwright` sait démarrer les extensions Git/Ollama, l’autorité et le Worker. Vérifier la réutilisation de cette topologie pour un Run managé. Voir ADR-0117 et 0118. |
| Docker / CI | Compose fournit des topologies par fournisseur, Aspire consomme une instance Ollama locale (ADR-0029, 0099). Les tests du POC ont besoin de Docker et d’un workflow manuel séparé des inventaires Fast, Integration et Coverage. |

## Étude technique et stratégie

Le tag upstream `mockserver-9.4.1` pointe sur `40f5b502538ebb9d69e8a16ff2ac84eb0b8f4f26`. L’image `mockserver/mockserver:9.4.1` a été téléchargée avec le digest `sha256:26fbb78c1b86815981867bcf202f5c9d35ab4b6aa8102e7a786f8ba21b6799f2`. NuGet publie `MockServerClient` et `MockServer.Testcontainers` 9.4.1, ainsi que `Testcontainers` 4.17.0.

- Les tests du client upstream `LlmBuilderTests` vérifient la sérialisation des codecs, des appels d’outils, de l’usage, de la physique du streaming et des états. Les codecs serveur ont des formes distinctes pour Chat Completions, Responses et Ollama. Ollama encode des lignes NDJSON et porte l’usage sur la ligne finale. Chat Completions émet l’usage en SSE lorsque `stream_options.include_usage` est demandé. L’identifiant d’appel natif de Chat Completions est transporté dans les messages outils. Ollama n’a pas ce champ sur ses messages d’outils. La corrélation interne doit être vérifiée via AEP/AWP et le Run.
- L’automate avance à la sélection d’une attente. L’isolation native du scénario utilise l’en-tête, le cookie ou le paramètre de requête choisi. Un nom de scénario seul n’identifie aucune requête. Dans le chemin Ollama, apparier le prompt ou le modèle et l’état avec des valeurs déterministes. Tester l’isolation par en-tête séparément avec un client capable de l’émettre. Le produit ne garantit pas la propagation d’un Run ID à Ollama.
- Un seul serveur par processus MSTest. Les tests de premier niveau sont sérialisés. Les vagues concurrentes restent dans leur méthode sans reset pendant leur exécution. Le reset et la collecte des requêtes sont sous le contrôle du test. La configuration impose SIMULATE, boucle locale et des attentes exclusivement locales.
- Qualifier le codec Ollama derrière l’extension, puis le Worker et le Run. Utiliser Chat Completions derrière LocalAI et le SDK OpenAI pour Responses. Traiter les erreurs par attentes HTTP ou mécanismes natifs de chaos lorsque la panne doit survenir pendant le flux. Consigner le comportement attendu du client avant le premier essai.
- Mesurer séparément le téléchargement, la disponibilité du conteneur, les appels chauds et les vagues d’isolation. Conserver des traces synthétiques vérifiables.

[Sources MockServer 9.4.1](https://github.com/mock-server/mockserver-monorepo/tree/mockserver-9.4.1) · [Codecs LLM](https://www.mock-server.com/mock_server/llm_response_mocking.html) · [Scénarios avec état](https://www.mock-server.com/mock_server/stateful_scenarios.html) · [Client .NET](https://www.nuget.org/packages/MockServerClient/9.4.1)

## Reproduction locale

Prérequis de la suite MSTest : SDK .NET 10.0.300 et Docker local en mode conteneurs Linux. Depuis la racine du dépôt :

```bash
dotnet build tests/Agentstration.ModelProviders.MockServer.slnx --configuration Release
dotnet test --solution tests/Agentstration.ModelProviders.MockServer.slnx --configuration Release --no-build \
  --minimum-expected-tests 19 --report-trx --results-directory "$PWD/artifacts/mockserver-poc" --output Detailed
```

Le projet utilise MSTest 4.3.3, Microsoft Agent Framework 1.16.0, OllamaSharp 5.4.30, MockServerClient 9.4.1, Testcontainers 4.17.0 et le client OpenAI .NET 2.15.0. Le module NuGet `MockServer.Testcontainers` 9.4.1 a été vérifié dans le registre. Le POC utilise le constructeur générique Testcontainers pour épingler le digest et lier le port hôte à `127.0.0.1`.

Pour Playwright, terminer le build des hôtes avant de lancer le script. Le parcours réutilise le bootstrap et les objets de page de la campagne produit. Suivre la [préparation Playwright](https://github.com/gbaudrit/agentstration/blob/main/automation/playwright/README.md) puis utiliser :

```bash
AGENTSTRATION_PLAYWRIGHT_NO_BUILD=true scripts/ci/run-mockserver-playwright.sh
```

Le script réserve le port par publication dynamique, vérifie la disponibilité et arrête le conteneur à la sortie. Le Worker et la Console sont lancés par les fixtures Playwright. Le résultat est vérifié sur l’écran Agent Runner et via le compteur de requêtes MockServer.

### Profil Aspire HTTPS

Le [profil `https-MockServer`](../reference/declarative-bootstrap.md#start-with-aspire-and-mockserver) démarre MockServer 9.4.1 avec une fixture de chat texte et le bootstrap Ollama de développement. `MockServer:Enabled` est désactivé par défaut dans AppHost. Lorsqu’il est activé, Aspire transmet une URL HTTP sur port dynamique aux trois extensions locales. Le tableau de bord utilise HTTPS et le profil isole ses données dans le slot `mockserver`. Foundry garde ses liaisons HTTPS par Model Provider et reste désactivé dans ce profil.

La qualification locale sous Linux a vérifié le tableau de bord en HTTPS avec le certificat de développement, la disponibilité de la Console, puis un Run de `ollama-assistant` dans Chromium. La Console a affiché `Réponse de démonstration MockServer.` et l’état `Succeeded`. `PUT /mockserver/verify` a confirmé exactement un `POST /api/chat` avec le prompt du Run. Les appels AEP aux trois extensions ont vérifié leurs catalogues, le chat texte en JSON et en streaming, ainsi que l’usage JSON de **12 / 7 / 19** tokens. Sur le port du conteneur, `/mockserver/mode` a confirmé `SIMULATE` avec `proxyUnmatchedRequests=false`. Un modèle inconnu a reçu HTTP 404. La fixture de lancement couvre ce démarrage de démonstration. La suite MSTest conserve les scénarios multi-tours et de résilience.

Le même Run a réussi depuis `https-BootstrapOllama` avec `MockServer__Enabled=true` et les trois URL d’inférence d’origine volontairement invalides. Les trois extensions ont démarré, et MockServer a de nouveau enregistré exactement un appel correspondant au prompt. L’activation simultanée de MockServer et de Foundry a échoué dès la configuration de l’AppHost.

## Architecture effective et herméticité

- **Run Agent et FlowRun** → API Kestrel et SQLite → Worker MAF dans un processus distinct via AWP → résolveur du Model Profile et gateway de l’autorité → extension Ollama réelle via AEP HTTP → OllamaSharp → MockServer.
- **Tests de protocole et de concurrence** → client AEP ou agent MAF → extension réelle Ollama ou LocalAI → MockServer. Pour Responses, le SDK OpenAI communique directement avec la simulation. Pour Foundry, l’extension conserve son transport et son authentification ApiKey. La résolution du grant utilise une réponse simulée avec la valeur publique du fixture. La chaîne TLS vérifie le certificat et le nom DNS avec l’autorité éphémère créée par le conteneur, ajoutée au seul client de test. L’essai sans cette autorité échoue pendant TLS.
- Un conteneur MSTest par lancement, image par tag et digest, port aléatoire sur boucle locale, `PUT /mockserver/status` et vérification de `SIMULATE`. Les réinitialisations séparent les tests. Les vagues concurrentes ajoutent leurs attentes sans reset ni nettoyage pendant les conversations.
- Les transports MSTest Ollama, LocalAI et SDK OpenAI n’acceptent que l’adresse exacte du fixture et n’utilisent ni redirections ni proxy. Le test vérifie ce contrôle et la réponse 404 pour une route d’inférence sans attente. Foundry impose HTTPS, un nom DNS autorisé et l’absence de redirection. Les attentes sont des réponses synthétiques, avec l’administration dynamique et la journalisation côté MockServer. Le réseau bridge Docker donne au test hôte un port publié. La tentative de réseau Docker interne ne publiait pas le port dans cet environnement. Les contrôles d’adresse et le mode SIMULATE constituent les barrières de cette campagne. Un runner nécessitant un cloisonnement egress au niveau réseau pourra exécuter les deux côtés sur un réseau interne.
- Le fixture de Worker utilise les identités de test locales et un coffre éphémère. Le journal d’échec et le relevé des requêtes n’utilisent que les scénarios synthétiques. Le relevé omet les en-têtes et le dossier de résultats est ignoré par le dépôt.

## Matrice de qualification

| Scénario | Statut | Preuve et portée |
| --- | --- | --- |
| POC-01 Ollama | Validé | `OllamaDiscoversNativeCapabilitiesAndRejectsUnexpectedInference`, `OllamaUsesNativeChatAndReportsUsageOnce` et les Runs managés. L’extension interroge `/`, `/api/tags`, `/api/show` et `/api/chat`. L’API crée le Model Provider et le Model Profile avec le modèle découvert. Inférence JSON, NDJSON, outils et usage sont exercés avec OllamaSharp. |
| POC-02 OpenAI et Foundry | Partiellement validé | LocalAI exerce JSON, schéma et SSE, appels d’outils et usage non-streamé. Foundry découvre et répond via HTTPS avec la clé fictive. Le SDK OpenAI 2.15.0 lit texte et usage sur `/v1/responses` à titre prospectif. |
| POC-02 Usage SSE OpenAI de fin de flux | Échec | `LocalAiUsesChatCompletionsJsonAndExposesAepUsageBoundary` vérifie `stream_options.include_usage`, le bloc d’usage 12/7/19 dans l’extension et son absence après AEP. L’assertion qualifie le comportement observé sur `main`. |
| POC-03 Outils multi-tours | Validé | Run managé réussi, deux appels de l’outil Flow publié, trois requêtes natives, preuve ordonnée du schéma, des arguments, des réponses et des identifiants rapprochés dans les événements. |
| POC-04 Streaming et compteurs | Validé pour Ollama | Flux progressif temporisé, appel d’outil streamé sur le chemin différé, compteurs par tour et événement terminal. Run immédiat 62/13/75, Run différé 42/9/51. Le FlowRun direct consolide 8/3/11 en direct et inclusif, avec une seule invocation. Voir la ligne POC-02 pour l’écart SSE OpenAI. |
| POC-05 Différé durable | Validé dans le périmètre direct | Attente du Tool, tentative suspendue, checkpoint protégé, arrêt du Worker avant résultat, reprise avec un autre Worker, CallId conservé, un seul Flow-outil et exactement deux requêtes d’inférence. |
| POC-05 Redémarrage de l’autorité et reprise des lots complexes | Non exécuté | Les tests existants de qualification prennent en charge ces variations sur certains chemins. La campagne MockServer a redémarré le Worker du Run direct. |
| POC-06 Concurrence et isolation | Validé aux couches MAF et HTTP | Vagues de 2, 10 et 100 agents MAF, nom d’agent partagé ou distinct, réponses par scénario, deux appels par agent, vitesses différentes sur le premier lot. Les 100 répétitions ajoutent 200 agents. Le cas par en-tête utilise des corps identiques et vérifie les transitions et les réponses distinctes par session. Les vagues MAF passent par LocalAI/AEP, en dehors de la file AWP. |
| POC-06 Isolation implicite par Run ID | Non supporté sur ce chemin | Le fixture différencie le message ou utilise un en-tête envoyé par le client de protocole. Les requêtes natives observées ne portent pas un Run ID utilisable pour ce matching. |
| POC-07 Résilience | Validé | 429 exposé par LocalAI et succès à l’appel suivant explicite, 500 exposé comme `provider_unavailable`, timeout Ollama en `provider_timeout`, JSON Ollama malformé en `request_failed`, préfixe SSE suivi d’une fin incomplète rejetée par validation AEP. Outil non déclaré réinjecté comme erreur MAF sans effet, argument hors schéma rejeté avant checkpoint et avant effet. |
| POC-08 Playwright | Validé sur Chromium desktop | `mockserver-managed-agent.spec.ts` initialise les ressources de campagne, déclenche le Run via l’Agent Runner, observe la réponse et `Succeeded`, et vérifie exactement un POST d’inférence. |
| Prérequis absent de `main` | Aucun pour le chemin différé direct | Le scénario utilise l’implémentation intégrée. Les variations et limites des ADR et branches historiques figurent dans l’analyse préalable. |

Les cas MSTest sont sous [le projet expérimental](https://github.com/gbaudrit/agentstration/tree/poc/mockserver-llm-testing/tests/Agentstration.ModelProviders.MockServer.Integration.Tests). Les deux exécutions complètes ont réussi **19/19** en **45,439 s** puis **46,121 s**, avec zéro cas ignoré. Le parcours Playwright a réussi deux fois avec Chromium système 154.0.8037.57. Trois smoke tests existants de gestion des modèles et du Worker ont également réussi, dont un en largeur mobile. Le CDN du navigateur Playwright épinglé a retourné HTTP 403 dans l’environnement Cloud. Les deux tests de comparaison `NativeTokenUsageReachesResolvedClientAndWorker` ont pris 674 et 90 ms dans le processus existant. `SequentialWorkerResumesOnlyThePinnedParticipantAndItsOriginalCall` a pris 605 ms. Ces cas ont des frontières différentes. La reprise via le réseau, des ressources publiées et le redémarrage du Worker a pris 9,125 s dans la campagne MockServer.

### Trace d’inférence vérifiée

| Run | Requête | Dernier message avant réponse | Usage du tour |
| --- | --- | --- | --- |
| Immédiat | `POST /api/chat` 1 | User `poc run input`. Outil exposé `poc-echo.v1.0.0`, propriété obligatoire `message` de type string. | 12 / 7 / 19 |
| Immédiat | `POST /api/chat` 2 | Résultat Flow-outil `first value`. L’identifiant du résultat correspond à l’identifiant demandé au tour 1. | 20 / 4 / 24 |
| Immédiat | `POST /api/chat` 3 | Résultat Flow-outil `second value`. L’identifiant correspond au tour 2. | 30 / 2 / 32 |
| Différé | `POST /api/chat` 1 et 2 en NDJSON | Après checkpoint et nouveau Worker, le résultat `first value` arrive avec le même CallId normalisé. | 12 / 7 / 19 puis 30 / 2 / 32 |
| FlowRun | `POST /api/chat` une fois | Entrée `poc flow usage input`. | 8 / 3 / 11 |

Le code vérifie les corps via `retrieve`, le nombre de requêtes via `verify`, les identifiants sur le fil et en événements Runtime, et les effets dans les FlowRuns enfants. Les journaux d’échec et les requêtes synthétiques sont joints aux résultats CI. L’infrastructure C# mutualisée représente 243 lignes entre `MockServerFixture.cs` et `ExtensionHosts.cs`. Le reste du projet C# porte les scénarios, leur préparation produit et leurs assertions.

## Mesures

| Mesure locale | Observation |
| --- | --- |
| Premier téléchargement de l’image | 57,993 s, téléchargement et extraction inclus. |
| Démarrage avec image présente | 2,922 s entre `docker run` et le premier statut 200, hors création du processus MSTest et de Ryuk. |
| Latence native chaude Ollama | 100 requêtes mesurées après 10 appels de chauffe, sans délai artificiel, connexion locale réutilisée. Médiane 0,88 ms, p95 2,19 ms. |
| Mémoire | 201,8 MiB en fin de ce lot selon `docker stats --no-stream`. Il s’agit d’un relevé ponctuel. |
| Concurrence MAF | Dernière campagne après enregistrement des attentes. 2 agents avec vitesses distinctes en 613 ms, 10 en 71 ms, 100 en 590 ms. |
| Déterminisme et isolation | Dernière campagne. 100 nouvelles vagues de deux agents en 3,37 s en incluant les enregistrements. Médiane de vague 25,2 ms et p95 43,6 ms après enregistrement. Chaque séquence comporte deux requêtes natives et un appel d’outil. |
| Flux Ollama progressif | Dernière campagne. Premier texte à 312 ms, dernier à 624 ms, 7 fragments. Délai configuré 250 ms, débit configuré 20 tokens/s. |

Les mesures proviennent d’un poste Cloud Linux et d’un seul serveur. La comparaison de temps entre les vagues est affectée par la chauffe et le délai volontaire du premier lot. Les attentes natives réduisent les fixtures de protocole à quelques champs, mais les assertions de l’API, de la publication d’outils et de l’AWP dominent le volume de support du POC.

## Analyse d’adoption

Adopter progressivement MockServer pour des verticales d’intégration qui nécessitent les vrais octets de protocoles et des scénarios multi-tours. Le réserver d’abord à une voie opt-in. Les suites rapides, les tests de contrat AEP/AWP et les évaluations des modèles réels gardent leurs propres mécanismes de validation.

| Cas existant | Apport de MockServer | Coût comparé |
| --- | --- | --- |
| `OllamaReasoningPropagationTests` | Ajoute TCP, le vrai encodage NDJSON, le délai observable et la vérification des requêtes. Le double de transport existant reste adapté aux nombreuses variantes de paramètres. | Un serveur et un profil séparé. Les attentes natives sont compactes. |
| `DeferredKnowledgeResumesAfterAuthorityRestart` et le Flow-outil publié | Remplace le client scripté derrière l’extension et ajoute la preuve du résultat réinjecté dans la requête Ollama. Les tests existants couvrent aussi les redémarrages de l’autorité, les approbations et les échecs transactionnels. | Le bootstrap, SQLite et la gestion du Worker restent une part importante du coût. |
| `FlowRunTokenUsageTests` | Suit l’usage émis sur le fil jusqu’au FlowRun. Les fragments synthétiques persistés restent utiles pour les combinaisons de couverture et d’idempotence. | Un cas bout en bout avec deux preuves, protocole et projection, au lieu de transporter toutes les variantes de projection. |
| Fixture `startFakeOllama` de Playwright | Réutilise les vrais hôtes, apporte l’échec sur requête inattendue et une preuve côté serveur. | Un conteneur supplémentaire et une attente sur une route précise. Le faux serveur local reste plus léger pour les campagnes d’administration. |

L’extension LocalAI lit bien l’usage SSE standard après le `finish_reason`. Le serveur AEP et son client traitent le premier `FinishReason` comme terminal. Le test constate la présence des compteurs dans l’extension et leur perte au client AEP. Une attente HTTP qui déplacerait artificiellement ces compteurs masquerait cet écart. L’usage Ollama est porté par la ligne finale et peut suivre le chemin AEP actuel. Le nom de modèle est observable dans le journal d’appels, indépendamment de `RuntimeRunStatus.ResolvedModel`.

Le codec Ollama ne porte pas l’identifiant OpenAI de l’attente dans des champs Ollama natifs. Le test suit l’identifiant attribué par le client et normalisé dans les événements de modèle. Pour des conversations réellement identiques, l’en-tête d’isolation MockServer doit être à la fois produit et propagé par le chemin choisi. Le POC teste séparément cet en-tête et la discrimination par contenu dans MAF.

## CI, Preview et trajectoire proposée

Sur GitHub Actions, le job dédié a réussi en 3 min 10 s, dont 39,127 s pour les 19 tests. Le runner a reproduit la consolidation 8/3/11 du FlowRun. La vague de 100 agents a pris 451 ms et les 100 vagues de deux agents ont pris 1,73 s avec enregistrement des attentes. Le job a publié le TRX et le journal de test. [Exécution GitHub Actions](https://github.com/gbaudrit/agentstration/actions/runs/52631541733)

Le [workflow dédié](https://github.com/gbaudrit/agentstration/blob/poc/mockserver-llm-testing/.github/workflows/mockserver-llm-poc.yml) s’exécute sur la branche expérimentale et prévoit un déclenchement manuel. Il collecte TRX, sortie de test et diagnostics synthétiques. Le job ne rejoint aucun inventaire requis. Une utilisation future en Preview ou en démonstration devrait provisionner le serveur et ses attentes dans une topologie privée, avec une remise à zéro liée au cycle de vie de l’environnement. Une machine de développement ou un agent de codage a besoin d’un Docker accessible et de l’image épinglée.

Propositions de Feature Requests, sans création d’issues :

1. Qualifier une voie d’intégration opt-in sur les runners hébergés avec temps, mémoire et vérification des traces sur plusieurs révisions.
2. Préserver l’usage OpenAI standard de fin de SSE dans LocalAI/AEP, avec une seule émission terminale et des invariants de comptabilisation.
3. Définir une identité de session d’inférence portable si un scénario demande des conversations identiques sur un endpoint partagé. Qualifier sa propagation et ses règles de réutilisation avant de l’ajouter aux contrats.
4. Étendre la qualification Playwright et Preview par une topologie déclarative avec cycle de vie propre. Choisir un scénario de démonstration borné et un premier service externe non LLM avec pagination, erreur transitoire et vérification d’appel.
5. Étendre la qualification durable aux redémarrages de l’autorité, aux approbations et aux lots multi-outils. Réutiliser #1558 et les scénarios de [qualification existants](deferred-tool-qualification.md) comme référence.
6. Permettre de sélectionner, pour un Run, une connexion de test préconfigurée pour une acquisition OpenAPI. Voir la proposition ci-dessous.

### Sélection d’une connexion de test par Run

Aujourd’hui, un dataset épingle la révision exacte de son opération. Le Connected Service fournit le `baseUrl` via un Parameter ainsi que l’éventuel Secret associé. Lors de l’acquisition, l’extension OpenAPI relit le contrat découvert, vérifie son empreinte et exige que le contrat et le serveur de l’opération appartiennent à l’origine du Connected Service. Surcharger uniquement `baseUrl` sur une opération découverte en production ferait échouer ce contrôle. Un changement du Parameter partagé ne fournit pas d’isolation entre Runs. Le MockServer actuel d’Aspire écoute en boucle locale, une destination refusée par la politique OpenAPI. [Référence OpenAPI](../reference/openapi-extension.md#connected-service-operation-discovery) · [ADR-0201](../decisions/0201-openapi-discovery-uses-protected-connected-service-execution.md) · [ADR-0204](../decisions/0204-data-sources-compose-operation-acquisitions-with-logical-datasets.md)

Un Run de test pourrait sélectionner une connexion préparée sous un nom comme `mockserver`. À l’admission, l’autorité vérifierait que le contexte autorise cette sélection, puis résoudrait et épinglerait le Connected Service de test, son opération découverte et activée et, si l’acquisition persiste ses résultats, son dataset et son stockage de test. L’opération de test devrait être compatible avec les entrées et sorties attendues par la DataSource. L’acquisition déclenchée par le Run reprendrait ces références sur chaque tentative et après une reprise. La connexion de test fournirait ses propres identifiants fictifs. L’extension appliquerait ses contrôles habituels à l’origine de test.

Un premier essai peut utiliser la configuration existante dans un environnement isolé. Il faut y provisionner un Connected Service dédié, servir le contrat et l’opération sur une origine autorisée par la politique OpenAPI, puis découvrir et activer l’opération avant de l’associer à une DataSource de test. Cette variante fixe la destination à la préparation des ressources. La sélection à l’admission du Run est l’évolution à qualifier.

La qualification devra lancer deux Runs simultanés du même agent avec deux connexions de test. Elle vérifiera l’origine atteinte, l’opération et les arguments reçus, ainsi que l’isolation des résultats et leur cohérence après reprise. Une sélection inconnue, non autorisée ou incompatible devra échouer avant tout appel HTTP.
