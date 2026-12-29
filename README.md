# Mangarr pour Jellyfin

Plugin Jellyfin pour rechercher et demander des mangas à [Mangarr](https://github.com/Asion001/mangarr) sans quitter Jellyfin.

- Recherche dans tous les fournisseurs de métadonnées actifs dans Mangarr, dans leur ordre de priorité. Rien n'est à recopier dans le plugin.
- Chaque demande part du compte Mangarr de la personne. Le compte est créé à la première utilisation.
- Résultats aussi dans la recherche de Jellyfin, sous ceux de Seerr si Jellyfin Enhanced les affiche. Avec les boutons de KefinTweaks, ils apparaissent dans **All**, **Books** et **Request**.
- Entrée **Mangas** dans le menu de Jellyfin, sous **Accueil**, ou sous les liens de KefinTweaks (**Games**) s'il est installé, et toujours au-dessus du groupe de Jellyfin Enhanced.
- Sur l'accueil, les rangées de la page Discover de Mangarr choisies par l'administrateur, placées une par une ou depuis Home Screen Sections.
- Suivi de ses demandes : en attente, acceptée, disponible, refusée.
- Progression des téléchargements de ses demandes, si son groupe Mangarr le permet.
- Choix de la bonne série par la personne elle-même quand Mangarr n'en est pas sûr, si son groupe Mangarr le permet.
- Même progression de lecture dans Jellyfin et dans les applications reliées à Mangarr, à la page près.
- L'administrateur choisit qui peut faire des demandes.
- Clés pour lire sur son téléphone avec Paperback, Mihon ou une autre application compatible Komga.
- En option, connexion à Mangarr avec son compte Jellyfin.

## Prérequis

- Jellyfin 12.4
- Mangarr 1.1.2 ou compatible, joignable depuis le serveur Jellyfin (une adresse locale en HTTP suffit)
- Le plugin [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation), qui permet d'ajouter la page à l'interface web

La page s'affiche dans le navigateur et dans les applications qui intègrent l'interface web de Jellyfin. Les applications natives (Swiftfin, Android TV, Roku) ne l'affichent pas.

## Installation

1. Dans le tableau de bord de Jellyfin, ouvre la gestion des dépôts de plugins et ajoute cette adresse :

   ```
   https://github.com/TristanBaron/mangarr-jellyfin-plugin/releases/latest/download/manifest.json
   ```

2. Installe **Mangarr** depuis le catalogue, puis redémarre Jellyfin.
3. Ouvre **Tableau de bord → Mangarr** et indique l'adresse et la clé API de Mangarr.
4. Choisis le groupe des nouveaux comptes et les utilisateurs autorisés, puis enregistre.
5. Recharge Jellyfin : **Mangas** apparaît dans le menu. Avec la disposition moderne de Jellyfin, qui n'a pas de menu sur grand écran, c'est un bouton en forme de livre en haut de la page.

Pour une installation à la main, décompresse l'archive d'une [version publiée](https://github.com/TristanBaron/mangarr-jellyfin-plugin/releases) dans un dossier `Mangarr_<version>` du dossier `plugins`. Le compte système de Jellyfin doit pouvoir y lire et écrire.

Pour valider automatiquement les demandes de quelqu'un, place son compte dans un groupe Mangarr qui le permet.

## Page d'accueil

Trois rangées sont proposées : mangas populaires, recommandés ou mis à jour récemment. Chacune a sa propre place, indépendante des autres.

- **Avec Home Screen Sections** : ouvre ses réglages, active et place les rangées de mangas, puis enregistre. Tout se règle ensuite là-bas. Les personnes qui ont déjà personnalisé leur accueil doivent cocher elles-mêmes les nouvelles rangées.
- **Sans lui** (accueil d'origine ou KefinTweaks) : dans **Tableau de bord → Mangarr**, partie 4, coche les rangées et donne un numéro d'ordre à chacune. Elle se range parmi les numéros des autres sections. L'accueil d'origine n'en a pas : 3 veut alors dire « après la troisième section ».

À savoir :

- Les mangas populaires viennent des sources de Mangarr, sans fiche complète. Au clic, le plugin retrouve la fiche par le titre exact et l'ouvre ; si plusieurs mangas ou aucun ne correspondent, il ouvre la recherche.
- Les couvertures passent par Jellyfin : Mangarr n'a pas besoin d'être joignable depuis l'extérieur.
- Afficher l'accueil avec une rangée active compte comme une première utilisation et crée le compte Mangarr de la personne.

## Confirmer une série

Quand aucune source ne ressemble assez au titre demandé, Mangarr laisse la demande en attente. Les personnes qui en ont le droit voient alors **Choisir la série** dans **Mes demandes** : elles comparent les propositions des sources, cherchent un autre titre au besoin, puis confirment. Mangarr ajoute la série et lance le téléchargement.

- Il faut le droit *Handle requests* ou *Add titles* dans le groupe Mangarr de la personne. Pour les autres, rien ne change.
- Dans Jellyfin, chacun ne confirme que ses propres demandes. Mais dans Mangarr, *Handle requests* permet de gérer celles de tout le monde, et *Add titles* d'ajouter des séries sans demande.
- Le bouton apparaît quand l'ajout automatique a échoué, ou trois minutes après la demande.

## Suivre les téléchargements

**Mes demandes** affiche une barre de progression tant que des chapitres d'une série demandée sont dans la file de Mangarr : chapitres déjà rangés, chapitre et page en cours, attente, pause et échecs. L'affichage se met à jour tout seul.

- Il faut le droit *See downloads and processing* dans le groupe Mangarr de la personne. Pour les autres, rien ne change.
- Si plusieurs langues ont été choisies en confirmant une série, seule celle que Mangarr a liée à la demande est suivie.

## Lire sur son téléphone

L'onglet **Applications** de la page Mangas crée une clé par appareil et affiche l'adresse à recopier. Dans Mangarr, il faut d'abord ouvrir **Settings → Reading apps**, autoriser les applications Komga et renseigner l'adresse qu'elles doivent utiliser.

## Synchroniser la lecture

Une page tournée dans Jellyfin arrive dans Mangarr, donc dans les applications Komga qui y sont reliées, et inversement, en quelques secondes. **Reprendre** ouvre le chapitre à la bonne page des deux côtés. L'option est active par défaut et se coupe dans **Tableau de bord → Mangarr**, partie 5.

- La bibliothèque de livres de Jellyfin doit afficher les fichiers rangés par Mangarr. L'emplacement du dossier peut être différent sur chaque serveur, mais pas les noms des dossiers et des fichiers. Les autres livres ne sont pas touchés.
- Si deux séries portent les mêmes noms de dossier et de fichiers dans deux dossiers racines de Mangarr, ces derniers doivent avoir le même nom sur les deux serveurs. Sinon, ces fichiers ne sont pas synchronisés.
- Seuls les fichiers CBZ sont suivis, pour les utilisateurs autorisés qui ont déjà un compte Mangarr. Lire dans Jellyfin n'en crée pas.
- Un compte créé par le plugin reçoit d'abord ce que la personne a déjà lu dans Jellyfin. Pour un compte existant, l'état connu de Mangarr remplace celui de Jellyfin : un chapitre marqué lu seulement dans Jellyfin redevient non lu.
- Ensuite, la lecture la plus récente l'emporte. Un chapitre terminé le reste, sauf si la personne le marque non lu.
- Si Mangarr ne répond pas ou refuse le compte, les pages lues dans Jellyfin sont envoyées dès que tout est rétabli, tant que Jellyfin n'a pas redémarré entre-temps.

## Se connecter à Mangarr avec Jellyfin

Dans **Tableau de bord → Mangarr**, partie 6, indique les deux adresses puis choisis **Activer**. Le plugin règle Mangarr tout seul et sa page de connexion propose alors « Se connecter avec Jellyfin ».

- L'adresse de Jellyfin doit être celle que les gens ouvrent dans leur navigateur, et le serveur Mangarr doit pouvoir la joindre.
- Seuls les utilisateurs autorisés dans le plugin peuvent se connecter ainsi, avec leur compte Mangarr lié.
- Si une autre connexion externe est déjà active dans Mangarr, elle n'est pas remplacée.
- Avant de désinstaller le plugin, choisis **Désactiver** pour retirer le bouton de Mangarr.

## Comptes et sécurité

- Le navigateur ne parle qu'à Jellyfin. La clé API et les mots de passe techniques restent sur le serveur, dans `data/mangarr/accounts.json`. Ce fichier n'est pas chiffré : protège-le comme une sauvegarde de Jellyfin.
- Si un compte Mangarr du même nom existe déjà, il n'est jamais lié tout seul. L'administrateur choisit dans les réglages de le lier (son mot de passe est alors remplacé) ou de créer un compte séparé. Un administrateur de Mangarr ne peut pas être lié.
- La connexion par mot de passe (*Keep password sign-in for everyone*) doit rester active dans Mangarr.
- « Se connecter avec Jellyfin » suit OpenID Connect, avec un code à usage unique valable une minute, PKCE et une seule adresse de retour autorisée. Le mot de passe Jellyfin n'est jamais transmis à Mangarr.

## Développement

Il faut le SDK .NET 10.

```powershell
dotnet test
./package.ps1
```

`package.ps1` crée l'archive dans `dist`.

Pour publier une version, change son numéro dans `Directory.Build.props`, enregistre le commit, puis pousse un tag annoté du même numéro. GitHub lance les tests, crée l'archive et met à jour le catalogue de Jellyfin. Le message du tag sert de notes de version.

```powershell
git tag -a v0.8.0.0 -m "Place each home manga section on its own and open popular mangas directly"
git push origin main v0.8.0.0
```

## Versions

| Version | Contenu |
|---|---|
| 0.1 | Page Mangas : recherche, demandes, suivi |
| 0.2 | Connexion à Mangarr avec Jellyfin, clé de lecture pour Paperback |
| 0.3 | Mangas dans la recherche de Jellyfin |
| 0.4 | Entrée dans le menu, mangas sur la page d'accueil |
| 0.5 | Choix de la bonne série quand Mangarr n'en est pas sûr |
| 0.6 | Progression des téléchargements, entrée du menu sous Accueil |
| 0.7 | Progression de lecture synchronisée entre Jellyfin et Mangarr |
| 0.8 | Place de chaque rangée de l'accueil, compatible avec Home Screen Sections, ouverture directe des mangas populaires |
| 1.0 | Version stable |

## Licence

[GPL-3.0](LICENSE)
