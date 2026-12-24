# Interface web

- Ne pas creer de modeles `Draft` pour l'edition : utiliser directement les entites de `StockAsso2.Datas`.
- Dans tous les composants Blazor, placer le code C# avant le markup HTML.

### Formulaires
- Tous les formulaires existants ou a venir doivent utiliser les floating labels Bootstrap 5.3 : https://getbootstrap.com/docs/5.3/forms/floating-labels/.
- Pour les champs de saisie d'un formulaire, utiliser en priorité les composants `SuperInput*` existants quand ils couvrent le besoin.

### Pages Blazor admin
- Dans l'admin, une route doit correspondre a une seule page et a une responsabilite claire.
- Separer les pages de liste des pages d'ajout ou d'edition pour tous les items admin.
- Eviter les pages `*Home.razor` qui combinent liste et edition. Par exemple, remplacer `BrandsHome.razor` par `BrandList.razor` et `BrandEdit.razor`.
- Pour conditionner l'affichage selon les droits, utiliser au maximum des blocs `<AuthorizeView Policy="@nameof(Policies.HasAdminAccess)">` plutôt que des conditions dans le code C#.

### Affichage site web
- Ne jamais créer de décorateurs ni de classes intermédiaires à mapper autour des entités de `StockAsso2.Datas` pour la partie web ; utiliser directement les entités du projet.
- Pour afficher les enums dans le site web, utiliser la methode d'extension `ToFriendlyName()`.
- Dans le front web, toute propriété `Presentation` d'une entité qui implémente `IMarkdownable` doit être rendue avec Markdig et les extensions emoji et Bootstrap.
- Ne jamais afficher la devise en texte `EUR` dans l'interface ; utiliser le symbole `€`.
- Dans le site web, éviter de mettre les textes d'affichage en dur dans des méthodes C# quand ils servent uniquement au rendu. Privilégier les textes directement dans le contenu HTML/Razor pour garder le markup lisible et localiser facilement les messages. Par exemple, éviter des méthodes du type `GetStockLabel`, `GetOptionsLabel` ou `GetCartStatus` qui retournent des messages UI comme `En stock`, `Sans option` ou `Panier en cours`.
