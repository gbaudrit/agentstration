# Appels d’outils différés et reprise durable avec Microsoft Agent Framework

**Rapport du POC Agentstration · 11 décembre 2026**

## Conclusion

**La reprise durable d’un agent unique est démontrée.** Le premier processus a persisté un appel différé, puis a quitté ou a été tué. Un exécuteur séparé a écrit le résultat. Un nouveau processus a recréé l’agent, restauré sa session MAF et transmis le résultat avec le `CallId` d’origine. Le modèle a poursuivi son raisonnement à partir du résultat reçu et du contexte restauré.

Avec `qwen3.5:4b` sur Ollama, quatre parcours ont réussi en `RunAsync` et en `RunStreamingAsync`. Ils couvrent l’appel immédiat suivi d’un appel différé, le lot mixte, le lot mixte avec arrêt forcé après le checkpoint, et deux appels différés du même outil dont les résultats arrivent dans l’ordre inverse. Les 14 cas MSTest sont passés.

La limite déterminante se trouve au niveau du **lot de la réponse du modèle**. Quand un lot comporte une déclaration non exécutable, la boucle s’arrête avant l’exécution des outils immédiats de ce lot. Les outils immédiats des inférences antérieures ont déjà été exécutés et leurs résultats sont dans l’historique. [Code épinglé de FunctionInvokingChatClient](https://github.com/dotnet/extensions/blob/b10f9c0a081b5dbb7755b8f5592e1d3c3f550a3a/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)

La suite recommandée est une expérimentation AWP limitée à un **Run d’agent direct et un outil différé à effet idempotent**. Le serveur devra persister le checkpoint et la demande de travail avant de libérer l’affectation, puis admettre la reprise sur un worker compatible. La capacité du worker, les leases et l’idempotence des effets distants restent à valider dans cette intégration.

## Protocole expérimental

Le projet isolé combine le vrai `ChatClientAgent`, la vraie boucle Microsoft.Extensions.AI et un exécuteur indépendant qui produit des résultats synthétiques. Les tests MSTest pilotent un faux `IChatClient` pour contrôler les réponses, les arguments et les identifiants. Le client Ollama a repris le même protocole avec un modèle réel. [Code de l’agent](DeferredAgent.cs) · [Exécuteur](SimulatedTool.cs) · [Tests MSTest](tests/DeferredAgentTests.cs)

```mermaid
sequenceDiagram
    participant O as Ollama
    participant A as Processus agent initial
    participant C as Checkpoint JSON
    participant E as Processus exécuteur
    participant R as Nouveau processus agent
    A->>O: Inférence avec les outils déclarés
    O-->>A: Message assistant avec un lot d’appels
    A->>C: Sérialiser la session et enregistrer le lot
    Note over A,C: Publication du checkpoint puis arrêt du premier processus
    E->>C: Charger les appels et enregistrer leurs résultats
    R->>C: Charger le lot complet et restaurer la session
    R->>O: Inférence avec les résultats liés aux CallId d’origine
    O-->>R: Réponse finale ou nouveau lot
```

Le signal de publication suit le flush et le remplacement du fichier. Le script d’arrêt forcé attend ce signal, tue le processus qu’il a lancé et attend sa fin avant de lancer l’exécuteur. Cette vérification établit que le processus agent initial peut disparaître pendant l’attente. Les connexions internes d’OllamaSharp n’ont pas fait l’objet d’une capture réseau. [Écriture du checkpoint](Checkpoint.cs) · [Scénario interprocessus](Run-Demo.ps1) · [Test d’arrêt forcé](tests/ProcessTests.cs)

## Versions et API vérifiées

Branche expérimentale `poc/maf-deferred-tool-calling` créée depuis `origin/main` à `b3b980cd`. Les versions proviennent du catalogue central de cette révision.

| Composant | Version | Rôle |
|---|---|---|
| Microsoft.Agents.AI et Microsoft.Agents.AI.Abstractions | 1.16.0 | `ChatClientAgent`, `AgentSession`, `InMemoryChatHistoryProvider`, `SerializeSessionAsync`, `DeserializeSessionAsync` |
| Microsoft.Extensions.AI et Microsoft.Extensions.AI.Abstractions | 10.9.0 | `AIFunction`, `AIFunctionFactory.CreateDeclaration`, `FunctionInvokingChatClient`, `FunctionCallContent`, `FunctionResultContent`, `ApprovalRequiredAIFunction` |
| Microsoft.Agents.AI.Workflows | 1.16.0 | Référence du runtime existant, utilisée pour l’analyse de `CheckpointManager` et de la reprise des workflows |
| OllamaSharp et serveur Ollama | 5.4.30 et 0.40.21 | Client `IChatClient` local et serveur de l’essai optionnel |
| MSTest et SDK .NET | 4.3.3 et 10.0.405 | Faux modèle déterministe et tests processus |

| API | Comportement établi |
|---|---|
| `AIFunction` et `AIFunctionFactory.CreateDeclaration` | `AIFunction` associe description, schéma et implémentation invocable. La fabrique de déclaration fournit le nom, la description et le schéma sans implémentation. |
| `FunctionInvokingChatClient` | En 10.9.0, la présence d’une déclaration dans le lot fait sortir la boucle avant son traitement. Les fonctions invoquées lors des réponses précédentes conservent leurs résultats. Le POC vérifie ce comportement pour les deux modes MAF. |
| `FunctionCallContent` et `FunctionResultContent` | Le message assistant porte les identifiants, noms et arguments. Les messages outil ajoutent les valeurs ou erreurs, associées par le `CallId`. |
| `ChatClientAgent` et `AgentSession` | Le fournisseur d’historique local conserve les messages. Les API publiques `SerializeSessionAsync` et `DeserializeSessionAsync` permettent de les restaurer dans un agent recréé. En streaming, le POC consomme la réponse complète avant de publier le checkpoint. |
| `ApprovalRequiredAIFunction` | Le cycle natif demande une décision explicite avant d’invoquer l’outil. L’essai vérifie qu’un appel différé peut suivre cette approbation au sein de la même conversation restaurée. |
| `CheckpointManager` et `ResumeStreamingAsync` | Ces API concernent l’état d’un workflow MAF. Leur usage actuel dans Agentstration a été inspecté pour la projection multi-agent. |

[Microsoft.Extensions.AI 10.9.0](https://github.com/dotnet/extensions/blob/b10f9c0a081b5dbb7755b8f5592e1d3c3f550a3a/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs) · [ChatClientAgent 1.16.0](https://github.com/microsoft/agent-framework/blob/dotnet-1.16.0/dotnet/src/Microsoft.Agents.AI/ChatClient/ChatClientAgent.cs) · [Reprise de workflow dans Agentstration](../../src/Agentstration.Runtime.MicrosoftAgentFramework/AgentFrameworkFlowOrchestrationEngine.Execution.cs)

## Contenu du checkpoint

| État | Où il est conservé | Utilisation à la reprise |
|---|---|---|
| Messages utilisateur, assistant et outil, avec noms, arguments et `CallId` | Session MAF, via `InMemoryChatHistoryProvider` | Le nouvel agent récupère l’historique complet de l’expérience. |
| Format de checkpoint, modèle, mode streaming et scénario | Enveloppe JSON du POC | Le processus initialise le bon client et le bon format. |
| Appels du lot en attente, dans l’ordre du modèle, avec chacun son résultat éventuel | Enveloppe JSON du POC | Le runtime vérifie les identifiants restaurés, attend le lot complet et construit les messages outil. |
| Compteur d’invocations immédiates et réponse finale | Enveloppe JSON du POC | Le script vérifie l’absence de rejeu et reconnaît une exécution terminée. |
| Instructions de reconstruction, déclarations d’outils et adresse d’Ollama | Code du POC | La recréation de l’agent complète la restauration de session. Une intégration épinglerait des révisions et des références immuables. |

La sérialisation MAF couvre la conversation locale. L’enveloppe du POC porte le suivi durable de l’exécuteur et les paramètres de reprise. [Structure du checkpoint](Checkpoint.cs) · [Assemblage des résultats](DeferredAgent.cs)

Pour un modèle à historique distant, il faudra vérifier la conservation de l’identifiant de conversation, la vie de la conversation et les métadonnées nécessaires au replay chez ce fournisseur. L’essai local valide la corrélation telle qu’elle est exposée par le client .NET. La forme de la corrélation sur le fil dépend du fournisseur. [Session MAF](https://github.com/microsoft/agent-framework/blob/dotnet-1.16.0/dotnet/src/Microsoft.Agents.AI/ChatClient/ChatClientAgent.cs) · [Format des résultats Ollama](https://docs.ollama.com/capabilities/tool-calling)

Les écritures utilisent un fichier temporaire, un flush et un remplacement dans le même répertoire. Un verrou fichier sérialise les commandes du POC. Les résultats acquis du lot sont enregistrés séparément de la session jusqu’à ce que le lot soit prêt. Cette stratégie a résisté à l’arrêt forcé du processus après l’enregistrement. La perte de courant et le comportement de systèmes de fichiers distants restent hors de la validation.

## Scénarios

| Scénario | Résultat observé |
|---|---|
| S01 · Immédiat | La boucle native exécute `get_context` et fait une seconde inférence avec le résultat. |
| S02 · Différé unique | L’agent s’arrête sur la déclaration. Une nouvelle session restaure l’appel et l’inférence reçoit le résultat lié au même ID. |
| S03 · Immédiat puis différé | Le résultat immédiat est présent dans la session restaurée. L’invocation immédiate reste à une exécution. |
| S04 · Lot mixte | La réponse revient avant toute exécution native du lot. Le POC appelle localement l’outil immédiat pur, retient son résultat, puis soumet les résultats du lot dans l’ordre des appels. Validé en MSTest et avec `qwen3.5:4b` sur Ollama, avec et sans streaming. |
| S05 · Plusieurs appels différés | Deux résultats arrivent indépendamment et dans l’ordre inverse des demandes. Le POC refuse une reprise partielle avant toute inférence et restitue le lot dans l’ordre d’origine. Validé en MSTest et avec `qwen3.5:4b` sur Ollama, avec et sans streaming. La reprise partielle native reste à qualifier. |
| S06 · Suspensions successives | Un lot de deux appels est suivi d’un troisième appel après reprise. Une seconde restauration conserve les deux échanges. |
| S07 · Erreur | L’exécuteur produit un résultat `error` pour un argument invalide. Le modèle scripté reçoit l’échec lié à l’ID original et prend une autre voie. |
| S08 · Annulation et délai | Le test annule une exécution en cours et provoque séparément une expiration. Le runtime restitue `cancelled` ou `timed_out` dans le résultat et reprend l’agent. |
| S09 · Idempotence | Un `execute` dupliqué avant reprise ne lance aucun outil et n’écrit pas de nouvel état. Un résultat contradictoire échoue. Un `resume` après la fin ne relance aucune inférence. |
| S10 · Arrêt brutal | Le test MSTest tue `start` après le checkpoint et reprend avec `CallId=deferred-1`. Une tentative avant résultat échoue avant l’inférence. L’essai réel avec `qwen3.5:4b` confirme la reprise après arrêt brutal d’un lot mixte, avec et sans streaming. |
| S11 · Streaming | Reprise déterministe validée pour les deux méthodes MAF, ainsi que l’essai local avec `qwen3.5:4b`. |
| S12 · Approbation | Le test MAF natif sérialise la demande et la session, restaure, transmet la décision explicite et exécute l’outil approuvé une fois. Le même agent restauré s’arrête ensuite sur la déclaration différée et reprend avec son résultat. La coexistence dans un même lot reste à qualifier. |

Les 14 cas MSTest couvrent sept méthodes de test. Le décompte inclut les variantes streaming, les trois issues de l’exécuteur et le test qui lance des processus indépendants. S06 à S08 et S12 ont été validés avec un modèle scripté. [Tests mono-agent](tests/DeferredAgentTests.cs) · [Test interprocessus](tests/ProcessTests.cs)

## Traces d’Ollama

Essai `qwen3.5:4b` en streaming, tiré de la trace locale avec conservation du `CallId` et trois PID distincts.

```text
start pid=41452
model.out call get_context/804fb8a6
model.in call get_context/804fb8a6, result 804fb8a6
model.out call execute_long_running_task/36b01e3c
checkpoint waiting immediate=1 execute_long_running_task/36b01e3c=pending
execute pid=37148
tool.outcome 36b01e3c succeeded
resume pid=39492
model.in call get_context/804fb8a6, result 804fb8a6, call execute_long_running_task/36b01e3c, result 36b01e3c
checkpoint complete immediate=1
final CTX-42 COMPLETED-job-42
```

L’essai `RunAsync` avec le même modèle a conservé le `CallId` `3a77fda1` et a renvoyé `CTX-42 COMPLETED-job-42`. Lors de l’essai `llama3.2:3b`, le modèle a exécuté le premier appel puis a prétendu avoir accompli le travail sans émettre d’appel différé. Cette sortie échoue aux assertions de `Run-Demo.ps1`.

### Lot mixte réel

Avec `qwen3.5:4b`, le scénario `-MixedBatch` a produit les deux appels dans la première réponse en `RunAsync` (IDs `a2bdbbf4` et `8345aa94`) et en `RunStreamingAsync` (IDs `77a96ce2` et `478abcdb`). Dans les deux cas, le checkpoint initial contient déjà le résultat immédiat et le résultat différé est encore en attente. L’exécuteur séparé fournit le second résultat et la nouvelle inférence reçoit les deux résultats dans l’ordre des appels. Le compteur immédiat reste à un. Une reprise supplémentaire ne déclenche aucune inférence et laisse le checkpoint identique.

```text
start pid=14552
model.out call get_context/a2bdbbf4, call execute_long_running_task/8345aa94
checkpoint waiting immediate=1 get_context/a2bdbbf4=ready, execute_long_running_task/8345aa94=pending
execute pid=37332
tool.outcome 8345aa94 succeeded
resume pid=47384
model.in call get_context/a2bdbbf4, call execute_long_running_task/8345aa94, result a2bdbbf4, result 8345aa94
checkpoint complete immediate=1
final CTX-42 COMPLETED-job-42
```

Le même lot a été testé avec `-KillAfterCheckpoint`. Le script tue le premier processus dès le signal de publication du checkpoint, confirme son arrêt, puis lance l’exécuteur et la reprise.

| Surface MAF | PID tué | PID de l’exécuteur | PID de reprise | `CallId` immédiat conservé | `CallId` différé conservé |
|---|---:|---:|---:|---|---|
| `RunAsync` | 25088 | 29304 | 41944 | `6ca77df7` | `ab040584` |
| `RunStreamingAsync` | 19328 | 45264 | 41144 | `d7a711de` | `71ac0210` |

Dans chaque essai, la reprise transmet les deux résultats avec ces mêmes identifiants, répond `CTX-42 COMPLETED-job-42` et garde le compteur immédiat à un. Une reprise répétée ne fait aucun appel au modèle et conserve le même hash de checkpoint.

### Deux appels différés avec livraison inversée

`qwen3.5:4b` a émis dans sa première réponse deux appels à `execute_long_running_task`, pour `job-42` et `job-43`. Le script `-DeferredPair` a enregistré `COMPLETED-job-43` en premier, puis a tenté une reprise. La tentative a renvoyé le code 1 avant toute inférence et le hash du checkpoint est resté identique. Après enregistrement de `COMPLETED-job-42`, une nouvelle reprise a transmis les résultats dans l’ordre de la demande, chacun avec son `CallId` d’origine.

| Surface MAF | `job-42` | `job-43` | Ordre de livraison | Ordre transmis au modèle |
|---|---|---|---|---|
| `RunAsync` | `1538a110` | `45d98226` | `45d98226`, `1538a110` | `1538a110`, `45d98226` |
| `RunStreamingAsync` | `665d4b13` | `31210bfb` | `31210bfb`, `665d4b13` | `665d4b13`, `31210bfb` |

Les deux inférences finales ont rendu `COMPLETED-job-42 COMPLETED-job-43`. Le blocage de la reprise partielle est une règle appliquée par le POC avant d’appeler le fournisseur.

L’historique sérialisé des deux essais contient exactement un message assistant avec les deux `FunctionCallContent`, suivi d’un résultat distinct pour chacun des deux IDs. Les valeurs sont conservées sous les bons identifiants après la reprise, alors même que les deux appels portent le même nom d’outil.

## Garanties et limites

| Point de reprise ou de panne | Observation ou responsabilité |
|---|---|
| Arrêt avant publication du checkpoint | La demande peut être perdue. L’essai d’arrêt forcé couvre le point où le checkpoint est déjà publié. |
| Arrêt après publication et avant lancement de l’outil | La reprise fonctionne après exécution séparée. Le processus agent d’origine et sa mémoire peuvent disparaître. |
| Effet externe réussi et résultat encore non enregistré | Une réexécution pourrait répéter l’effet. Un fournisseur avec clé d’idempotence ou une procédure de réconciliation est nécessaire pour couvrir cette fenêtre. |
| Enregistrement d’un résultat sur un lot incomplet | La reprise échoue avant l’inférence et le hash du checkpoint est identique. Un nouvel essai peut reprendre après enregistrement du dernier résultat. |
| Dupliquer une exécution ou proposer un autre résultat déjà acquis | S09 préserve l’issue enregistrée lors d’un `execute` répété et rejette un résultat contradictoire pendant que le lot reste ouvert. |
| Arrêt après une inférence de reprise et avant commit | Une nouvelle tentative pourrait refaire cette inférence. Les tests de non-rejeu portent sur les résultats déjà acquis et les reprises après commit final. |
| Relancer une exécution achevée | Le test et le script du lot mixte retrouvent l’état final et n’effectuent aucune inférence supplémentaire. |

Le périmètre couvre un fichier local avec verrou, des outils synthétiques et un agent à historique local. Les garanties en présence de plusieurs workers concurrents, d’un effet externe incertain ou d’un changement de version de checkpoint doivent être établies au niveau d’Agentstration. La validation Ollama qualifie les modes MAF et les `CallId` présents dans le client .NET. Elle ne mesure ni les délais de libération des workers AWP ni la fiabilité statistique des modèles testés.

## Alternatives

| Approche | Faisabilité et coût |
|---|---|
| Déclaration non exécutable | Vérifiée avec des API publiques. Préserve la sélection par le modèle, la boucle immédiate et la session MAF. L’adaptateur doit traiter les autres appels du lot et prendre en charge les lots ouverts. Les tests d’intégration doivent couvrir la condition de sortie de boucle lors des mises à jour de Microsoft.Extensions.AI. |
| Pipeline `IChatClient` personnalisé | Un décorateur public peut observer ou transformer les réponses et délimiter le lot. Il pourrait gérer les invocations immédiates et différées de manière cohérente. Toute transformation de l’historique ou des flux augmente la surface à tester, notamment les fragments, les résultats et les approbations. Le décorateur de trace du POC observe les échanges. |
| Interception dans MAF | Les points publics d’interception d’invocation sont utiles pour la gouvernance des fonctions exécutées. Ils ne sont pas appelés pour une déclaration qui fait quitter la boucle avant l’invocation. Une interception de niveau agent peut traiter le lot en sortie. Cette variante n’a pas été implémentée. |
| Checkpoint de workflow et port d’entrée externe | Le runtime existant utilise déjà ce modèle pour une entrée externe. Un port représentant un résultat d’outil pourrait servir de frontière pour une orchestration. Il faut donner au workflow un état reconstructible pour les appels, les participants et leurs obligations, et vérifier la reprise de bout en bout. |
| `ApprovalRequiredAIFunction` | L’expérience séquentielle conserve le cycle explicite demande/décision et laisse l’outil approuvé s’exécuter via MAF. Une approbation autorise un effet futur. Le flux différé a besoin de restituer un effet déjà exécuté en dehors de la boucle, ce qui requiert un résultat dédié. |
| Boucle de function calling Agentstration | Offre le contrôle complet des lots, des reprises et des limites, au prix d’une réimplémentation du traitement des appels, des erreurs, du streaming, des approbations et des conventions des clients. À envisager si le moteur natif empêche une sémantique de traitement des lots conforme aux besoins d’Agentstration. |

## Reprise des workflows multi-agents

Le runtime MAF en place utilise `CheckpointManager.CreateJson`, `RunStreamingAsync`, `ResumeStreamingAsync` et `RequestInfoEvent` pour la reprise après une entrée externe. La reprise d’un workflow exige l’état de ses exécuteurs, messages et entrées externes en plus de la conversation de chaque agent. L’unité AWP actuelle est le Run racine. Le POC a étudié cette architecture et exécuté les scénarios mono-agent. [Exécution MAF existante](../../src/Agentstration.Runtime.MicrosoftAgentFramework/AgentFrameworkFlowOrchestrationEngine.Execution.cs) · [ADR-0054](../../docs/decisions/0054-durable-interactive-flow-execution.md) · [ADR-0168](../../docs/decisions/0168-runtime-execution-is-placed-on-independent-awp-workers.md)

La première expérience multi-agent devrait suspendre tout le workflow à une frontière de checkpoint. Un cas séquentiel peut vérifier la restauration des participants et la coexistence d’une entrée humaine avec une demande d’outil. Un cas parallèle doit conserver les branches déjà terminées, les messages en attente et tous les appels non résolus. La libération indépendante d’un participant implique une décision distincte sur l’unité de placement AWP.

## Projection dans Agentstration et AWP

- **Déclaration et exécution.** `AgentFrameworkRuntime` construit aujourd’hui un `AgentstrationToolFunction` par outil, y compris derrière le wrapper d’approbation. Introduire expérimentalement une politique publiée `Immediate` ou `Deferred`, avec `Immediate` par défaut. L’adaptateur MAF expose une déclaration équivalente pour le second mode. La politique appartient à Agentstration. La description et le schéma restent utilisables par le modèle sans protocole d’attente particulier. [AgentFrameworkRuntime](../../src/Agentstration.Runtime.MicrosoftAgentFramework/AgentFrameworkRuntime.cs)
- **Gouvernance.** `AwpToolExecutionPipeline` appelle actuellement le serveur sous le lease actif et la portée du Turn. L’exécuteur différé aurait besoin d’une autorisation bornée liée à une demande durable et à une version d’outil. Il doit utiliser les règles de `ToolExecutionPipeline` relatives à l’admission, aux hooks et aux événements, ainsi que la portée d’invocation exacte. Pour un futur lot mixte, les appels immédiats du lot passent aussi par ce pipeline. L’enregistrement durable du lot doit précéder les effets externes issus de ce lot. [Adaptateurs AWP](../../src/Agentstration.Runtime.Worker.MicrosoftAgentFramework/AwpModelAndToolAdapters.cs) · [ToolExecutionPipeline](../../src/Agentstration.Runtime.Core/ToolExecutionPipeline.cs) · [ADR-0055](../../docs/decisions/0055-agentstration-owns-tool-execution-boundary.md)
- **Cycle de vie.** `AwpAssignmentExecutor` et `AwpAssignmentRunner` savent déjà terminer une tentative et libérer le worker pour une entrée externe. Pour l’appel différé, le serveur ferait passer le Run de `Running` à `WaitingForTool` par une transition atomique qui lie l’enregistrement du checkpoint, le lot et la libération de l’affectation. Après acquisition des résultats, il rend le Run `ReadyToResume` et le propose à un worker compatible avec une autre tentative et une nouvelle génération de fencing. L’expiration d’un lease avant validation de la suspension garde la sémantique actuelle de perte de worker. [AwpAssignmentExecutor](../../src/Agentstration.Runtime.Worker.MicrosoftAgentFramework/AwpAssignmentExecutor.cs) · [AwpAssignmentRunner](../../src/Agentstration.Runtime.Worker.MicrosoftAgentFramework/AwpAssignmentRunner.cs) · [Contrats AWP](../../awp/src/Agentstration.Awp.Abstractions/AwpExecution.cs)
- **Corrélation et idempotence.** Conserver ensemble la portée exacte, le Run, le Turn et le lot d’origine, le `CallId` fournisseur et une clé d’effet logique attribuée par le serveur. Conserver séparément les tentatives physiques et la génération de fencing pour chaque propriétaire. L’acquisition du travail et la validation de son résultat doivent être conditionnelles à la version et à la portée. Une soumission dupliquée doit retourner l’issue acquise. Une opération à effet externe requiert une clé d’idempotence côté fournisseur ou une stratégie de réconciliation pour la fenêtre entre l’effet et la validation serveur.
- **Admission et terminaison.** Borner le lot, les exécutions différées, la taille et la rétention du checkpoint. Conserver les annulations et délais comme décisions serveur. Les déployer en cascade vers l’exécuteur et les runs enfants. Distinguer une annulation terminale du Run, qui invalide toute reprise, d’une annulation d’outil, qui peut fournir une information au modèle.
- **Confidentialité et compatibilité.** Le serveur garde la session opaque, borne son accès au scope autorisé et protège le contenu persisté, y compris les arguments et résultats. Le worker restaure un checkpoint compatible avec les versions de MAF, du runtime, du matériau AWP et des références immuables d’agent, d’outil et de modèle. Les traces ordinaires se limitent aux coordonnées techniques.

### Transition proposée

| Transition | Invariant côté serveur |
|---|---|
| `Running → WaitingForTool` | Sous le lease actif, une écriture atomique publie le checkpoint et la demande d’outil et clôt la tentative d’affectation. Un worker perdant le lease avant cette écriture suit le chemin actuel de perte de worker. |
| `WaitingForTool → ReadyToResume` | Les résultats sont enregistrés avec leur clé d’effet logique et leur `CallId`. La transition est possible une seule fois après acquisition du lot complet. La demande d’outil possède sa propre autorisation bornée et un mécanisme d’acquisition contrôlé par le serveur. |
| `ReadyToResume → Running` | Le serveur accorde une nouvelle tentative d’affectation avec un fencing renouvelé. Le worker restaure un checkpoint compatible et conserve le Run et la corrélation des appels d’origine. |
| `WaitingForTool → Cancelled` ou `TimedOut` | Une fin terminale du Run empêche sa réadmission. Une annulation ou expiration limitée à l’outil peut devenir un résultat remis au modèle si le Run est encore autorisé. |

### Critères pour le prochain incrément

1. Une suspension confirmée libère réellement la capacité du worker. Un autre worker compatible reprend le même Run et la première affectation ne peut plus le muter.
2. Un arrêt après publication de la suspension conserve le travail en attente. Un arrêt avant publication suit la politique applicable à l’affectation perdue.
3. La duplication d’un résultat ou d’une notification d’admission n’ouvre qu’une reprise. Un résultat contradictoire échoue et préserve l’issue déjà écrite.
4. L’annulation concurrente et l’expiration ont une issue déterministe. Une identité d’un autre workspace et un worker incompatible échouent aux contrôles avant toute mutation ou restauration.
5. Un effet externe réussi avant perte de son résultat reste récupérable avec une clé d’idempotence testée ou un mécanisme de réconciliation du fournisseur.

Après cette validation, qualifier l’exécution gouvernée d’un lot mixte, puis les checkpoints de workflow. Les correspondances entre les coordonnées du Turn suspendu et celles du Turn de reprise restent à fixer pour le contrat AWP.

## Validation du dépôt

Le POC et ses tests ont été recompilés en Release avec les analyseurs actifs, sans avertissement. L’exécutable de test MSTest a donné **14 réussites, 0 échec, 0 test ignoré**. Les essais Ollama sont optionnels et indépendants de cette suite.

La restauration de la solution complète a échoué sur des alertes NuGet `NU1902` et `NU1903` de dépendances déjà présentes sur la branche de base, dont ASP.NET Core Identity 10.0.4. Le build complet et les deux suites fonctionnelles du dépôt restent non validés. [Avis ASP.NET Core Identity](https://github.com/advisories/GHSA-47j5-f64q-w7xc)

## Reproduction

À la racine du dépôt, ces commandes exécutent la suite locale et les quatre variantes Ollama en streaming. Retirer `-Streaming` pour utiliser `RunAsync`.

```powershell
dotnet test --project samples/maf-deferred-tool-calling/tests/Agentstration.DeferredToolCalling.Poc.Tests.csproj --configuration Release
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -Streaming
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -Streaming -MixedBatch
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -Streaming -MixedBatch -KillAfterCheckpoint
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -Streaming -DeferredPair
```

Le script affiche le chemin du checkpoint de chaque essai sous `artifacts/`. Les fichiers restent locaux et contiennent les messages de session en clair. Les traces présentées ici se limitent aux coordonnées techniques et aux sorties synthétiques. [Prérequis et commandes individuelles](README.md)
