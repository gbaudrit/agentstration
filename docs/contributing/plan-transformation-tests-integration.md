# Plan d’application de la politique de tests des agents

**Proposition à valider avant activation.** Cette politique s’appliquerait aux nouveaux tests, aux régressions et aux migrations de tests existants. La première livraison porterait sur les instructions des agents. Les lots de transformation commenceraient après adoption de ces instructions.

## Décision proposée

Pour chaque comportement, choisir le niveau le plus bas capable de détecter sa régression. Pour retirer un cas d’intégration, montrer où chacune de ses garanties est désormais vérifiée. Une méthode paramétrée peut contenir à la fois des variantes à transférer et des variantes à conserver.

L’audit de `main` à `db4546b0` recense **1 337 cas d’intégration backend**, SDK AEP autonome inclus. Un cas correspond à une variante MSTest découverte. Ces chiffres servent à prioriser une revue, puis une migration par famille.

| Décision issue de l’audit | Cas backend | Conséquence pour le plan |
| --- | ---: | --- |
| Scinder la preuve | 661 | Candidats à 12 scissions avec TU, 644 avec composant et 5 avec les deux niveaux. Identifier les assertions qui exigent encore la frontière réelle. |
| Transférer entièrement après vérification | 37 | Deux cas produit ont démarré un host. Les 35 autres exercent les diagnostics HTTP sortants avec un host construit et aucun démarrage observé. |
| Transfert démontré sur la branche POC | 2 | Reprendre la matrice et les témoins RSS du POC lors du rapprochement avec la branche de mise en œuvre. |
| Conserver l’intégration | 637 | La garantie identifiée porte sur un contrat technique, y compris les profils spécialisés. |

Parmi les 818 cas backend avec un démarrage observé, 415 contiennent une preuve potentiellement transférable. Pour 413 d’entre eux, la cible est une **scission**. La baisse du nombre de hosts devra donc être mesurée après migration. La revue frontend .NET identifie séparément 15 cas à scinder et 18 à conserver. Les parcours navigateur relèvent de leur propre validation.

## Règles à inscrire dans les instructions des agents

| Règle | Instruction applicable au code et à la revue |
| --- | --- |
| **1. Nommer la garantie avant de choisir la fixture** | Pour un nouveau test ou une régression, identifier l’entrée, l’action observable et le résultat qui doit changer en cas de défaut. Pour un test existant, lire le corps, les helpers, l’initialisation et les `DataRow`. Un nom de projet, une durée courte ou l’appartenance à Fast ne suffisent pas à déterminer le niveau. |
| **2. Choisir le niveau selon la preuve** | Choisir **TU** pour une règle isolée déterministe, **composant** pour plusieurs éléments de production qui coopèrent en mémoire, **intégration** pour un contrat vérifié sur sa frontière réelle, **architecture** pour une contrainte structurelle. Une régression de parcours navigateur peut exiger un test de bout en bout. Placer la preuve auprès de la famille qui possède le comportement. |
| **3. Expliquer le recours à l’infrastructure** | Pour toute intégration ajoutée ou conservée lors d’une scission, écrire en une phrase quelle régression elle seule détecte sur cette frontière. Reprendre les statuts, en-têtes et identités pour un contrat HTTP, les contraintes ou relectures pour SQL, la reprise pour un worker. Une base SQLite en mémoire utilise le moteur relationnel. La résolution des inscriptions DI de production peut constituer une intégration sans démarrer de host. |
| **4. Garder la logique à tester réelle** | Instancier directement le système sous test. Exécuter modèles, validateurs JSON, transformations, mapping, conversion EDM et règles de matérialisation de production. Doubler uniquement les dépendances externes pertinentes. Si l’isolation demande de reproduire le métier dans les mocks, examiner la responsabilité du composant. Extraire une règle ou un port seulement si cette responsabilité existe dans le produit, en préservant ses contrats publics. |
| **5. Privilégier Moq aux frontières appropriées** | Pour une interface de persistance, publication ou service distant, employer Moq quand quelques réponses ou effets suffisent. Utiliser un mock neuf par test, `MockBehavior.Loose` explicite par défaut et les seuls setups nécessaires. Contrôler les identifiants significatifs et l’annulation si le contrat la prévoit. Observer d’abord résultat, erreur, état ou données produites. Utiliser `Verify` pour un effet contractuel, par exemple `Times.Never()` pour toute préparation de publication après rejet. Réserver `Strict` aux scénarios où un appel inattendu constitue une anomalie. |
| **6. Rendre les preuves rapides autonomes** | Un TU ou un composant doit pouvoir tourner seul, hors réseau, sans host applicatif, base relationnelle, processus enfant ou fournisseur externe. Une horloge contrôlée, un faux `HttpMessageHandler`, des fixtures JSON lisibles ou un fake local avec état peuvent suffire. Garder les données et doubles propres au cas. Utiliser une synchronisation pilotée par le test pour l’annulation ou la concurrence. Une fixture de données du dépôt peut être lue pour exercer son contenu. Si le comportement étudié est celui du disque, garder l’intégration au système de fichiers. |
| **7. Préserver les contrats qui exigent le système réel** | Garder des témoins pour les autorisations et l’isolation inter-workspace sur le vrai point d’entrée, les routes et leur traduction d’erreurs, le câblage DI, les requêtes SQL, les migrations, les transactions, l’idempotence durable et la reprise après interruption, selon ce que le cas prouve. Une décision « refuser avant écriture » se teste avec le port de stockage. « Pas de double publication malgré un acquittement perdu » se vérifie aussi sur les stores réels. Ni un `DbContext` mocké ni EF Core InMemory ne prouvent un contrat relationnel. |
| **8. Démontrer l’équivalence avant tout retrait** | Pour chaque garantie de chaque variante concernée, relier l’ancien cas au nouveau test et à l’intégration témoin si la frontière intervient. Exécuter le nouveau test et le témoin pertinent. Un `NotExecuted` ou un résultat inconclusif laisse la preuve ouverte. Garder le cas d’origine tant que l’équivalence ou le résultat du profil requis manque. Une mutation ciblée et rétablie peut confirmer la sensibilité d’un nouveau test. Un pourcentage de couverture, même stable, ne suffit pas pour autoriser le retrait. |
| **9. Donner une fonction distincte à chaque niveau** | Pour une même fonctionnalité, répartir les variantes de données sur le niveau rapide et garder un témoin par contrat technique distinct. Justifier un doublon par le défaut supplémentaire qu’il détecte. Réutiliser les projets, fixtures et assertions MSTest du dépôt. Un changement de profil d’exécution d’un test déjà autonome peut suffire. |
| **10. Valider et mesurer le lot** | Exécuter d’abord le projet affecté et les intégrations témoins, puis Fast et Integration selon le harness. Ajouter le profil spécialisé lorsque la garantie en dépend. Dans la PR de migration, indiquer garanties transférées, tests témoins, commandes, résultats et cas ignorés. Mesurer les gains annoncés sur le même périmètre et avec le même parallélisme. |

Pour la règle 5, un stub suffit pour fournir une valeur. Préférer un fake lorsque la dépendance porte un état réutilisé. Garder les assertions de résultat explicites et réserver l’ordre des appels aux protocoles qui l’exigent. Éviter les partial mocks, les mocks récursifs, les vérifications globales et les callbacks qui réimplémentent une règle. Le POC référence Moq dans un projet de tests avec une version centralisée. Vérifier la révision cible, les transitives, la compatibilité, les licences, les avis de sécurité et les communications externes avant une introduction ou une mise à jour. [Conventions Moq et vérification du POC](datasource-testing-poc.md#conventions-moq-proposées) · [Catalogue de la révision auditée](https://github.com/gbaudrit/agentstration/blob/db4546b0/Directory.Packages.props)

### Arbitrages de classement

| Garantie demandée | Niveau et montage |
| --- | --- |
| Une lecture bornée accepte exactement N octets et refuse N + 1, y compris en plusieurs blocs | **TU** avec le lecteur de production et un flux mémoire. |
| Le mapping RSS donne deux documents et le dépassement du plafond interdit toute préparation ASC | **Composant métier** avec le vrai moteur et un port de publication observé. |
| Le client sérialise les bons identifiants, transmet l’annulation ou restitue l’erreur d’un fournisseur | **Composant d’adaptateur** avec client réel et réponse contrôlée. La compatibilité avec le serveur effectif relève d’un témoin d’intégration. |
| Après redémarrage, l’acquisition retrouve les identités et le contenu persistés | **Intégration** avec reconstruction et relecture réelle. |
| Le domaine Flow reste indépendant du stockage concret | **Architecture** avec inspection des dépendances autorisées. Ajouter ce contrôle si une règle de conception validée le justifie. |
| Un écran Razor rend le diagnostic et reflète l’action de l’utilisateur | **Composant UI** avec bUnit et client contrôlé. Garder Playwright pour les comportements propres au navigateur et les parcours servis. |

Employer un niveau principal pour compter un cas. Les sous-types proposés `Component.Service`, `Component.Adapter` et `Component.UI` précisent le propriétaire et la fixture. Host, SQL, provider opt-in, backend et frontend sont des axes complémentaires. Avant d’introduire un filtre MSTest, vérifier sa découverte sur les variantes et sa compatibilité avec les catégories existantes et les profils opt-in.

## Intégration dans le dépôt

| Emplacement | Changement proposé à l’adoption |
| --- | --- |
| [AGENTS.md, section Tests](../../AGENTS.md#tests) | Garder MSTest, le test dans le même changement et les garanties déjà exigées. Ajouter le choix du niveau par garantie, la justification du host ou du store, le recours aux doubles de frontière et la démonstration d’équivalence avant retrait. Renvoyer au guide détaillé. |
| [Guide de tests](testing.md) | Centraliser les définitions, les exemples de classement, les conventions Moq, le traitement des variantes et des profils spécialisés, et la checklist de migration. La politique de Fast exclut déjà host ASP.NET, base relationnelle, processus enfant et provider distant. |
| [Validation dans le modèle de PR](../../.github/pull_request_template.md#validation) | Utiliser la section existante. Pour une PR qui retire ou scinde de la couverture, y consigner la matrice ci-dessous. Pour un ajout simple, nommer la garantie et la frontière suffit. |
| [Instructions UX](../../automation/playwright/AGENTS.md) | Appliquer les règles existantes de parcours, smoke et validation UX aux changements de surface. Les ratios backend se suivent sur leur propre périmètre. |

**Texte court proposé pour la section `Tests` de `AGENTS.md`**

> Choose the lowest test level that can detect the specified regression. Test isolated rules directly and exercise collaborating production components in process. Keep business logic real. Prefer Moq for simple external ports and a dedicated fake for reusable state.
>
> When adding or retaining an integration test in a migration, identify the contract that requires the real boundary. Keep an integration witness for each distinct transport, authorization, persistence or recovery guarantee affected by the change.
>
> Before removing an integration case or data row, map its observable guarantees to named replacement tests and any retained integration witnesses. Record the results in the pull request. Keep the original case when the required provider profile was skipped or equivalence is still open. Follow the test lane guide for examples and the migration checklist.

**Exemple de ligne de revue fondé sur le POC**

| Ancienne variante | Garantie déplacée | Nouveau test | Témoin conservé et limite |
| --- | --- | --- | --- |
| `RssRunsIntoDataSpaceWithoutTransformationCalls`, dépassement du nombre d’enregistrements | Le plafond déclenche le diagnostic ASC et interdit toute préparation de publication | `RecordLimitRefusesTheBatchBeforePreparingPublication` | Le rejet logique RSS conserve la propagation commune et l’absence de publication. La réponse HTTP de bout en bout spécifique au plafond d’enregistrements sort de la couverture PostgreSQL du POC. Consigner ce détail pour que la revue puisse accepter ce partage ou demander un témoin dédié. |

Le résultat du profil et les commandes exécutées accompagnent la matrice. Si la réponse HTTP spécifique est elle-même un contrat à préserver, garder une assertion de transport portant sur ce code avant d’autoriser le retrait. [Matrice et validation de la verticale](datasource-testing-poc.md#matrice-comportementale)

**Checklist de review d’une migration**

- [ ] Les entrées, sorties, diagnostics et effets interdits de chaque variante retirée renvoient à un test précis.
- [ ] Le nouveau test exerce le code de production et peut échouer si la règle change. Les doubles représentent uniquement les dépendances nécessaires au scénario.
- [ ] Pour chaque garantie de frontière, le témoin identifié a réussi dans le profil qui exerce effectivement cette frontière.
- [ ] Les résultats distinguent les cas passés et ignorés. Toute différence de couverture ou de coût est expliquée avant la décision de retrait.

## Ordre d’application

| Étape | Action et périmètre | Critère de sortie |
| --- | --- | --- |
| **0. Adopter les instructions** | Relire la politique avec les mainteneurs sur trois cas concrets : règle pure, scénario mixte, reprise durable. Après accord, intégrer la synthèse dans `AGENTS.md` et la référence détaillée dans le guide. | Les agents et les reviewers peuvent choisir le même niveau et expliquer ce qui autorise le retrait d’une variante. |
| **1. Prévenir les nouveaux écarts et fiabiliser le classement** | Appliquer les règles à tout test créé ou modifié. Examiner les 197 TU, 333 composants et 13 contrôles d’architecture backend déjà rangés dans Integration. Examiner aussi les 43 intégrations trouvées dans Fast. Conserver les identifiants de cas et les profils de propriétaire, notamment le SDK AEP. | La découverte avant/après retrouve les cas déplacés et leurs variantes. La boucle rapide respecte ses contraintes. |
| **2. Valider les premiers transferts complets** | Reprendre les deux précédents RSS. Traiter ensuite l’échantillon brut invalide et le profil RSS permissif, puis les 35 diagnostics HTTP sortants avec handler contrôlé. Conserver les preuves d’autorité, de branchement du profil et de configuration des handlers. | Les assertions passent au niveau cible et les témoins intégrés passent sur leurs profils. Mesurer séparément hosts construits et démarrés. |
| **3. Scinder progressivement les cas mixtes** | Avancer par familles de variantes. Commencer par les plages d’octets ASC avec un témoin MCP, puis poursuivre sur DataSources, Flows, ressources et autres projets d’après l’inventaire. Examiner les règles d’isolation, de persistance et de reprise avec leurs propriétaires. | Chaque retrait a une ligne de matrice vérifiée. Les profils spécialisés qui conditionnent un retrait ont été exécutés. Une famille peut conserver tous ses témoins à l’issue de la revue. |
| **4. Ajuster sur les résultats** | Suivre par lot le nombre de cas par niveau, les hosts construits et démarrés, l’usage des bases, les cas ignorés, les garanties couvertes et la médiane de la boucle locale sur plusieurs passages comparables. Évaluer ensuite l’intérêt d’une évolution des profils CI. | Disposer de mesures comparables et d’une explication des gains ou de leur absence avant d’étendre le découpage. |

Les deux premiers candidats avec démarrage observé sont identifiables dans la révision auditée. Le premier protège l’accès au brut après rejet et le second le résultat de la transformation de données RSS permissives. [Échantillon brut invalide](https://github.com/gbaudrit/agentstration/blob/db4546b0/tests/Agentstration.Api.DataSources.Tests/DataSourceDatasetTests.Samples.cs#L55) · [Profil RSS permissif](https://github.com/gbaudrit/agentstration/blob/db4546b0/tests/Agentstration.Api.Resources.Tests/TransformationSchemaTests.cs#L102)

**Pilotage backend.** La trajectoire proposée est d’environ **70 % de TU et composants, 10 % d’architecture et 20 % d’intégration**. Compter une fois chaque variante sur l’inventaire backend complet, avec un périmètre SDK explicite et constant. Suivre séparément le frontend, les E2E et la performance. L’acceptation d’une PR dépend des garanties et de leur exécution. Le ratio sert à repérer une dérive sur plusieurs lots. Un écart invite à examiner les causes, sans créer de test d’architecture ou supprimer une frontière pour atteindre un chiffre.
