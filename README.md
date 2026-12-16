# PersonifyFromPC 1.4.0

Piloter la lumière, le store et la consigne de température d’un module **my Personify** depuis Windows 10 (2004 ou plus récent) ou Windows 11.

## Choisir une salle

1. **Avant utilisation**, le module de la salle doit déjà être associé à ce PC dans Windows, avec **chiffrement et authentification**. Vérifier avec l’exploitant que son libellé Windows désigne bien cette salle. L’application n’effectue pas l’appairage.
2. Ouvrir Personify. Dans **Choisir une pièce**, cliquer une seule fois sur le nom de la salle. L’adresse de l’association est affichée pour information : **rien à recopier**. L’étoile classe une salle en favori sans la sélectionner. Aucune salle n’est connectée par défaut, même après un redémarrage.
3. Attendre **Connecté**, puis utiliser les commandes. **Libérer** coupe la liaison et arrête les tentatives. Pour reprendre ou changer de salle, choisir à nouveau une ligne du menu.

Le menu présente des **associations Windows**, pas des appareils à proximité : une salle répertoriée peut être hors de portée. Si aucune salle ne convient, **ne pas en choisir une autre**. Faire vérifier l’association et le nom de salle par l’exploitant, puis fermer et rouvrir le menu.

## Ce qui autorise la connexion

- Le menu utilise le **nom et l’identifiant d’endpoint** de l’association BLE Windows et son adresse complète. Le cache système doit déjà répertorier un exemplaire du service Personify attendu pour cet endpoint. Ce contrôle identifie le type de module ; il ne remplace pas l’authentification.
- La liste exclut les associations insuffisamment protégées, les identifiants/adresses en double et les noms vides ou ambigus. Les noms sont normalisés (Unicode, espaces, casse pour la comparaison) ; seuls les libellés lisibles de 80 caractères au plus, en alphabet latin avec chiffres ou ponctuation courante, sont présentés. Les favoris et les anciennes préférences ne fournissent **ni nom, ni cible, ni autorisation**.
- Le clic fixe en mémoire **cet endpoint, cette adresse et ce libellé**. Avant la connexion, chaque reconnexion et chaque commande, le client relit l’inventaire. Il ouvre uniquement l’ID sélectionné et contrôle l’ID, l’adresse et l’association de l’appareil effectivement ouvert. Un changement d’identité, une ambiguïté ou une protection insuffisante bloque l’opération, sans rechercher de remplaçant.
- Les services/caractéristiques attendus doivent être uniques. Les lectures d’état et le canal de commande exigent toujours le chiffrement **et** l’authentification GATT. Aucune tentative en clair ; le protocole et le mode d’écriture sans réponse sont inchangés.

**Limites.** Windows authentifie le module, pas sa position dans le bâtiment : il ne peut pas détecter une salle mal nommée ou un module déplacé. Un cache de services incomplet, une adresse renouvelée ou un pilote qui ne rapporte pas la protection requise empêchent la sélection ou la connexion. L’application n’essaie pas de compenser ces cas par un scan radio.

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

Les tests de sélection, de refus et de protocole utilisent des données en mémoire, sans appareil Bluetooth. Pour les quatre éditions Windows (**x64 / ARM64**, **autonome / légère**) et leurs prérequis, voir [Publication Windows](docs/PUBLICATION.md). Les éditions légères requièrent le **Desktop Runtime .NET 10** de leur architecture.
