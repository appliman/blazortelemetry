# BlazorTelemetry

Avant toute intervention, lire et appliquer `E:\S5\Appliman\AGENTS.md` et ses guides obligatoires, dont `CODING_CONVENTIONS.md`. Les instructions les plus proches priment, sauf nommage du nouveau C# (convention B commune, contrats préservés).

Toujours demander confirmation pour toute action non demandée, même logique. Sans accord explicite, ne créer, modifier ni supprimer de fichiers supplémentaires. Limiter les interventions au code et à la configuration nécessaires. Aucune documentation sans demande explicite.

## Application

- Tous les textes visibles, messages de validation, journaux techniques et données de démonstration de BlazorTelemetry doivent être écrits en anglais.
- Ne pas ajouter de nouveau texte d'interface en français.
- Les instructions internes peuvent rester en français et doivent alors utiliser les accents.

Les mentions historiques `StockAsso2.*` dans ces règles décrivent les responsabilités à respecter dans BlazorTelemetry. Vérifier leurs équivalents dans la solution locale (notamment `BlazorTelemetry.Host`, `BlazorTelemetry.Sqlite` et `BlazorTelemetry.Tests`). Elles ne demandent ni de modifier ni de référencer StockAsso2.

Pour l’édition, utiliser directement les entités du projet, sans modèles Draft.

## Guides locaux

Avant chaque opération, lire et appliquer tous les guides concernés dans `docs/ai/` du worktree.

- Structure de solution, projets, tests, entités, persistance, contrats, mediator, validation ou composants web → `ARCHITECTURE.md`.
- Données, requêtes, SQLite, LINQ, schéma, migrations, handlers ou erreurs de traitement → `DATA_AND_MEDIATOR.md`. Aucune exception levée dans les handlers.
- Blazor, pages, édition, formulaires, autorisations ou affichage → `UI.md`. Placer le C# avant le HTML dans tous les composants Blazor.
- Démarrage du site ou modification du site → `LOCAL.md`. Privilégier le hot reload pour toute modification et éviter autant que possible une recompilation complète du site.
- Numéros de version → `VERSIONS.md`.
- Commit avec push ou contrôle Docker → `DOCKER.md`. La trace quotidienne ne dispense jamais du contrôle complet avant fusion vers main imposé par le guide commun `DOCKER_SECURITY.md`.
