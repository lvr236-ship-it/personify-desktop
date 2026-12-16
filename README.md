# PersonifyFromPC

Petite appli Windows native (un seul `.exe`, rien à installer) qui pilote un module de pièce Bluetooth Low Energy Distech Controls / Acuity Brands **« my Personify »** depuis le PC plutôt que depuis le téléphone : **lumière, store et température sur un seul écran**.

<img src="docs/screenshot.png" width="300" alt="Écran principal"> <img src="docs/menu.png" width="260" alt="Menu des pièces">

- Interface minimaliste sans barre de titre Windows : l'en-tête sert à déplacer la fenêtre.
- Menu déroulant des pièces (clic sur le nom de la pièce) : favoris en tête, grisés s'ils ne sont pas détectés, puis modules à proximité avec la force du signal.
- Mémorise la dernière pièce choisie : pas de rescan au relancement.
- Lumière et store par curseurs (plus les raccourcis *Éteindre / 100 %* et *Monter / Descendre*), température par − / + au pas de 0,5 °C.
- Reconnexion automatique (backoff de 2 s à 30 s) quand le module est occupé ou que la liaison tombe.
- Bouton **Libérer** : coupe la connexion BLE pour laisser le téléphone reprendre la main.

## Télécharger

Prendre l'exe correspondant au PC dans la dernière [release](https://github.com/lvr236-ship-it/personify-desktop/releases/latest) :

| PC | Autonome (~60 Mo, rien à installer) | Léger (requiert le [.NET Desktop Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0)) |
|---|---|---|
| ARM64 (Surface / Snapdragon) | `PersonifyFromPC-win-arm64.exe` | `PersonifyFromPC-win-arm64-light.exe` |
| Intel / AMD | `PersonifyFromPC-win-x64.exe` | `PersonifyFromPC-win-x64-light.exe` |

Les empreintes SHA-256 sont dans `SHA256SUMS` (voir [docs/PUBLICATION.md](docs/PUBLICATION.md)).

Le cahier des charges complet (cartographie GATT, protocole, limites) est dans [docs/CAHIER_DES_CHARGES.md](docs/CAHIER_DES_CHARGES.md).

## Utilisation

1. Lancer `PersonifyFromPC.exe` (Windows 10 2004+ / Windows 11, Bluetooth activé).
2. Au premier lancement, le menu des pièces s'ouvre : prendre le module au signal le plus fort (c'est en général la pièce où l'on se trouve). Deux modules peuvent porter le même nom (ex. deux « Bureau 1 ») : c'est la force du signal qui les distingue. L'étoile ajoute une pièce aux favoris.
3. Régler lumière / store / température. Les valeurs sont relues toutes les 3 s.

**Le module n'accepte qu'une connexion à la fois.** Si *my Personify* est ouvert sur un téléphone à proximité, l'appli affiche un bandeau jaune et retente toute seule. L'inverse vaut aussi : cliquer **Libérer** (ou fermer l'appli) pour laisser le téléphone se connecter.

**Mode Auto :** une commande peut être acceptée par le module sans effet physique tant que le mode Auto est actif. Le format BLE est maintenant décodé (cahier des charges §5.3) : il n'y a pas de drapeau séparé, une consigne NaN signifie Auto et toute valeur numérique repasse en manuel. Depuis la v1.2, un bouton **Auto** discret (lumière, température) remet le module en Auto. Bouger le curseur ou toucher − / + repasse en manuel. Une priorité de l'interrupteur mural peut encore s'appliquer.

**Température :** c'est une **consigne relative** (écart par rapport à la normale, ex. +1,5), pas une température absolue. La plage est bornée à ±3 °C par prudence (hypothèse, voir `Protocol.TemperatureSetpoint`).

## Construire

Prérequis : [SDK .NET 10](https://dotnet.microsoft.com/download) (sur ce PC, il a été installé pour l'utilisateur dans `%USERPROFILE%\.dotnet` ; l'ajouter au `PATH` si `dotnet` n'est pas trouvé).

```powershell
.\publish.ps1                     # tests + publish\win-arm64\PersonifyFromPC.exe (Surface / Snapdragon)
.\publish.ps1 -Runtime win-x64    # PC Intel / AMD
.\publish.ps1 -FrameworkDependent # version légère (requiert le .NET Desktop Runtime 10)
```

La CI GitHub Actions ([.github/workflows/build.yml](.github/workflows/build.yml)) lance les tests et produit les quatre `.exe` (ARM64 / x64, autonome / léger) en artefacts à chaque push. **Pour publier une version** : `git tag v1.5.1` puis `git push origin v1.5.1` → une release GitHub est créée avec les `.exe` et leurs empreintes. Détails dans [docs/PUBLICATION.md](docs/PUBLICATION.md).

## Organisation du code

| Projet | Rôle |
|---|---|
| `src/PersonifyFromPC.Core` | Protocole et logique BLE, sans interface. `Protocol.cs` (UUID, trames de 8 octets, décodage float32), `DeviceScanner.cs` (scan filtré), `PersonifyClient.cs` (connexion, polling, écritures, reconnexion), `AppSettings.cs`, `Log.cs`. |
| `src/PersonifyFromPC.App` | Interface WPF : `MainWindow` (page unique + menu des pièces), `MainViewModel`, `RoomMenuViewModel` (scan, favoris), `ControlChannel` (regroupement / anti-rebond des écritures), `Themes/Theme.xaml` (couleurs, icônes, styles), `Assets/` (logo, icône). |
| `src/PersonifyFromPC.Cli` | Outil de diagnostic en lecture seule : `personify-cli scan [s]`, `personify-cli read <adresse>` (état + tableaux bruts en hexadécimal). |
| `tests/PersonifyFromPC.Tests` | Tests unitaires du protocole (trames comparées au `struct.pack` du prototype Python validé). |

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
- Les modules émettent avec des adresses BLE **aléatoires** (*random*) ; le type d'adresse vu au scan est mémorisé et réutilisé à la connexion.
- `GattSession.MaintainConnection = true` garde la liaison ouverte entre deux lectures ; elle est libérée à la fermeture de l'appli ou via **Libérer**.

## Hors v1 / pistes

Mode Auto du store, contrôle par sous-groupe (service `00010000`), ventilation / CVC / CO2 / scènes. Voir la section 9 du cahier des charges.
