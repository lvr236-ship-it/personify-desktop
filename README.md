# PersonifyFromPC 1.4.4

Piloter la lumière, le store et la consigne de température d’un module **my Personify** depuis Windows 10 (2004 ou plus récent) ou Windows 11.

## Ouvrir la salle choisie

1. Ouvrir **Choisir une pièce**. Le menu écoute les annonces Personify et présente les salles entendues depuis son ouverture, avec leur nom et leur signal en dBm. Un nom reçu plus tard ou un nouveau signal met la ligne à jour. **Aucune association, aucun cache Windows et aucune saisie d’adresse ne sont nécessaires pour voir les salles.** Fermer le menu (Échap ou clic à l’extérieur) arrête la découverte et efface cette liste.
2. **Cliquer sur la ligne voulue.** Son nom devient le titre et le menu se ferme. Le PC libère d’abord toute liaison précédente et ouvre le module avec **l’adresse et le type exacts de cette ligne**. Il n’envoie pas de commande. Pour une annonce sans nom, le titre est « Salle sans nom lisible ». Deux noms identiques ou un écart avec le nom Windows ne changent pas la cible.
3. **Connecté · lecture seule** signifie que les valeurs ont été lues, mais pas que Windows autorise les commandes protégées. Les contrôles sont désactivés. **Connecté** permet de demander une commande, sous réserve d’une nouvelle vérification au moment de l’envoyer. En cas de refus d’ouverture, le choix reste affiché mais n’est pas présenté comme connecté.
4. **Libérer** coupe la liaison et annule les tentatives ; **Connecter** redemande l’ouverture du même choix. Changer de ligne révoque immédiatement les commandes en attente ; une commande déjà remise à Windows ne peut pas être rappelée. L’étoile classe une salle détectée sans la sélectionner ni la connecter.

Au prochain lancement, seul le **libellé du dernier choix** est rappelé dans le titre. Il ne désigne pas un endpoint et ne restaure aucune connexion. Choisir à nouveau une ligne reçue en direct.

Une ligne signifie **« annonce reçue »**, pas **« commande autorisée »**. Le menu n’interroge pas les services GATT des salles détectées et ne présente ni ne journalise leurs identifiants radio. Un signal plus fort n’est pas une preuve d’identité ou de position. Une salle sans nom lisible reste visible ; si plusieurs salles ont des noms indistinguables, le signal ne sert pas à les départager.

## Ce que Windows vérifie

- **Ouverture et lecture (interface graphique).** Comme dans le parcours manuel de la 1.2.1, le clic appelle `BluetoothLEDevice.FromBluetoothAddressAsync(adresse, type)`. Aucun appairage préalable demandé par l’application, aucune liste d’associations, aucun cache de services prérempli. Windows et l’équipement décident de l’accès. Le client contrôle l’adresse, le type et l’ID retournés ; il garde cet ID en mémoire pour le choix courant. Il découvre les deux services attendus et les trois caractéristiques de lecture sur ce handle, sans cache. Un refus d’ouverture ou de lecture arrête la tentative : pas d’autre identité, pas de réessai avec des permissions plus faibles.
- **Autorisation du service de commande.** Une fois l’état lu, l’application demande à Windows l’accès au **service de commande découvert sur ce module**, avec `GattDeviceService.RequestAccessAsync` depuis le dispatcher de l’interface. Il faut une réponse `Allowed` **et** un `DeviceAccessInformation.CurrentStatus` autorisé pour ce service. Une association permanente dans les préférences Windows n’est plus un prérequis. Une annonce, un UUID, une lecture réussie ou la permission Bluetooth générale ne donnent pas cet accord.
- **Écriture protégée.** Avant chaque remise de trame, Auto compris, l’application vérifie à nouveau la sélection, la connexion, l’accord en cours et l’unique caractéristique d’écriture sans réponse du service. Elle exige `GattProtectionLevel.EncryptionAndAuthenticationRequired` sur cette caractéristique. Cette propriété exprime la **protection demandée**, pas une mesure du lien : c’est Windows qui applique l’exigence à l’opération réelle. Il n’y a ni commande d’essai, ni réessai en clair. Une commande préparée avant une révocation ne peut plus partir.

**Que faire en lecture seule ?** Lire le motif dans le bandeau. Si Windows refuse l’accès au service ou ne peut pas le confirmer, les curseurs restent désactivés. Un refus d’autorisation du périphérique n’est pas une demande d’appairage. **Authentifier** n’apparaît que si la pile signale explicitement que l’authentification, le chiffrement ou la taille de clé est insuffisant pour le canal de commande et que le service reste autorisé. Si vous êtes habilité sur le site, ce bouton ouvre la procédure standard Windows d’appairage chiffré et authentifié pour la même cible. L’application ne saisit pas de PIN et ne valide pas le consentement à votre place. Après accord, elle revérifie le service et la protection ; **il faut refaire un geste pour envoyer une commande**. Annuler ou recevoir un refus ne déclenche pas d’autre procédure. Si le pilote ferme la liaison pendant l’appairage, libérer puis rouvrir explicitement la même salle.

**Limites.** L’accord Windows concerne l’accès de l’application au service, pas votre droit de piloter une salle physique. Respecter les consignes du site. Une annonce n’authentifie pas la pièce ; ni le nom ni le signal ne servent à retrouver un autre endpoint. Le résultat dépend du pilote, des règles Windows et de l’équipement. Une écriture sans réponse peut ne rapporter aucun détail ATT : l’application n’en déduit pas qu’il faut appairer.

## Commandes et états

Les valeurs sont relues toutes les trois secondes. La température est un écart relatif (pas de 0,5 °C, entre −3 et +3 °C), pas une température absolue. **Auto** rend la main au module pour la lumière ou la température. Une commande envoyée sans réponse ne garantit pas un mouvement physique ; la régulation locale peut garder la priorité.

Le module n’accepte qu’une connexion à la fois. Si un téléphone l’occupe ou si la liaison tombe, l’application peut retenter **la même salle** avec des délais de 2 à 30 secondes. Une coupure avant la demande d’accès au service n’est pas un refus : la demande pourra être faite sur la nouvelle liaison. Un refus déjà rendu par Windows n’est pas redemandé automatiquement, même si la liaison tombe au même moment.

## CLI de diagnostic (lecture seule)

| Commande | Effet |
|---|---|
| `personify-cli rooms` | Liste les salles vérifiées, leur nom, leur adresse et leur ID Windows. N’ouvre pas de connexion. |
| `personify-cli read` | Affiche cette liste ; saisir **une fois** le numéro de la salle. Entrée seule annule, même si une seule salle est proposée. |
| `personify-cli read "<ID Windows>"` | Lit uniquement l’endpoint indiqué s’il figure dans l’inventaire vérifié du moment. L’adresse seule n’est pas acceptée. |
| `personify-cli scan [secondes]` | Diagnostic radio d’origine : les annonces et le signal ne sont pas un inventaire de salles et ne donnent aucun droit. |

La CLI ne propose aucune écriture. Le journal de l’application est `%APPDATA%\PersonifyFromPC\log.txt` ; `settings.json` contient des préférences d’affichage, pas un accord de connexion.

## Construire et tester sous Windows

Avec le **SDK .NET 10** :

```powershell
dotnet build PersonifyFromPC.slnx -c Release
dotnet test tests/PersonifyFromPC.Tests -c Release
```

Les tests xUnit remplacent uniquement la radio et les appels WinRT par des doublures : clic et curseur sans association préalable, refus utilisateur/système/périphérique, perte de protection, révocation d’un envoi en attente, authentification volontaire sans rejeu et changement de salle. Ils ne testent ni la pile Bluetooth réelle ni le matériel. Pour les quatre éditions Windows (**x64 / ARM64**, **autonome / légère**) et leurs prérequis, voir [Publication Windows](docs/PUBLICATION.md). Les éditions légères requièrent le **Desktop Runtime .NET 10** de leur architecture.
