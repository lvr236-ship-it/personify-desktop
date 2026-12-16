# Publication Windows

Choisir l’architecture **du poste** et le mode de distribution. Chaque fichier ci-dessous se distribue seul. Les versions légères exigent le **[Microsoft .NET Desktop Runtime 10 pour Windows](https://dotnet.microsoft.com/download/dotnet/10.0)** de l’architecture indiquée, à jour. Le runtime de base ou ASP.NET Core seul ne fournit pas WPF. **Aucun SDK n’est requis pour utiliser l’application.**

| Architecture | Mode | Fichier de la release | Runtime à installer |
|---|---|---|---|
| ARM64 | Autonome | `PersonifyFromPC-win-arm64.exe` | Aucun runtime .NET séparé |
| ARM64 | Léger | `PersonifyFromPC-win-arm64-light.exe` | Desktop Runtime 10 ARM64 |
| x64 | Autonome | `PersonifyFromPC-win-x64.exe` | Aucun runtime .NET séparé |
| x64 | Léger | `PersonifyFromPC-win-x64-light.exe` | Desktop Runtime 10 x64 |

## Construire et vérifier

Depuis la racine du dépôt sous Windows avec le SDK .NET 10, `.\publish.ps1 -Runtime win-x64` exécute les tests et produit `publish\win-x64\PersonifyFromPC.exe`. Ajouter `-FrameworkDependent` pour obtenir `publish\win-x64-light\PersonifyFromPC.exe` ; pour ARM64, remplacer `win-x64` par `win-arm64` (valeur par défaut). Le script refuse une sortie contenant un fichier ou un répertoire annexe plutôt que de perdre une DLL à la copie. Si le dossier contient des résidus d’une ancienne construction, l’inspecter puis le déplacer avant de recommencer.

La CI lance les tests du projet une fois. Pour chacune des quatre éditions, `publish.ps1` impose `PublishSingleFile=true` et exige un seul fichier non vide. Le mode autonome fixe `SelfContained=true` ; le léger fixe `SelfContained=false` et désactive la compression. La CI vérifie ensuite l’architecture PE de chaque EXE et, pour chaque architecture, que le léger a une empreinte SHA‑256 différente et une taille inférieure à l’autonome. Les quatre tailles en octets figurent dans le résumé GitHub Actions.

Ces contrôles de conditionnement **ne lancent pas l’application** et n’inspectent pas les DLL internes au bundle. Avant diffusion, essayer chaque autonome sur un poste de l’architecture correspondante sans .NET préinstallé, et chaque léger avec le seul Desktop Runtime 10 correspondant. Vérifier le démarrage et le chargement des fonctionnalités Windows utilisées.

Les PR, les push sur `main` et les déclenchements manuels construisent l’artefact `PersonifyFromPC`, sans release. Une release exige la **création par push d’un tag protégé** `vX.Y.Z` (trois entiers ASCII sans zéro initial, sauf `0`). Après validation du tag et réussite du build, le job `release` récupère uniquement l’artefact du même run, vérifie les quatre fichiers et leur manifeste `SHA256SUMS`, puis les joint à la release. Il ne fait ni checkout, ni compilation, ni exécution de l’application. Aucun tag n’est créé par ce job ; une release existante n’est pas écrasée.

Pour vérifier un fichier téléchargé : `Get-FileHash .\PersonifyFromPC-win-x64-light.exe -Algorithm SHA256`, puis comparer au nom correspondant dans `SHA256SUMS`. Le manifeste détecte une altération par rapport à la copie de référence ; **ce n’est ni une signature ni une attestation de provenance**.

Les quatre actions sont épinglées au SHA complet de leur version dans les dépôts officiels GitHub : [checkout v7.0.0](https://github.com/actions/checkout/releases/tag/v7.0.0), [setup-dotnet v6.1.0](https://github.com/actions/setup-dotnet/releases/tag/v6.1.0), [upload-artifact v7.0.2](https://github.com/actions/upload-artifact/releases/tag/v7.0.2) et [download-artifact v8.0.2](https://github.com/actions/download-artifact/releases/tag/v8.0.2).

## Réglages GitHub à appliquer avant le premier tag

1. **Settings → Rules → Rulesets → Tags** : activer une règle de création pour `v*` avec contournement limité aux responsables de publication. Dans une règle distincte, interdire les mises à jour et suppressions de ces tags sans accorder aux créateurs un contournement permanent. N’autoriser le tag que sur un commit relu et intégré à `main` ; le motif du tag ne garantit pas cette filiation.
2. **Settings → Environments → `release`** : créer explicitement l’environnement ; dans *Deployment branches and tags*, sélectionner uniquement le motif **de tags** `v*` (aucune branche). Exiger l’approbation d’un autre responsable, empêcher l’auto-approbation et désactiver le contournement administratif lorsque disponible. Avant d’approuver, contrôler le SHA du commit tagué, les modifications de CI, les résultats du build et l’artefact du run. Si le plan ou la visibilité du dépôt ne permettent pas ces règles, ne pas activer la publication automatique ; la mention `environment` seule ne protège rien.
3. **Settings → Rules → Rulesets → Branches** : protéger `main`, exiger une PR revue et le build réussi ; faire revoir `.github/workflows/` et `publish.ps1` par les responsables de publication (CODEOWNERS et revue obligatoire). Le workflow vient du commit tagué : un contributeur capable de le modifier sans revue pourrait supprimer ses contrôles.
4. **Settings → Actions → General** : laisser `GITHUB_TOKEN` en lecture par défaut ; ne pas transmettre aux PR de forks des jetons en écriture ou des secrets. Le build demande uniquement `contents: read` et ne persiste pas les identifiants Git. Seul `release` demande `contents: write`. Revoir les mises à jour des SHA des actions officielles ; activer les releases immuables si disponibles.
