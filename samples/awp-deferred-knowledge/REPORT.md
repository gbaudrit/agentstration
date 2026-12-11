# Rapport technique — Deferred Tool Calling pour Knowledge via AWP

## Périmètre

Branche `poc/awp-deferred-knowledge-tool`, basée sur `db4546b0`. La tranche expérimentale concerne un Run d’agent direct, un appel à un `query_documents` publié, et une lecture sur un Snapshot exact. La reprise utilise Microsoft Agent Framework 1.16.0 et Microsoft.Extensions.AI 10.9.0, les mêmes versions que le POC V1. L’activation se fait sur l’autorité et dans la demande de Run. [Rapport V1](../maf-deferred-tool-calling/REPORT.md) · [Instructions V2](README.md)

Le bootstrap Nantes Alertes conserve du contenu sans collection de documents structurés. La démonstration réutilise la fixture structurée du dépôt. Elle publie un Snapshot contenant l’enregistrement synthétique `value=42` et expose le vrai Tool via le service de publication Knowledge. Le stockage de test sert les handlers ASC sur la boucle locale avec un fournisseur de documents en mémoire. Les deux modes comparent la sortie du pipeline gouverné sur le même Snapshot et les mêmes arguments.

## Intégration

| Point | Responsabilité |
|---|---|
| `RuntimeRunService` et `AwpRuntimeRunQueue` | Valident la forme de l’option et permettent au serveur d’affecter le matériau AWP `1.3` aux seuls Runs opt-in. |
| `RuntimeExecutionMaterialResolver` | Vérifie la portée, l’UID et la génération du Tool dans le catalogue de l’agent. Vérifie la publication Knowledge de l’opération `StructuredQuery` sous l’autorité du Run. |
| `AgentFrameworkRuntime` | Utilise `AIFunctionDeclaration` pour le Tool sélectionné. Conserve les fonctions invocables pour les autres Tools. Détecte le lot non pris en charge avant la suspension et réinjecte à la reprise un `FunctionResultContent` lié au `CallId` sauvegardé. |
| `AwpAssignmentExecutor` et `AwpAssignmentRunner` | Publient l’état de la session sur l’API de checkpoint et libèrent la capacité à l’acquittement. Sur la nouvelle tentative, ouvrent un Turn, restaurent le checkpoint et terminent le même Run. |
| `RuntimeWorkerExecutionService` et stores d’affectation | Valident la preuve de propriété, le Turn et la taille de l’état. Le document d’affectation reçoit le checkpoint, la demande et le statut de suspension dans une seule écriture concurrente. |
| `RuntimeAssignmentLeaseGuardRegistry` | Révoque les gardes de l’affectation initiale après commit. L’acquisition du travail pour l’exécuteur serveur a sa propre durée et son propre identifiant de tentative. |
| `RuntimeWorkerOperationGateway`, `ToolExecutionPipeline` et Knowledge | L’exécuteur passe par les mêmes contrôles et les mêmes hooks que l’invocation immédiate. Le relais publié conserve sa liaison à la source et au profil de requête. Le handler Knowledge résout le Snapshot et applique la gouvernance existante. |

## Frontière durable

Le commit de suspension passe l’affectation en `WaitingForTool` et sa tentative en `Suspended`. Le Run reste `Running` pour les consommateurs existants. L’ancienne preuve de propriété ne peut plus servir à muter l’affectation. Le serveur lit chaque demande admissible, acquiert son exécution par comparaison d’ETag et possède un délai indépendant de 60 secondes. La requête est bornée à 30 secondes. Le commit du résultat et le passage en `Pending` sont atomiques. Le worker compatible prend une nouvelle tentative avec un fencing renouvelé. [Décision de conception](../../docs/decisions/0300-experimental-awp-deferred-knowledge-suspends-an-assignment.md)

La session MAF, les arguments et le résultat sont protégés séparément avec des finalités qui incluent la portée d’exécution et l’affectation. Le tout se trouve dans `RuntimeWorkerAssignments.Payload`, dans la base du plan Runtime sur l’autorité. En SQLite, le fichier par défaut est `runtime-plane.db` sous `Data:Directory`, avec une surcharge possible par `Data:RuntimePath`. Les documents du Snapshot restent dans le Storage désigné par la Knowledge Source. Les workers accèdent à la reprise via les appels AWP autorisés pour leur tentative. Les journaux corrèlent les coordonnées techniques et les captures ordinaires propres à cette invocation excluent la sortie documentaire et les arguments.

Lors d’une transition vers `Succeeded`, `Failed` ou `Cancelled`, la même transaction met à jour le Run et retire le checkpoint MAF différé ainsi que les arguments et le résultat protégés. L’affectation conserve les identifiants de l’appel et du checkpoint pour relier les traces AWP aux tentatives et aux Turns. L’historique conserve aussi la réponse finale du Run.

## Validation fonctionnelle

| Scénario | Observation |
|---|---|
| S01 · Nominal | Le Run différé a interrogé le vrai Tool publié et a terminé. Avec `qwen3.5:4b`, le test a comparé les arguments des appels, les identifiants de Snapshot et le contenu JSON des documents retournés. Ils correspondent entre les modes immédiat et différé et contiennent la valeur `42`. Le parcours déterministe a également réussi. |
| S02 · Capacité libérée | Pendant `WaitingForTool`, le premier worker, configuré avec une affectation concurrente, a terminé un Run de contrôle. Le contrôle utilise une réponse déterministe courte pour isoler la prise d’affectation du temps d’inférence. |
| S03 · Autre worker | Le test Ollama a arrêté le processus AWP initial et démarré un second processus. L’identité de worker et la tentative ont changé. Le Run, l’affectation et le `CallId` sont restés les mêmes. |
| S04 · Redémarrage de l’autorité | Le test a fermé le premier hôte après publication du checkpoint. Le second hôte a rouvert les mêmes fichiers SQLite et clés Data Protection, retrouvé la même demande et terminé le Run. Le serveur ASC de la fixture est resté disponible. |
| S05 · Résultat dupliqué | Le test de persistance a rouvert SQLite, rejeté une tentative d’exécution erronée, accepté le résultat valide et rejeté la répétition de son écriture. Une nouvelle tentative AWP a récupéré l’unique résultat durable. |
| S06 · Erreur du Tool | Une demande vers un Snapshot introuvable a traversé le vrai pipeline et a produit `knowledge_snapshot_not_found`. Un résultat d’erreur borné a permis la reprise et la fin du Run. |
| S07 · Isolation | Le test AWP a rejeté un UID de Tool différent de celui assigné. Le test SQLite a refusé la suspension avec une preuve dans un autre workspace. Aucune demande différée n’a été créée pour ces cas. |
| S08 · Conservation jusqu’à la fin du Run | Après réouverture de SQLite et publication du résultat, le second worker a lu le checkpoint et retrouvé le résultat associé au même `CallId`. Après réussite ou échec, la relecture de l’affectation confirme la purge et la présence des tentatives, du Turn et des événements. |
| S09 · Annulation | Le test a annulé un Run en attente du résultat, prêt à reprendre puis en cours de reprise. Dans les trois cas, la base a enregistré le Run annulé et purgé les données de reprise. Une publication tardive du résultat est refusée. |

Le parcours déterministe vérifie aussi qu’une réponse contenant deux appels différés échoue explicitement avant la création du checkpoint. [Tests Knowledge](../../tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.DeferredKnowledge.cs) · [Test de persistance et de fencing](../../tests/Agentstration.Runtime.Tests/RuntimeWorkerAssignmentTests.DeferredKnowledge.cs)

### Traces de démonstration

Essai Ollama avec arrêt du worker initial après confirmation de la suspension. Les deux tentatives portent le même Run et la même affectation.

```text
Run                 run-11a38048e1c74a4fa2edad45383acb94
Affectation         de2d6396-8fc2-47db-8809-e799f5f9629b
Worker initial      552c0ae9-182b-4885-83f5-0975b5af241a   PID 38448
Tentative initiale  668caf3d-f01c-47ff-8477-fed416d1a3aa
Worker de reprise   a5c042f0-105e-4885-b420-f74ffd7f9db4   PID 43688
Nouvelle tentative  a8aac11d-a40a-415e-a805-7b27816cbaf4
Turn d’origine      d28bafb1-ed61-4b0e-90f3-b269cf66524d
CallId d’origine    ce3fc6aa
Checkpoint          d8db3708c73b40e4a9a4cebb7e47c04b
Valeur observée     42
```

Après le redémarrage de l’autorité, le worker a retrouvé le Run `run-29749d38c6ea4fab86bd814f8239d775` et le checkpoint `a2355ed8a58749409c5b0c7ad30fdf66`. Il a repris sous le `CallId` `knowledge-deferred` avec la valeur `42`. Dans les deux essais, le test a confirmé la purge des données de reprise après la fin et la conservation des traces AWP.

## Limites et évolution

- L’essai couvre une suspension de Run, un seul appel dans le lot et un résultat de lecture borné. Les approbations, les lots mixtes, les suspensions répétées et les workflows demandent une sémantique supplémentaire.
- Le serveur peut recommencer une lecture d’un Snapshot après perte ou expiration de la tentative d’exécution. L’ETag et l’identité de tentative protègent le commit du résultat. L’industrialisation d’outils à effet de bord demande un contrat d’idempotence ou de réconciliation externe.
- La V2 réutilise l’affectation durable comme suivi de la demande d’outil. Un volume plus élevé pourrait nécessiter des index de travaux prêts. Une qualification multi-instance doit couvrir les courses entre acquisition, annulation et reprise.
- Les données protégées dépendent de la conservation des clés Data Protection de l’autorité. Les évolutions de format doivent versionner et tester les checkpoints, et épingler plus finement le matériel de reconstruction lorsque le modèle ou le profil peut changer.
- L’inspection conserve les identifiants des deux tentatives et des Turns. L’agrégation des métriques d’inférence sur l’ensemble des tentatives reste à spécifier pour un Run différé industrialisé.
- L’intégration réelle du modèle local passe par un résolveur de test vers l’Ollama existant. Les workers, les endpoints AWP, le pipeline Tool et le handler Knowledge restent ceux de l’application. La validation de la configuration Ollama via le catalogue AEP est un parcours distinct.

## Validation du dépôt

- Restauration NuGet et build Release de la solution terminés avec les analyseurs actifs. Le build final ne signale aucun avertissement.
- Les 58 tests ciblés d’affectation Runtime et de construction de l’agent MAF passent.
- La suite Fast a exécuté 3 517 tests sous la culture de la machine, avec 3 488 réussites et 29 échecs. La relance en anglais de trois modules de composants ramène les échecs observés à huit cas Console. Ils concernent la navigation ou l’état client lors de la suppression de ressources, en dehors de ce parcours AWP.
- La suite Integration a été lancée et arrêtée après des échecs des tests de refus de connexion du module PostgreSQL. La suite intégrale et l’exécution sur un véritable PostgreSQL restent non validées. Les validations V2 ont utilisé SQLite sur l’autorité.
