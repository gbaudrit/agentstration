# POC V2 — Appel différé d’un outil Knowledge via AWP

L’expérience suspend un Run d’agent direct après un appel à un outil `query_documents` publié par une Knowledge Source. Le serveur exécute la requête sur un Snapshot exact et propose de reprendre le même Run à un worker compatible. Le worker restaure la session MAF et réinjecte le résultat sous le `CallId` d’origine.

## Démonstration avec Ollama

Démarrer l’Ollama local sur `127.0.0.1:11434` avec `qwen3.5:4b` déjà disponible, puis lancer depuis la racine du dépôt.

```powershell
./samples/awp-deferred-knowledge/Run-Demo.ps1 -OllamaModel qwen3.5:4b
```

Le scénario prépare des enregistrements synthétiques et un Snapshot avec la fixture ASC existante. Il publie le véritable outil Knowledge, l’assigne à un agent et compare les modes immédiat et différé sur la même requête et le même Snapshot. Le modèle reçoit la vraie sortie de l’outil via AWP. La fixture utilise les handlers ASC sur la boucle locale et un fournisseur de documents en mémoire pour éviter une dépendance à PostgreSQL.

Le test Ollama démarre des exécutables worker AWP séparés. Il vérifie qu’un autre Run utilise la capacité libérée, arrête le premier worker et termine le Run suspendu sur un second worker. La sortie indique les identifiants du Run, de l’affectation, des tentatives, des workers, du Turn, du checkpoint et de l’appel.

Le mode hors ligne remplace uniquement le modèle. Il couvre aussi le redémarrage du serveur avec les mêmes données SQLite et les mêmes clés de protection.

```powershell
./samples/awp-deferred-knowledge/Run-Demo.ps1 -Offline
```

Le profil [Nantes Alertes](../../deploy/bootstrap/profiles/nantes-alertes/80-knowledge.yaml) fournit une Knowledge Source de contenu non structuré. La fixture structurée du scénario fournit un `query_documents` déjà compatible avec le pipeline.

## Paramètres pour une instance Agentstration

Activer `Agentstration__RuntimeWorker__DeferredKnowledge__Enabled=true` sur l’autorité et connecter un worker issu de cette branche. Il annonce le matériau d’exécution AWP `1.3`. Le modèle Ollama se configure comme pour un Run d’agent direct existant.

Publier l’accès à une Knowledge Source structurée, obtenir un Snapshot prêt, et assigner à l’agent le membre `query_documents` de la version publiée de son ToolSet. Ajouter à la demande du Run `execution.parameters.deferredKnowledgeQuery` avec le nom de la Knowledge Source et l’identité exacte du Tool.

```json
{
  "execution": {
    "parameters": {
      "deferredKnowledgeQuery": {
        "source": "deferred-structured-knowledge",
        "scopeRef": "/instance",
        "toolUid": "<UID du Tool publié>",
        "toolGeneration": 1
      }
    }
  }
}
```

Dans la demande utilisateur, indiquer le Snapshot exact et faire appeler l’outil avec `snapshotId`, l’objet `query` et la taille de page voulue. Omettre le paramètre expérimental du Run pour la comparaison immédiate. En environnement `Testing`, `Agentstration__RuntimeWorker__DeferredKnowledge__TestDelay` permet de différer la prise en charge jusqu’à 20 secondes pour observer l’attente.

Le Run logique reste actif durant l’attente. L’état d’affectation `WaitingForTool` et sa tentative `Suspended` décrivent le moment où le worker a libéré sa capacité. Le serveur rend ensuite l’affectation réclamable à la publication du résultat. [Décision expérimentale](../../docs/decisions/0300-experimental-awp-deferred-knowledge-suspends-an-assignment.md)

Le checkpoint MAF, les arguments et le résultat différé restent disponibles pour la reprise tant que le Run est actif. La transaction qui enregistre la réussite, l’échec ou l’annulation retire ces données de l’affectation, y compris si l’annulation intervient pendant la reprise. La réponse finale du Run, les événements AWP, les tentatives, les Turns et les identifiants de corrélation restent consultables. Cette purge s’applique aux nouvelles transitions terminales.
