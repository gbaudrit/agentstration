# Administrer les références Runtime

Ouvrez **Paramètres → Processeurs Runtime** et sélectionnez le périmètre de l’exécution. Un Run Workspace suit les règles du Workspace, même si son Agent appartient à l’Instance. La référence permet de transmettre une valeur sans l’insérer en clair dans l’entrée du modèle. Toute restitution exige une autorisation courante. [ADR-0361](../decisions/0361-runtime-references-and-selective-streaming.md)

## Choisir les règles et leurs périmètres

Une nouvelle Instance active le remplacement et la détection des URL HTTP(S) et des UUID/GUID. La conservation de l’entrée avant remplacement est désactivée par défaut. Les premiers démarrages utilisent le catalogue initial.

- Vérifiez la décision effective et son propriétaire. Une valeur par défaut peut être modifiée au périmètre suivant. Une activation ou désactivation explicite verrouille ce choix pour les descendants de l’Instance ou du Tenant.
- Pour chaque origine, choisissez l’héritage, l’obligation ou l’exclusion. Une origine obligatoire empêche la désactivation globale de sa règle. Un changement de verrou se fait au périmètre propriétaire.
- Testez avec un exemple synthétique en texte ou en JSON. Le test d’une règle accepte une définition inactive ou en cours d’édition. Le simulateur effectif tient compte du périmètre, de l’origine et des préférences de présentation. Les deux opérations s’exécutent sans créer de Run.
- L’interrupteur de l’Instance agit dès le prochain appel modèle, y compris pendant une exécution active. Les références déjà créées gardent leur portée et leurs contrôles de restitution.

Ouvrez une règle depuis la liste pour accéder à sa configuration et à son onglet **Exécution**. Dans la liste, **Tester les règles effectives** ouvre la simulation de toutes les règles enregistrées ou d’une sélection. **Paramètres des processeurs** ouvre les réglages du périmètre et l’interrupteur de l’Instance.

L’identifiant d’une règle est immuable. Utilisez son nom d’affichage pour la renommer. [API des règles](../reference/api/overview.md#runtime-reference-policies)

## Présenter un champ

Dupliquez la Query générée pour modifier la présentation d’un champ texte retourné. Une Query directe s’utilise indépendamment d’une Projection. Pour une transformation, une Projection ou un Tool qui publie un schéma, placez l’indication sur le champ texte du schéma de sortie.

```json
{
  "type": "object",
  "properties": {
    "clientId": {
      "type": "string",
      "x-agentstration.presentation": "reference"
    }
  }
}
```

Dans l’association Agent–Tool, choisissez d’hériter, de passer par référence ou de conserver la valeur. Les protections et les règles imposées priment. Publiez la nouvelle révision de l’Agent pour appliquer le choix. Indiquez explicitement quels champs d’entrée d’un Tool acceptent une référence avec `x-agentstration.acceptReference`. Le serveur valide ensuite la valeur concrète contre le contrat métier. [Contrats de présentation](../reference/api/overview.md#field-presentation-in-model-input)

## Provisionner les règles

Pendant le bootstrap initial de l’Instance, `builtins: { defaultEnabled: false }` laisse les règles intégrées disponibles pour une activation ultérieure. `builtins: { enabled: false }` interdit les règles intégrées actuelles et futures. Utilisez un manifeste `RuntimeReferencePolicy` avec l’identifiant immuable pour imposer la décision d’une règle donnée.

Le premier provisionnement enregistre sa décision sous le verrou d’initialisation, même sans profil. Après une interruption, relancez le même provisionnement. Une nouvelle version de profil ou un redémarrage conserve le résultat de l’initialisation.

Pour un bootstrap à la demande, prévisualisez les ajouts compatibles et les choix sur des règles ajustables. Les directives réservées à l’initialisation sont refusées. Une modification de politique entre l’aperçu et l’application impose un nouvel aperçu. Consultez le résultat de chaque ressource avant de relancer. [Exemples complets de manifestes](runtime-references.md#provision-and-change-a-catalog)

## Comparer ce qui a été envoyé au modèle

Pour comparer deux exécutions, ouvrez **Processeurs pour cette exécution** lors du lancement d’un Agent, d’un Flow publié ou d’un brouillon de Flow. Vous pouvez désactiver une sélection ou tous les éléments facultatifs avec le droit d’écriture dans le périmètre de l’exécution. Les choix s’appliquent à l’exécution et à ses sous-exécutions. Une règle devenue obligatoire s’applique dès le prochain appel modèle.

Les options de capture de l’exécution sont disponibles dans le même formulaire.

| Option | Données consultables |
| --- | --- |
| Arguments des Tools | Arguments autorisés au point d’appel |
| Réponses des Tools | Réponse brute et contributions éligibles transmises au modèle |
| Prompt modèle | Texte éligible remis au client modèle |
| Entrée avant remplacement par référence | Copie avant traitement des catégories déjà sélectionnées et admissibles |

L’option avant remplacement est indépendante. Elle exige une catégorie éligible déjà activée. Le contexte préparé, les exécutions transitoires et certaines entrées protégées ont des restrictions de capture.

Ouvrez la comparaison depuis l’activité, la causalité, les logs d’exécution ou les détails de tokens. Comparez l’identifiant d’appel, la tentative et la révision de politique. La colonne envoyée correspond au client modèle. Un échantillon de réponse brute du Tool constitue une autre observation. Les états partiel, tronqué et indisponible indiquent ce qui a pu être conservé. Pour un appel interrompu avant envoi, le côté envoyé peut être absent. [API de comparaison](../reference/api/overview.md#compare-one-model-call)

## Suivre la restitution

| Mode | Moment de restitution |
| --- | --- |
| `Streaming` | Dès qu’un fragment est prêt si aucun traitement ne nécessite d’attendre |
| `BufferedStreaming` | Le préfixe sûr est visible pendant que le serveur attend la fin d’un marqueur |
| `FullResponse` | L’intégralité de la réponse structurée est validée avant sa restitution |

Un module serveur peut fournir un processeur qui exige la réponse complète. Le Run fixe l’ordre des processeurs au démarrage. Ils traitent les champs texte du résultat symbolique avant la résolution des références et la validation métier.

Un résultat peut échouer après l’affichage d’un préfixe sûr. Vérifiez le statut terminal du Run. Le rejeu d’événements symboliques permet de retrouver une frontière de marqueur après reconnexion.

Une valeur ordinaire `[[v:…]]` se résout dans le Run exact. Les fragments `[[d:…]]` reposent sur une occurrence relue sous autorité dans une publication immuable ou une acquisition directe retenue. Une copie de texte ne crée aucun droit de lecture. En cas d’expiration ou de révocation, la restitution masque la valeur ou échoue selon le contrat. Les références ordinaires durables expirent après deux jours et les références transitoires restent en mémoire au plus quinze minutes.

Une Query gouvernée peut référencer les champs texte retournés par une acquisition directe ou matérialisée retenue, ou par un membre natif éligible d’un Snapshot structuré. La résolution vérifie la page exacte et les droits courants. Les requêtes Store autonomes restent hors de ce périmètre.

Les marqueurs `[[p:standard]]` et `[[s:production]]` sont réservés aux entrées déclarées d’un relais publié. Un Parameter garde son type métier. L’adaptateur protégé résout le Secret au moment de l’appel. [Bindings des Tools](../reference/secrets-and-vaults.md)
