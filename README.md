# PersonifyFromPC

Petite appli Windows qui pilote un module de pièce Bluetooth Low Energy Distech Controls / Acuity Brands **« my Personify »** depuis le PC plutôt que depuis le téléphone : **lumière, store et température sur un seul écran**.

<img src="docs/screenshot.png" width="300" alt="Écran principal"> <img src="docs/menu.png" width="260" alt="Menu des pièces">

- Interface minimaliste sans barre de titre Windows : l'en-tête sert à déplacer la fenêtre.
- Menu déroulant des pièces (clic sur le nom de la pièce) : favoris en tête, grisés s'ils ne sont pas détectés, puis modules à proximité avec la force du signal.
- Mémorise la dernière pièce choisie, mais jamais son autorisation : au relancement, l’application reste déconnectée.
- Lumière et store par curseurs (plus les raccourcis *Éteindre / 100 %* et *Monter / Descendre*), température par − / + au pas de 0,5 °C.
- Reconnexion automatique (backoff de 2 s à 30 s) quand le module est occupé ou que la liaison tombe.
- Bouton **Libérer** : coupe la connexion BLE pour laisser le téléphone reprendre la main.

Le cahier des charges complet (cartographie GATT, protocole, limites) est dans [docs/CAHIER_DES_CHARGES.md](docs/CAHIER_DES_CHARGES.md).

## Utilisation

1. Sur l’étiquette de l’équipement autorisé ou dans l’inventaire de l’exploitant, relever **l’adresse BLE complète de la salle** (six octets). Si elle n’est pas disponible, s’arrêter. Le nom annoncé, les barres de signal et le résultat d’un scan ne prouvent pas l’identité du module.
2. Ouvrir l’application (Windows 10 2004+ / Windows 11). Choisir une pièce dans le menu, un favori ou **Connecter** pour la dernière pièce. Saisir l’adresse relevée indépendamment ; le champ est vide et une différence interdit la connexion. L’étoile ne donne aucun droit.
3. Une fois connecté, régler lumière, store ou température. Les valeurs sont relues toutes les 3 s. Une perte de liaison ne permet de retenter que **la même adresse confirmée**, après nouvelle vérification de l’association Windows. **Libérer**, quitter ou choisir une autre pièce met fin à l’accord ; la prochaine connexion nécessite une nouvelle saisie.

**Limite de sécurité.** L’adresse seule n’authentifie pas l’équipement. L’app et la CLI exigent une association Windows existante, unique, **chiffrée et authentifiée**. Elles demandent à Windows cette même protection GATT pour les lectures d’état et le canal de commande ; avant chaque écriture, le client revérifie l’association et le niveau exigé sur ce canal. Aucun appairage automatique, essai en clair ou envoi de commande de test. Si l’identité ou la protection requise ne peut être établie (adresse renouvelée, matériel incompatible…), la commande reste bloquée : contacter l’exploitant. La saisie ne certifie pas la provenance de l’adresse et une écriture sans réponse ne prouve pas l’exécution physique de la commande.

**Le module n'accepte qu'une connexion à la fois.** Si *my Personify* est ouvert sur un téléphone à proximité, l'appli affiche un bandeau jaune et retente toute seule. L'inverse vaut aussi : cliquer **Libérer** (ou fermer l'appli) pour laisser le téléphone se connecter.

**Mode Auto :** une commande peut être acceptée par le module sans effet physique tant que le mode Auto est actif. Le format BLE est maintenant décodé (cahier des charges §5.3) : il n'y a pas de drapeau séparé, une consigne NaN signifie Auto et toute valeur numérique repasse en manuel. Depuis la v1.2, un bouton **Auto** discret (lumière, température) remet le module en Auto. Bouger le curseur ou toucher − / + repasse en manuel. Une priorité de l'interrupteur mural peut encore s'appliquer.

**Température :** c'est une **consigne relative** (écart par rapport à la normale, ex. +1,5), pas une température absolue. La plage est bornée à ±3 °C par prudence (hypothèse, voir `Protocol.TemperatureSetpoint`).

## Construire

Prérequis : [SDK .NET 10](https://dotnet.microsoft.com/download) (sur ce PC, il a été installé pour l'utilisateur dans `%USERPROFILE%\.dotnet` ; l'ajouter au `PATH` si `dotnet` n'est pas trouvé).

```powershell
.\publish.ps1                     # tests + publish\win-arm64\PersonifyFromPC.exe (Surface / Snapdragon)
.\publish.ps1 -Runtime win-x64    # PC Intel / AMD
```

La [CI GitHub Actions](.github/workflows/build.yml) lance les tests. La publication prévoit **quatre exécutables séparés** : autonome ou léger, chacun en `win-x64` et en `win-arm64`. Les légers exigent le **.NET Desktop Runtime 10 de l’architecture correspondante** ; voir [docs/PUBLICATION.md](docs/PUBLICATION.md) pour les noms des fichiers.

## Organisation du code

| Projet | Rôle |
|---|---|
| `src/PersonifyFromPC.Core` | Protocole et logique BLE, sans interface. `Protocol.cs` (UUID, trames de 8 octets, décodage float32), `DeviceScanner.cs` (scan filtré), `PersonifyClient.cs` (connexion, polling, écritures, reconnexion), `AppSettings.cs`, `Log.cs`. |
| `src/PersonifyFromPC.App` | Interface WPF : `MainWindow` (page unique + menu des pièces), `MainViewModel`, `RoomMenuViewModel` (scan, favoris), `ControlChannel` (regroupement / anti-rebond des écritures), `Themes/Theme.xaml` (couleurs, icônes, styles), `Assets/` (logo, icône). |
| `src/PersonifyFromPC.Cli` | Diagnostic en lecture seule : `scan [s]` liste les annonces ; `read <adresse>` demande la saisie interactive de l’adresse de source indépendante avant toute connexion. |
| `tests/PersonifyFromPC.Tests` | Tests hors radio : protocole, préférences, confirmation par salle, niveaux d’association et protection des commandes. |

API Bluetooth natives de Windows (`Windows.Devices.Bluetooth`) via `net10.0-windows10.0.19041.0` ; aucune dépendance externe.

### Ajouter une commande

Chaque valeur est un `ControlPoint` (ID de tableau, offset, caractéristique de lecture, plage) dans `Protocol.cs`. L'offset est la position en octets du float32 dans le tableau lu : pour exposer une nouvelle valeur, repérer son offset dans les tableaux bruts (`personify-cli read`), la déclarer, puis ajouter une carte dans `MainWindow.xaml`.

## Dépannage

- **Journal** : `%APPDATA%\PersonifyFromPC\log.txt` (étapes de connexion, chaque écriture avec sa trame hexadécimale). Préférences (pièce courante, favoris) : `settings.json` dans le même dossier.
- **« Le module est déjà utilisé par un autre programme sur ce PC »** : un autre processus local (ex. l'ancien prototype Python/bleak) tient le service GATT en exclusivité. Le fermer ; la reconnexion suit automatiquement.
- **« Module injoignable »** : téléphone connecté, ou module hors de portée.
- Option développeur : `PersonifyFromPC.exe --snapshot <dossier>` enregistre un rendu PNG de l'écran principal et du menu des pièces quelques secondes après l'ouverture. Avec `--demo` en plus, l'appli affiche des pièces fictives sans toucher au Bluetooth (c'est ainsi que sont faites les captures de ce README).

## Notes d'implémentation (constats de terrain)

- Sous Windows, il faut ouvrir explicitement le service GATT (`OpenAsync(SharedReadAndWrite)`) avant de lire ses caractéristiques ; un `SharingViolation` signifie qu'un autre processus local le tient.
- Pour chaque tentative, le client résout l’adresse confirmée dans les associations Windows. Un changement d’adresse ne déclenche jamais une recherche de remplaçant par nom ou signal.
- Le client ne demande pas à Windows de maintenir une reconnexion indéfinie : après une perte de liaison, sa boucle vérifie de nouveau la cible avant de reprendre.

## Hors v1 / pistes

Mode Auto du store, contrôle par sous-groupe (service `00010000`), ventilation / CVC / CO2 / scènes. Voir la section 9 du cahier des charges.
