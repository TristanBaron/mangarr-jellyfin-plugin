# Mangarr pour Jellyfin

Plugin Jellyfin pour rechercher et demander des mangas à [Mangarr](https://github.com/Asion001/mangarr) sans quitter Jellyfin.

- Recherche dans tous les fournisseurs de métadonnées actifs dans Mangarr, dans leur ordre de priorité. Rien n'est à recopier dans le plugin.
- Chaque demande part du compte Mangarr de la personne. Le compte est créé à la première utilisation.
- Suivi de ses demandes : en attente, acceptée, disponible, refusée.
- L'administrateur choisit qui peut faire des demandes.

## Prérequis

- Jellyfin 12.4
- Mangarr 1.1.2 ou compatible, joignable depuis le serveur Jellyfin (une adresse locale en HTTP suffit)
- Le plugin [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation), qui permet d'ajouter la page à l'interface web

La page s'affiche dans le navigateur et dans les applications qui intègrent l'interface web de Jellyfin. Les applications natives (Swiftfin, Android TV, Roku) ne l'affichent pas.

## Installation

1. Décompresse `mangarr_0.1.2.0.zip` dans un dossier `Mangarr_0.1.2.0`, à placer dans le dossier `plugins` de Jellyfin.
2. Vérifie que le compte système de Jellyfin peut lire et écrire dans ce dossier, puis redémarre Jellyfin.
3. Ouvre **Tableau de bord → Mangarr** et indique l'adresse et la clé API de Mangarr.
4. Choisis le groupe des nouveaux comptes et les utilisateurs autorisés, puis enregistre.
5. Recharge Jellyfin : un bouton en forme de livre apparaît en haut de la page.

Pour valider automatiquement les demandes de quelqu'un, place son compte dans un groupe Mangarr qui le permet.

## Comptes et sécurité

- Le navigateur ne parle qu'à Jellyfin. La clé API et les mots de passe techniques restent sur le serveur, dans `data/mangarr/accounts.json`. Ce fichier n'est pas chiffré : protège-le comme une sauvegarde de Jellyfin.
- Si un compte Mangarr du même nom existe déjà, il n'est jamais lié tout seul. L'administrateur choisit dans les réglages de le lier (son mot de passe est alors remplacé) ou de créer un compte séparé. Un administrateur de Mangarr ne peut pas être lié.
- La connexion par mot de passe doit rester active dans Mangarr.

## Développement

Il faut le SDK .NET 10.

```powershell
dotnet test
./package.ps1
```

`package.ps1` crée l'archive dans `dist`.

## Versions

| Version | Contenu |
|---|---|
| 0.1 | Page Mangas : recherche, demandes, suivi |
| 0.2 | Connexion à Mangarr avec Jellyfin, clé de lecture pour Paperback |
| 0.3 | Mangas dans la recherche de Jellyfin |
| 1.0 | Version stable |
