# Protocole BLE du module my Personify

Note technique pour maintenir l'appli. Toutes les valeurs ci-dessous ont été vérifiées sur un module réel.

## Identification

- UUID de service se terminant par `00137e5a8eef`, et/ou manufacturer ID BLE `0x0346`.
- Le nom de la pièce est le nom publicitaire BLE (GAP), lisible directement au scan.
- Adresses BLE de type *Random* : le type vu au scan est réutilisé à la connexion.
- **Une seule connexion à la fois** : si l'app mobile est connectée, le PC est refusé, et inversement.

## Cartographie GATT

```
Service 00000000-0000-0000-0000-00137e5a8eef
  └─ 00000004   [WRITE sans réponse]  canal unique des commandes

Service 00010000-0000-0000-0000-00137e5a8eef
  └─ 00010001 à 00010004   [READ]  configuration / groupes (non utilisé)

Service 00020000-0000-0000-0000-00137e5a8eef   [READ + NOTIFY]
  ├─ 00020001  (~82 octets)   tableau température
  ├─ 00020002  (104 octets)   tableau lumière
  └─ 00020003  (144 octets)   tableau stores
```

Les tableaux `0002000X` contiennent des **float32 little-endian** à offsets fixes. Les notifications n'ont jamais été observées : l'appli relit par **polling** (toutes les 3 s).

Sous Windows, ouvrir explicitement le service (`OpenAsync(SharedReadAndWrite)`) avant de lire ses caractéristiques ; `SharingViolation` signifie qu'un autre processus local tient le module. **Aucun appairage n'est nécessaire, et le module ne sait pas faire d'appairage authentifié** : exiger `EncryptionAndAuthentication` rend toute commande impossible.

## Commandes

Une commande = **8 octets** écrits sans réponse sur `00000004` :

```
octets 0-1 : uint16 LE   ID de tableau
octets 2-3 : uint16 LE   offset (position en octets dans le tableau de lecture)
octets 4-7 : float32 LE  valeur
```

L'offset est littéralement la position de la valeur dans le tableau relu : écrire à (tableau, offset) modifie ce qu'on relit au même offset.

| Fonction | ID tableau | Offset | Lecture | Valeurs |
|---|---|---|---|---|
| Lumière — intensité globale | `513` (0x0201) | `0` | `00020002` | 0 à 100 % |
| Store — position | `514` (0x0202) | `0` | `00020003` | 0 = remonté, 100 = descendu |
| Store — lamelles (non utilisé) | `514` (0x0202) | `8` | `00020003` | — |
| Température — consigne relative | `512` (0x0200) | `14` | `00020001` | écart, ex. −1 ou +1,5 |

Une valeur relue peut être **NaN** quand la fonction n'est pas configurée : l'appli affiche alors « n/a ».

## Mode Auto

Il n'y a pas de drapeau séparé : la consigne vaut soit un nombre (**manuel**), soit **NaN** (**Auto**, le module régule seul).

| Action | Trame (hex) |
|---|---|
| Lumière → Auto | `01 02 00 00 00 00 C0 FF` |
| Température → Auto | `00 02 0E 00 00 00 C5 7F` |
| Retour en manuel | écrire une valeur numérique (curseur, − / +) |

- `00 00 C0 FF` est le NaN standard de .NET (`0xFFC00000`) ; `00 00 C5 7F` (`0x7FC50000`) est le NaN utilisé par l'app mobile pour la température. Les deux sont des NaN pour le module.
- Auto ⇔ la consigne relue est NaN. La valeur réellement appliquée se lit dans le registre de retour : offset `4` de `00020002` pour la lumière, offset `45` de `00020001` pour la température.
- Une priorité locale (interrupteur mural, détection de présence) peut encore s'appliquer.

## Pistes non explorées

Mode Auto du store, contrôle par sous-groupe (service `00010000`), ventilation, CVC, CO2, scènes.
