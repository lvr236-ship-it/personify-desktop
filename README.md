# PersonifyFromPC 1.4.1

Piloter la lumière, le store et la consigne de température d’un module **my Personify** depuis Windows 10 (2004 ou plus récent) ou Windows 11.

## Choisir une salle

1. Ouvrir **Choisir une pièce**. Le menu écoute les annonces Personify et présente les salles entendues depuis son ouverture, avec leur nom et leur signal en dBm. Un nom reçu plus tard ou un nouveau signal met la ligne à jour. **Aucune association, aucun cache Windows et aucune saisie d’adresse ne sont nécessaires pour voir les salles.** Fermer le menu (Échap ou clic à l’extérieur) arrête la découverte et efface cette liste.
2. **Cliquer une fois sur la salle voulue**. Ce clic vérifie séparément son association Windows ; si elle est admissible, la connexion démarre sans seconde confirmation. Attendre **Connecté** avant d’utiliser les commandes. Si la vérification échoue, le menu reste ouvert, indique pourquoi et ne change pas la connexion en cours.
3. Pour changer de salle, rouvrir le menu et cliquer sur la nouvelle salle. **Libérer** coupe la liaison et arrête les tentatives. Rien n’est sélectionné au démarrage. L’étoile ne connecte pas : elle classe la salle parmi les favoris lorsqu’elle est détectée. Seule cette action mémorise une préférence, pas le signal ni le nom annoncé.

Une ligne signifie **« annonce reçue »**, pas **« commande autorisée »**. Le menu n’interroge pas les services GATT des salles détectées et ne présente ni ne journalise leurs identifiants radio. Un signal plus fort n’est pas une preuve d’identité ou de position. Une salle sans nom lisible reste visible ; si plusieurs salles ont des noms indistinguables, le signal ne sert pas à les départager.

## Ce qui autorise la connexion

- Pour la **connexion seulement**, le module doit déjà être associé à ce PC avec **chiffrement et authentification** ; l’application n’effectue pas l’appairage. L’inventaire Windows doit identifier un endpoint unique dont le cache contient exactement un service Personify attendu. Les associations insuffisamment protégées et les identités ou libellés ambigus sont écartés.
- Au clic, l’adresse de la ligne doit correspondre exactement à celle d’un seul endpoint de cet inventaire et le nom annoncé doit concorder avec son libellé Windows (Unicode et espaces normalisés, casse ignorée). Un nom absent, modifié pendant la vérification ou indistinguable de celui d’une autre ligne, ou une adresse partagée par plusieurs lignes, empêche la sélection. Aucun rapprochement par nom seul, par signal ou par favori. Un inventaire vide ou indisponible ne retire pas les salles de l’affichage.
- Le clic fixe en mémoire **cet endpoint, cette adresse et ce libellé**. Avant la connexion, chaque reconnexion et chaque commande, le client relit l’inventaire. Il ouvre uniquement l’ID sélectionné et contrôle l’ID, l’adresse et l’association de l’appareil effectivement ouvert. Un changement d’identité, une ambiguïté ou une protection insuffisante bloque l’opération, sans rechercher de remplaçant.
- Les services/caractéristiques attendus doivent être uniques. Les lectures d’état et le canal de commande exigent toujours le chiffrement **et** l’authentification GATT. Aucune tentative en clair ; le protocole et le mode d’écriture sans réponse sont inchangés.

**Limites.** Windows authentifie le module, pas sa position dans le bâtiment : il ne peut pas détecter une salle mal nommée ou un module déplacé. Une ligne reste affichée jusqu’à la fermeture du menu, même si le module cesse d’émettre. Un cache de services incomplet, une adresse renouvelée ou un pilote qui ne rapporte pas la protection requise peuvent empêcher la connexion, sans affecter l’affichage des annonces. En cas de doute sur le nom ou l’association, faire vérifier la salle par l’exploitant.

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

Les tests du menu injectent des annonces fictives et un inventaire en mémoire (vide, en erreur ou approuvé) ; aucun scanner ni client radio n’est lancé. Les tests de refus et de protocole restent indépendants de tout appareil. Pour les quatre éditions Windows (**x64 / ARM64**, **autonome / légère**) et leurs prérequis, voir [Publication Windows](docs/PUBLICATION.md). Les éditions légères requièrent le **Desktop Runtime .NET 10** de leur architecture.
