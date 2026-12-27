namespace MediaHub.Cli;

/// <summary>L'aide de chaque commande (`-h`, `--help`), sur 80 colonnes : le texte du hub Python, au nom du programme près.</summary>
public static class HelpTexts
{
    private static readonly Dictionary<string, string> Texts = new()
    {
        ["user"] = """
            usage: media-hub-api user [-h] {list,add,passwd,rm,rights} ...

            Gère les comptes de media_hub.

            positional arguments:
              {list,add,passwd,rm,rights}
                list                liste les comptes
                add                 crée un compte
                passwd              change le mot de passe d'un compte
                rm                  supprime un compte, sa progression et ses playlists
                rights              montre, ou change avec --set, ce qu'un compte voit,
                                    lit et télécharge par bibliothèque

            options:
              -h, --help            show this help message and exit
            """,
        ["user list"] = """
            usage: media-hub-api user list [-h]

            options:
              -h, --help  show this help message and exit
            """,
        ["user add"] = """
            usage: media-hub-api user add [-h] [--admin] name

            positional arguments:
              name        nom du compte

            options:
              -h, --help  show this help message and exit
              --admin     en fait un administrateur (le premier compte l'est toujours)
            """,
        ["user passwd"] = """
            usage: media-hub-api user passwd [-h] name

            positional arguments:
              name

            options:
              -h, --help  show this help message and exit
            """,
        ["user rm"] = """
            usage: media-hub-api user rm [-h] name

            positional arguments:
              name

            options:
              -h, --help  show this help message and exit
            """,
        ["user rights"] = """
            usage: media-hub-api user rights [-h] [--set BIBLIOTHEQUE=DROITS] name

            positional arguments:
              name

            options:
              -h, --help            show this help message and exit
              --set BIBLIOTHEQUE=DROITS
                                    all (voir, lire, télécharger), play (voir et lire,
                                    sans télécharger), view (voir seulement) ou none
                                    (rien) ; peut se répéter
            """,
        ["backup"] = """
            usage: media-hub-api backup [-h] [archive]

            Sauvegarde les données propres au hub (base, sagas, affiches choisies, photos
            d'artistes), sans les médias ni les caches. Le serveur peut tourner pendant ce
            temps.

            positional arguments:
              archive     fichier .zip à écrire (par défaut : HUB_DATA/sauvegardes/<nom
                          daté>)

            options:
              -h, --help  show this help message and exit
            """,
        ["restore"] = """
            usage: media-hub-api restore [-h] [--replace] archive

            Restaure une sauvegarde de `media-hub-api backup` ou de Gestion. Serveur
            arrêté.

            positional arguments:
              archive     le fichier .zip de la sauvegarde

            options:
              -h, --help  show this help message and exit
              --replace   remplace une installation existante (mise de côté dans
                          HUB_DATA/avant-restauration-<date>/, rien n'est effacé)
            """,
        ["recommend"] = """
            usage: media-hub-api recommend [-h] [--limit N] [--day AAAA-MM-JJ] name

            Montre les rayons « Parce que tu as aimé » d'un compte tels que l'accueil les
            calcule, chaque carte avec son score et ce qui le compose, pour régler les
            poids en tête de hub/recommend.py. Lecture seule ; le serveur peut tourner.

            positional arguments:
              name              nom du compte

            options:
              -h, --help        show this help message and exit
              --limit N         cartes montrées par rayon (par défaut : toutes)
              --day AAAA-MM-JJ  le jour qui ordonne les ancres (par défaut : aujourd'hui)
            """
    };

    /// <summary>L'aide de cette commande (« backup », « user add »), ou null si elle n'existe pas.</summary>
    public static string? Of(string command) => Texts.GetValueOrDefault(command)?.ReplaceLineEndings();
}
