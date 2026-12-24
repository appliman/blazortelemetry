### Gestion des numéros de version
- Utiliser un numéro de version au format `1.2.3.4`.
- Le premier nombre correspond à un changement majeur, comme le passage à une nouvelle version du framework .NET (par exemple de .NET 10 à .NET 11) ou une modification majeure de l'application.
- Le deuxième nombre correspond à un changement du schéma de la base de données, comme l'ajout d'une table ou toute autre évolution du schéma.
- Le troisième nombre correspond aux mises à jour globales, améliorations et nouvelles fonctionnalités. Il augmente toujours de `1` à chaque mise à jour et n'est jamais remis à zéro, afin de conserver le nombre total de mises à jour.
- Le quatrième nombre correspond uniquement aux corrections de bugs. Il augmente de `1` pour chaque correction de bug seule et est remis à zéro lorsque la correction accompagne une mise à jour qui incrémente l'un des trois premiers nombres.
