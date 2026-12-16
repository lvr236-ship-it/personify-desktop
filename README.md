# PersonifyFromPC 1.4.3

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
- **Commandes uniquement.** Après les lectures accordées, l’application interroge Windows directement sur **l’endpoint ouvert**. Il faut une association avec chiffrement **et** authentification pour ce même ID, ainsi que l’unique caractéristique de commande attendue, compatible avec l’écriture sans réponse et configurée avec `EncryptionAndAuthenticationRequired`. Ni l’annonce, ni ses UUID, ni une préférence ne remplacent cette preuve. Aucune écriture d’essai, aucun PIN ni consentement automatique.
- Avant **chaque** remise de trame (Auto compris), le client redemande l’association ciblée à Windows puis revérifie l’identité, la connexion, les propriétés du canal et l’absence de révocation. Une liaison sans preuve suffisante reste en lecture seule ; un refus du canal n’est pas suivi d’un essai non protégé. Un refus explicite lors d’une écriture interrompt la session.

**Que faire en lecture seule ?** Si vous êtes autorisé à piloter le module et qu’il prend en charge l’appairage authentifié, utilisez le parcours officiel de Windows et de l’équipement. Cliquez ensuite sur **Libérer**, puis resélectionnez la même salle. L’application n’effectue aucun appairage elle-même. Si Windows ou le module ne confirme pas la protection requise, le pilotage reste indisponible.

**Limites.** Une annonce n’authentifie pas une salle physique. L’application ne peut pas déduire qu’un module a été déplacé, qu’une pièce est mal nommée ou qu’un opérateur a choisi le bon libellé. Une adresse renouvelée ou un ID différent n’est jamais retrouvé par nom ou par signal : il faut une nouvelle sélection explicite. Les sources 1.2.1 montrent le parcours d’ouverture et les trames, mais ne garantissent ni le niveau d’appairage rapporté par un pilote ni l’acceptation d’une commande par un module donné.

## Commandes et états

Les valeurs sont relues toutes les trois secondes. La température est un écart relatif (pas de 0,5 °C, entre −3 et +3 °C), pas une température absolue. **Auto** rend la main au module pour la lumière ou la température. Une commande envoyée sans réponse ne garantit pas un mouvement physique ; la régulation locale peut garder la priorité.

Le module n’accepte qu’une connexion à la fois. Si un téléphone l’occupe ou si la liaison tombe, l’application peut retenter **la même salle** avec des délais de 2 à 30 secondes. Un refus de sécurité n’entraîne pas de nouvelle tentative automatique.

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

Les tests injectent les annonces et remplacent les appels WinRT par un faux périphérique : clic → ouverture typée → lectures → décision de commande, accès refusé, lecture seule, écriture protégée, révocation et changement de salle. Ils ne testent ni la pile Bluetooth réelle ni le matériel. Pour les quatre éditions Windows (**x64 / ARM64**, **autonome / légère**) et leurs prérequis, voir [Publication Windows](docs/PUBLICATION.md). Les éditions légères requièrent le **Desktop Runtime .NET 10** de leur architecture.
