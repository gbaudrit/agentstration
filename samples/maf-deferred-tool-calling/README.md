# POC MAF de reprise après un appel d’outil différé

L’expérience utilise un `ChatClientAgent`, la boucle native de Microsoft.Extensions.AI et un fichier JSON. Le processus agent demande un outil, écrit le checkpoint et quitte. Un deuxième processus exécute l’outil simulé. Un troisième restaure la session et transmet le résultat au modèle avec le `CallId` d’origine.

Les commandes suivantes partent de la racine du dépôt et utilisent le SDK .NET de `global.json`.

## Démonstration hors ligne

```powershell
./samples/maf-deferred-tool-calling/Run-Demo.ps1
```

Le script lance successivement `start`, `execute` et `resume`, chacun avec son propre PID. Il vérifie qu’un seul appel à `get_context` a été exécuté, que `execute_long_running_task` est resté en attente après `start`, et que la réponse finale contient `CTX-42` et `COMPLETED-job-42`. Le checkpoint est conservé dans le sous-répertoire ignoré `artifacts/`.

## Essai optionnel avec Ollama

Démarrer Ollama sur `127.0.0.1:11434` et disposer d’un modèle local qui prend en charge les outils. Les deux commandes ont été vérifiées avec `qwen3.5:4b`.

```powershell
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -Streaming
```

Le script affiche les appels et résultats par identifiant. Le test échoue si le modèle répond prématurément, demande un autre travail ou omet un résultat dans sa réponse finale.

Pour demander les deux appels **dans la même réponse**, ajouter `-MixedBatch` aux commandes Ollama.

```powershell
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -MixedBatch
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -MixedBatch -Streaming
```

Le script vérifie que la première réponse contient les deux appels, que la reprise transmet les deux résultats avec leurs identifiants d’origine et que le compteur de l’outil immédiat reste à une exécution. Il tente ensuite une seconde reprise et vérifie que le checkpoint reste identique et qu’aucune inférence supplémentaire ne démarre.

Pour interrompre le premier processus juste après la publication du checkpoint, ajouter `-KillAfterCheckpoint` dans PowerShell 7. Le script attend le signal émis après l’écriture du fichier et tue ce processus avant de lancer l’exécuteur.

```powershell
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -MixedBatch -KillAfterCheckpoint
```

Pour tester deux appels différés du même outil dans le même lot, utiliser `-DeferredPair`. Le script enregistre le résultat du second appel en premier et tente une reprise avec ce seul résultat. Il vérifie que cette tentative n’appelle pas le modèle et laisse le checkpoint identique. Il fournit ensuite le premier résultat et vérifie que l’inférence reçoit les deux `CallId` d’origine dans l’ordre des appels.

```powershell
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -DeferredPair
./samples/maf-deferred-tool-calling/Run-Demo.ps1 -OllamaModel qwen3.5:4b -DeferredPair -Streaming
```

## Tests déterministes

```powershell
dotnet test --project samples/maf-deferred-tool-calling/tests/Agentstration.DeferredToolCalling.Poc.Tests.csproj --configuration Release
```

MSTest utilise un faux `IChatClient` et les vrais composants MAF et Microsoft.Extensions.AI. Le test processus attend l’écriture du checkpoint, tue le premier processus, puis vérifie la reprise, les résultats dupliqués et l’absence de rejeu.

## Commandes individuelles

Exécuter le script une fois pour compiler, puis choisir un chemin de checkpoint inédit dans un répertoire existant.

```powershell
$poc = './samples/maf-deferred-tool-calling/bin/Release/net10.0/Agentstration.DeferredToolCalling.Poc.dll'
$checkpoint = Join-Path ([System.IO.Path]::GetTempPath()) "maf-deferred-$([guid]::NewGuid()).json"
dotnet $poc start $checkpoint
dotnet $poc execute $checkpoint
dotnet $poc resume $checkpoint
```

`start` accepte un nom de modèle Ollama et `--stream`. Choisir `--mixed-batch` pour le lot mixte ou `--deferred-pair` pour deux appels différés. `execute` accepte un `CallId` pour résoudre un seul élément du lot. `record <checkpoint> <CallId> <error|cancelled|timed_out> <detail>` enregistre un échec produit par un exécuteur séparé. `--hold-after-save` maintient le processus `start` ouvert après le checkpoint pour reproduire une interruption forcée.

Utiliser des données synthétiques. Le JSON contient l’historique complet de la session en clair. Voir le [rapport technique](REPORT.md) pour les résultats, la portée des garanties et la projection AWP.
