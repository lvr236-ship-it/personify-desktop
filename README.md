# PersonifyFromPC 1.4.2

Piloter la lumière, le store et la consigne de température d’un module **my Personify** depuis Windows 10 (2004 ou plus récent) ou Windows 11.

## Choisir une salle ne connecte pas le PC

1. Ouvrir **Choisir une pièce**. Le menu écoute les annonces Personify et présente les salles entendues depuis son ouverture, avec leur nom et leur signal en dBm. Un nom reçu plus tard ou un nouveau signal met la ligne à jour. **Aucune association, aucun cache Windows et aucune saisie d’adresse ne sont nécessaires pour voir les salles.** Fermer le menu (Échap ou clic à l’extérieur) arrête la découverte et efface cette liste.
2. **Cliquer sur la ligne voulue.** Son nom devient immédiatement le titre et le menu se ferme, même si deux lignes portent le même nom, si le nom manque ou si l’inventaire Windows est vide. Aucune vérification d’association, confirmation, connexion ni commande à ce clic. Pour une annonce sans nom, le titre est « Salle sans nom lisible ».
3. Pour changer de salle, cliquer sur le titre puis sur une autre ligne. **Toute sélection, même de la même ligne, libère la liaison précédente**, annule les tentatives et abandonne les commandes différées. Une commande déjà remise à Windows avant le clic ne peut pas être rappelée. Les commandes de lumière, de store et de température restent désactivées jusqu’à ce que l’état indique **Connecté**.
4. **Connecter** est une action distincte, facultative : elle vérifie l’association Windows de cette ligne puis tente la connexion. Un refus laisse le titre et le choix en place et explique ce que le PC a pu vérifier. **Libérer** coupe la liaison ou annule la tentative, sans effacer le choix. L’étoile classe une salle détectée parmi les favoris, sans la sélectionner ni la connecter.

Au prochain lancement, seul le **libellé du dernier choix** est rappelé dans le titre. Il ne désigne pas un endpoint et ne restaure aucune connexion. Pour demander une connexion dans cette nouvelle session, sélectionner une ligne du menu puis cliquer sur **Connecter**.

Une ligne signifie **« annonce reçue »**, pas **« commande autorisée »**. Le menu n’interroge pas les services GATT des salles détectées et ne présente ni ne journalise leurs identifiants radio. Un signal plus fort n’est pas une preuve d’identité ou de position. Une salle sans nom lisible reste visible ; si plusieurs salles ont des noms indistinguables, le signal ne sert pas à les départager.

## Ce qui autorise la connexion

- Pour la **connexion seulement**, le module doit déjà être associé à ce PC avec **chiffrement et authentification** ; l’application n’effectue pas l’appairage. L’inventaire Windows doit identifier un endpoint unique dont le cache contient exactement un service Personify attendu. Les associations insuffisamment protégées et les identités ou libellés ambigus sont écartés.
- À **Connecter**, l’adresse de la ligne doit correspondre exactement à celle d’un seul endpoint admissible et le nom annoncé doit concorder avec son libellé Windows (Unicode et espaces normalisés, casse ignorée). Une annonce sans nom, un nom observé comme modifié ou indistinguable d’une autre ligne, ou une adresse partagée entre lignes empêche la **connexion**, jamais la sélection. Aucun rapprochement par nom seul, signal ou favori.
- Seule la vérification réussie fixe en mémoire **cet endpoint, cette adresse et ce libellé** pour le choix courant. Avant la connexion, chaque reconnexion et chaque commande, le client relit l’inventaire. Il ouvre uniquement l’ID vérifié et contrôle l’ID, l’adresse et l’association de l’appareil effectivement ouvert. Un changement d’identité, une ambiguïté ou une protection insuffisante bloque l’opération, sans rechercher de remplaçant.
- Les services/caractéristiques attendus doivent être uniques. Les lectures d’état et le canal de commande exigent toujours le chiffrement **et** l’authentification GATT. Aucune tentative en clair ; le protocole et le mode d’écriture sans réponse sont inchangés.

**Limites.** Windows authentifie le module, pas sa position dans le bâtiment : il ne peut pas détecter une salle mal nommée ou un module déplacé. Une ligne reste affichée jusqu’à la fermeture du menu, même si le module cesse d’émettre. Un cache de services incomplet, une adresse renouvelée ou un pilote qui ne rapporte pas la protection requise peuvent empêcher la connexion, sans affecter l’affichage des annonces. En cas de doute sur le nom ou l’association, faire vérifier la salle par l’exploitant.

**Lire un refus.** Le diagnostic utilise uniquement l’inventaire local et son cache : association correspondante introuvable, protection requise non confirmée, service attendu absent ou multiple dans le cache, identité divergente ou ambiguë, inventaire indisponible. Une absence du cache ne prouve ni une panne de la salle ni que le cache est périmé. Si Windows ne fournit pas assez d’informations, l’application le dit sans deviner. Aucun scan supplémentaire, essai sur un autre module ni demande de saisie.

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

Les tests du menu injectent des annonces, des associations et des liaisons fictives. Ils couvrent le choix libre, les motifs de refus, la connexion explicite, l’annulation des vérifications et les commandes différées pendant un changement de salle ; aucun scanner ni client radio n’est lancé. Les tests de refus et de protocole restent indépendants de tout appareil. Pour les quatre éditions Windows (**x64 / ARM64**, **autonome / légère**) et leurs prérequis, voir [Publication Windows](docs/PUBLICATION.md). Les éditions légères requièrent le **Desktop Runtime .NET 10** de leur architecture.
