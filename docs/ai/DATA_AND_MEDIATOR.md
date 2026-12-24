# Données et traitements

### SQLite et LINQ
- Avec SQLite, ne pas effectuer de calcul, conversion ou transformation dans une requête LINQ exécutée en base.
- Précalculer les valeurs en C# avant la requête et les passer en paramètres. Si une opération n'est pas traduisible par SQLite, matérialiser d'abord les résultats puis effectuer le calcul ou le tri côté client.

### Handlers
- Ne jamais lever d'exception dans un handler.
- Si le handler retourne un `CommandResult` ou l'un de ses types dérivés, signaler l'erreur au moyen des `BrokenRules` du résultat.
- Si le handler ne retourne pas de `CommandResult` ou l'un de ses types dérivés, journaliser l'erreur avec le niveau `Error`.

## Migrations et schema

- Ne pas ajouter de scripts SQL de migration ecrits a la main pour les changements de schema.
- L'evolution du schema doit passer par les migrations design-time.
- Toute modification du schéma de données doit entraîner la création d'une migration dans le projet `StockAsso2.Sqlite`.
