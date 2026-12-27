---
name: deliver
description: >
  Livre le travail en cours : vérifications, branche, commits, push et pull
  request au format du dépôt. Use only when the user runs /deliver or explicitly
  asks to commit, push or open a PR.
disable-model-invocation: true
---

# deliver

Comme media_hub, le dépôt avance par **branches thématiques** fusionnées par pull request sur `main`. `/deliver` vaut accord de l'utilisateur pour pousser et ouvrir **cette** PR, pas les suivantes.

## Étapes

0. **Dépôt git ?** Si le dossier n'est pas un dépôt git ou n'a pas de distant, arrête-toi et dis-le : créer le dépôt et le distant GitHub est la décision de l'utilisateur.
1. **Vérifier** : les étapes de `/check`, mais avec **les neuf bancs** dès que la PR touche `src/` (`parity bases jobs corrections enrich demandes boite pages commandes`, l'un après l'autre). Si elle ne touche que la doc, `.claude/` ou `deploy/`, aucun banc. Rapporte les chiffres exacts et ne continue pas si un point bloque : un test ou un banc qui n'a pas pu tourner bloque aussi, rien ne le rattrapera ensuite.
2. **Documentation** : à chaque livraison, vérifie si une doc est à mettre à jour. Relis tout ce que la PR contient (`git diff main`, et les fichiers non suivis de `git status`, que ce diff ne montre pas) et compare-le aux documents concernés :

   | Ce qui change | À vérifier |
   | --- | --- |
   | un réglage `HUB_*`, une commande, un banc, le déploiement | `README.md` |
   | un écart avec le hub Python créé, comblé ou voulu | `docs/PORTAGE.md` |
   | une route ajoutée, retirée, ou dont l'accès ou le résumé change | `docs/schemas/api.md` : le schéma du domaine, les totaux, la date et la version du relevé |
   | une table, une colonne, une migration, une clé de `kv`, les états d'une demande | `docs/schemas/base-de-donnees.md` |
   | les jetons, la connexion, les droits | `docs/schemas/acces.md` |
   | le plan de lecture, les flux, les sous-titres, la progression | `docs/schemas/lecture.md` |
   | la file des tâches, le scan | `docs/schemas/taches.md` |
   | le démarrage, un domaine, un outil ou un service extérieur | `docs/schemas/architecture.md` |
   | une règle de travail, une convention, l'architecture décrite à Claude | `CLAUDE.md` |

   Corrige ce qui est devenu faux ou manque, dans la même PR, sans reformuler le reste. Rapporte le résultat dans tous les cas : les documents mis à jour, ou « aucune doc à changer » avec la raison.
3. **Version** : `HubInfo.Version` est celle de media_hub dont ce serveur reprend le contrat. `/deliver` ne la change pas, sauf si la PR reprend justement une nouvelle version de media_hub. `ApiVersion` ne monte qu'en cas de rupture du contrat, sur décision de l'utilisateur.
4. **Branche** : si on est sur `main`, crée d'abord une branche courte en kebab-case qui nomme le sujet. Jamais de commit direct sur `main`.
5. **Commits** : petits, ordonnés, un sujet chacun. Message **en français**, titre `<Sujet> : <ce qui change>`, puis trois paragraphes :
   - **Pourquoi** : le besoin ou le défaut, tel que l'utilisateur l'a vu ;
   - **Quoi** : ce qui change ;
   - **Preuve** : les tests ajoutés, les totaux de `dotnet test`, les bancs et leurs écarts.
   Termine par la ligne d'attribution demandée par l'environnement.
6. **Ne commite jamais** un secret, une base de données, un cache, `bin/`, `obj/`, `target/`, `.metrics/`, `TestResults/`, un `.tar` d'image, `.claude/settings.local.json` ni un fichier de la médiathèque. Relis `git status` avant `git add` et ajoute les fichiers un par un, pas `git add -A`.
7. **Push** de la branche (`git push -u origin <branche>`), puis **PR** vers `main` avec `gh pr create` : titre dans la même forme que les commits, description qui dit le *pourquoi*, ce qui change pour l'utilisateur, la preuve et les limites connues. Si le travail vient de cartes du backlog Notion, ajoute pour chacune une ligne `Carte Notion : <lien>` : `/merged` s'en sert. Termine par la ligne d'attribution demandée par l'environnement.
8. **CI** : s'il y a des vérifications sur la PR, attends-les (`gh pr checks <numéro> --watch --interval 30`) et rapporte leur état. S'il n'y en a pas, dis que seules les vérifications locales ont tourné.
9. Donne le lien de la PR. Ne fusionne pas : c'est à l'utilisateur de le faire (ensuite, `/merged`).

## Garde-fous

- Pas de `--force`, pas de `--no-verify`, pas de réécriture d'un historique déjà poussé.
- Un écart dans un banc se corrige dans le C#, pas dans le banc, sauf preuve que le banc se trompe.
- Rien ne se modifie ni ne se commite dans `../media_hub`, `../media_library` ou `../media_workshop` : si la PR dépend d'un changement là-bas, dis-le.
- Si une vérification échoue après le push, rapporte l'échec et sa cause (`gh run view --log-failed`) au lieu de pousser un correctif à l'aveugle.
