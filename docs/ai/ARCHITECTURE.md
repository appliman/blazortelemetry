## Organisation de la solution

- `StockAsso2.Datas` contient les classes de base (POCO), les enums et les superenums. Cette assembly ne doit pas avoir de dependance applicative.
- `StockAsso2.EntityFramework`, `StockAsso2.SqlServer` et `StockAsso2.Sqlite` contiennent la configuration Entity Framework et referencent les classes de `StockAsso2.Datas`.
- Toutes les tables utilisees doivent etre configurees dans `OnModelCreating` ou via les extensions de configuration du modele existantes.
- `StockAsso2.Contracts` contient les requests liees aux POCO de `StockAsso2.Datas`.
- Les requests implementent le pattern mediator utilise par le projet.
- Chaque entite presente dans `StockAsso2.Datas` a son propre repertoire de contracts avec les requests CRUD attendues :
  - `Create(Entity)Request` pour la creation d'une entite.
  - `Delete(Entity)Request` pour la suppression d'une entite.
  - `(Entity)ListFilter`, qui implemente `IListFilter` et retourne une liste paginee de l'entite via `PagedList<IEnumerable<Entity>>`.
  - `Save(Entity)Request` pour la persistance des donnees, avec un resultat de persistance et la liste des regles de validation echouees en cas d'erreur.
  - `(Entity)ChangedNotification`, heritant de `EntityChangedNotificationBase`, pour notifier l'ajout, la modification ou la suppression d'une entite.
- Les projets `StockAsso2.*Api` contiennent les handlers concrets lies au mediator et effectuent la liaison a la base de donnees.
- Avant chaque sauvegarde, valider l'entite avec FluentValidation. Les validateurs sont dans les repertoires `Validators` ou `Validator` existants.
- Apres chaque sauvegarde reussie d'une entite, publier une notification globale pour indiquer qu'une entite a ete creee, modifiee ou supprimee.
- `StockAsso2.WebApp` est un site Blazor Server pour l'affichage public aux utilisateurs finaux et un dossier Admin est dédié pour le backoffice.
- `StockAsso2.Tests` contient les tests unitaires et les tests d'integration.
