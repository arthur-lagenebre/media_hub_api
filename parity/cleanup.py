"""Effacer le dossier temporaire d'un banc à la fin."""
import os, shutil


def remove_tree(root):
    """La médiathèque factice met un Thumbs.db en lecture seule : sous Windows, rmtree ne l'efface qu'une fois ce réglage levé. Un fichier encore ouvert reste, sans faire échouer le banc."""
    def retry(function, path, error):
        if isinstance(error, PermissionError):
            try:
                os.chmod(path, 0o666)
                function(path)
            except OSError:
                pass

    shutil.rmtree(root, onexc=retry)
