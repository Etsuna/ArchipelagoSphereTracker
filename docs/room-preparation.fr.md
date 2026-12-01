# Préparer une room Archipelago

Disponible uniquement en **Archipelago Mode**. La préparation rassemble les inscriptions, YAML et disponibilités avant génération.

## Créer et participer

Depuis le salon souhaité, lancer `/organize-room` et choisir un nom. La limite est automatiquement fixée à 200 joueurs et 200 slots, sans champ de capacité à remplir. La création exige les permissions de gestion reconnues par AST. Le bouton correspondant de `/ast` et le formulaire du portail d’administration sont également disponibles.

Choisir un salon textuel existant dans la liste. AST y publie le tableau et ses boutons. Les inscriptions et les YAML se gèrent dans ce salon, et les accès se règlent dans Discord.

Choisir ensuite où installer le suivi après la génération. Il peut utiliser le salon de préparation ou un fil de ce salon. Ce fil reprend la visibilité du salon parent.

1. Cliquer **S’inscrire**.
2. Déposer ses YAML dans ce même salon via `/send-yaml file:…`, `/ast file:…`, `/organize-room fichier:…` (option `file` en anglais), ou le portail. Les commandes et le portail utilisent la même préparation.
3. Attendre la validation Archipelago. Cliquer **Prêt** permet de confirmer sa disponibilité, sans être obligatoire pour participer à la génération.

Un changement ou retrait de fichier remet son propriétaire à **Pas prêt**. Chaque joueur ne peut télécharger, remplacer ou supprimer que ses propres YAML. Le tableau expose les slots, jeux et statuts, sans publier le contenu des YAML ou les diagnostics personnels des autres joueurs.

Pour un envoi groupé, sélectionner plusieurs `.yaml`/`.yml` dans le sélecteur de la page, ou envoyer un ZIP avec `/send-yaml file:…`, `/ast file:…` ou `/organize-room fichier:…`. Dans une préparation, le ZIP importe les fichiers sans lancer de génération. Il peut contenir des sous-dossiers sûrs : les noms de fichiers sont conservés sans le chemin. Les noms en double et les fichiers autres que YAML sont refusés. Limites : 20 fichiers par lot et 16 Mio pour le ZIP et son contenu, toujours 1 Mio par YAML. Le lot est vérifié avant toute écriture : un nom, format ou quota invalide ne modifie aucun fichier existant. Chaque YAML accepté est ensuite validé séparément par Archipelago, avec son propre résultat.

Limites : 1 Mio UTF-8 et 20 documents par fichier, 20 fichiers par joueur, 200 slots et 16 Mio de YAML par préparation. Les noms avec variables ou pondérations sont résolus à la génération.

## Choisir ses filtres de notifications

Après validation des YAML, la page de préparation affiche **Filtres de notifications** sous les fichiers du joueur connecté. Chaque jeu validé dispose d’un choix et d’un bouton **Enregistrer le filtre**. Les catégories choisies ne déclencheront pas de mention ; **Aucun** ne filtre aucune catégorie. Un YAML avec plusieurs jeux possibles propose un filtre pour chacun de ces jeux.

Ces réglages sont personnels : même un organisateur ne peut pas modifier ceux d’un autre joueur. Ils persistent après redémarrage, sans remettre le joueur à « Pas prêt », et sont appliqués aux alias créés automatiquement après l’hébergement et le rattachement au suivi. Si plusieurs de vos YAML utilisent le même jeu, ils partagent ce réglage dans la préparation.

Pour un alias déjà enregistré, ouvrir **Vos alias → Filtres de notifications** sur le portail personnel, choisir le filtre et l’enregistrer. L’association, les récaps et les objets déjà reçus sont conservés. Une relance du rattachement automatique ne remplace pas un filtre modifié ensuite par le joueur.

Le **Récap en cours** du portail personnel propose aussi un filtre d’affichage indépendant : cases par catégorie d’objet, recherche par nom et bouton **Tout afficher**. Les choix sont mémorisés pour ce joueur et cette room dans le navigateur. Les objets masqués restent conservés ; ce filtre ne modifie ni les mentions Discord ni les filtres des alias.

## Relancer les joueurs

La fermeture des inscriptions relance automatiquement les inscrits non prêts. Les statuts restent visibles dans le tableau ; aucun message supplémentaire n’est envoyé lorsque tout le monde est prêt.

L’organisateur et les gestionnaires autorisés par AST disposent du bouton **Relancer les non-prêts**, sur Discord et sur le portail, ainsi que de l’action correspondante de `/organize-room`.

La relance mentionne tous les inscrits qui ne sont pas prêts. Ceux qui n’ont pas encore envoyé de YAML sont invités à déposer leurs fichiers ou à prévenir l’organisateur s’ils ne souhaitent plus participer. Ceux qui ont déjà déposé des YAML reçoivent une demande de confirmation de leurs réglages et de leur disponibilité. Aucun rôle ni `@everyone` n’est mentionné. Un délai de cinq minutes entre deux relances est conservé en DB, y compris après redémarrage. Un échec ou un envoi partiel garde ce délai pour éviter les répétitions.

## Générer et récupérer le ZIP

### Programmer la génération

La programmation se gère dans le portail web. Utilisez le calendrier pour choisir
le jour, puis les heures et minutes dans **le fuseau horaire de votre ordinateur**.
Le champ est compact et le bouton **Valider** se trouve à côté. Le fuseau et
l’heure locale sont affichés sous le formulaire et repris dans la confirmation.
L’échéance est convertie et enregistrée en UTC : tous les participants visent
le même instant, chacun avec son affichage local. Les échéances existantes
conservent leur instant de génération. L’échéance doit être future et située
dans les 30 prochains jours. Une heure inexistante lors du passage à l’heure
d’été est refusée ; la confirmation précise le décalage UTC de l’heure retenue.

Le WebHost est obligatoire pour les nouvelles préparations ; **https://archipelago.gg**
est proposé par défaut. Un autre WebHost compatible peut être renseigné.
Après la création, enregistrez votre identifiant de session puis programmez
la génération depuis la page de préparation. Le bouton **Désactiver le timer**
permet de revenir à une génération manuelle.

Depuis Discord, le bouton du portail permet d’accéder à cette page. Le tableau
Discord affiche l’échéance dans le fuseau de chaque participant et le compte à
rebours. Les timers enregistrés avant ce changement conservent leur échéance.

Le bot publie un message dans le salon quand une date limite est fixée ou modifiée,
avec l’heure UTC, l’heure locale Discord et le compte à rebours. Réenregistrer la
même échéance ne publie pas de nouvelle annonce.

Le timer est vérifié toutes les **10 secondes**, sans attendre le rafraîchissement
du portail. À l’échéance, les inscriptions encore ouvertes sont fermées et les
YAML validés sont figés dans la même transaction, quel que soit le statut prêt.
La validation puis la génération démarrent automatiquement, même si l’annonce
Discord est lente ou échoue. Les inscriptions déjà fermées restent fermées.

Le bot relance les participants incomplets **24 h, 6 h et 1 h** avant l’échéance,
en mentionnant uniquement les personnes concernées. Les seuils déjà dépassés lors
de la programmation ne sont pas envoyés immédiatement. Après une interruption,
seul le rappel pertinent le plus proche est envoyé, sans rafale de rappels anciens.
Le délai de cinq minutes des relances manuelles est partagé avec les rappels automatiques.

À l’échéance, les modifications des participants sont bloquées. Le bot retient
tous les participants ayant **au moins un YAML valide**, qu’ils soient prêts ou non.
Pour une personne ayant plusieurs fichiers, seuls ses YAML déjà validés sont inclus ;
ses fichiers invalides ou encore non validés sont supprimés de la préparation.
Un participant sans fichier ou sans aucun YAML valide est exclu de cette génération.
Son inscription n’est pas effacée. Les YAML valides restent disponibles pour une
nouvelle tentative si la validation de l’ensemble ou la génération échoue.
Le bot annonce le nombre de participants retenus et exclus, reteste l’ensemble,
puis génère et transmet le ZIP selon le parcours habituel.

S’il ne reste aucun participant éligible, aucune génération vide n’est lancée :
la préparation est fermée et un message explique la situation. En cas d’erreur
de génération, les données sont conservées. Il faut corriger puis générer
manuellement ou programmer une nouvelle échéance ; les échecs ne tournent pas en boucle.

Après le démarrage du bot, les échéances sont contrôlées toutes les 10 secondes,
y compris pendant une déconnexion Discord temporaire. Une
échéance non encore déclenchée survit à un redémarrage et sera traitée au retour
du bot si elle est dépassée. Une génération déjà lancée puis interrompue reste
à reprendre manuellement. Une génération manuelle consomme le timer actif pour
éviter un second lancement automatique.

Les gestionnaires reconnus par les droits Discord/AST existants (dont les rôles
délégués configurés dans AST) peuvent gérer la préparation même s’ils ne l’ont
pas créée : fermeture, réouverture, timer, relance, test, génération, annulation,
invitation et nouvelle tentative de transmission. Ils doivent avoir accès au
salon et aux outils Archipelago. Ils n’obtiennent pas le droit de télécharger,
modifier ou supprimer les YAML personnels des autres joueurs.

Le schéma additif `PreparationSchedules` est créé au démarrage, sans modifier les
préparations existantes ni activer de timer par défaut.

### Génération manuelle

**Fermer les inscriptions** bloque seulement les nouveaux inscrits ; les participants peuvent encore corriger leurs fichiers. **Tester les YAML** teste l’ensemble sans ZIP et sans exiger que tous soient prêts.

**Générer** applique la même sélection que le timer : tous les YAML validés sont retenus, même sans statut prêt. Les fichiers non validés sont supprimés et les personnes sans YAML valide sont exclues de cette génération. Il faut au moins un YAML valide pour lancer le processus. AST fige les fichiers, bloque les modifications, reteste l’ensemble puis génère le ZIP. Chaque processus est limité à 30 minutes. Les validations et générations de ce parcours sont exécutées une à la fois. Un échec de génération conserve la préparation pour permettre sa correction.

Après réussite :

- Si Discord accepte la pièce jointe, AST envoie le ZIP dans le salon, puis supprime les données et fichiers de préparation.
- Si la pièce jointe ne peut pas être envoyée, AST publie un bouton de téléchargement valable **24 heures**, puis supprime les données et fichiers de préparation. Seule une copie temporaire du ZIP subsiste, sans inscription, YAML ou historique de préparation en DB. Le lien donne accès à l’archive à toute personne qui le possède, comme la pièce jointe accessible depuis le salon.
- Si le ZIP et le lien ne peuvent pas être publiés, AST conserve les fichiers. Le bouton **Réessayer la transmission** permet à l’organisateur de reprendre l’envoi sans régénérer.

Le portail web doit être actif et son URL publique (`WEB_BASE_URL`) correctement configurée pour que le lien soit utilisable à distance. Les archives temporaires expirées sont supprimées au démarrage et toutes les heures lorsque le portail tourne ; un accès à un lien expiré est refusé et retire aussi le fichier.

Le message de préparation devient un message de fin sans noms de joueurs ni boutons actifs. Le salon est immédiatement disponible pour une nouvelle préparation. Le portail ouvert indique que la préparation est terminée et arrête ses actualisations.

L’URL du WebHost est obligatoire à la création, avec **https://archipelago.gg** par défaut. Avec un WebHost compatible, AST y envoie le ZIP, crée la room puis installe le suivi dans la destination choisie. Si un fil est demandé, AST le crée à partir du tableau de préparation et le réutilise si l’installation doit être réessayée. Les alias suivent les slots générés et leurs auteurs. Si cette correspondance est incomplète, le bot signale les alias à compléter.

La personne qui lance ou programme la génération saisit son identifiant
utilisateur en privé, dans le champ placé juste au-dessus du calendrier.
Avec un WebHost, cet identifiant est obligatoire pour générer ou valider le
timer : il rattache la seed et la room à sa session pour les administrer.
S’il manque, le portail affiche un message sous le champ et y replace le curseur,
avant toute confirmation. Pour les anciennes préparations sans WebHost, le portail
propose le lien de session d’archipelago.gg ; l’enregistrement d’un identifiant
active cet hébergement sans recréer la préparation. AST fournit un lien vers la page `/session` du WebHost
choisi. Copiez l’identifiant unique affiché sur cette page. L’identifiant est
obligatoire pour l’hébergement automatique. Le bouton **Enregistrer l’identifiant**
le conserve chiffré pour cette préparation, y compris après rechargement ou
redémarrage. Le portail indique qui l’a renseigné, sans afficher l’identifiant.
Il est réutilisé pour le timer, la génération et les nouveaux essais.
Pour le changer, un gestionnaire doit d’abord cliquer **Supprimer l’identifiant** :
cela désactive le timer, qui devra être revalidé après la nouvelle saisie.
Une transmission WebHost déjà engagée conserve sa session pour éviter de créer
une seconde room. Les données privées restent supprimées lors de l’annulation
de la préparation ou de sa finalisation manuelle.
Un WebHost HTTP doit être explicitement autorisé dans `ARCHIPELAGO_ALLOWED_HOSTS`.

Dans une session partagée, la reprise se base sur l’identifiant du seed confirmé
par le WebHost. Si la réponse à l’envoi du ZIP est perdue avant cette confirmation,
le bot conserve le ZIP et demande une vérification manuelle de la session.

En cas d’échec, le ZIP reste disponible. **Réessayer la transmission** reprend l’hébergement ou le suivi à partir du résultat déjà enregistré. **Terminer manuellement** permet de terminer la préparation avec le ZIP et, si elle existe déjà, l’URL de la room hébergée. Sans WebHost, héberger le ZIP puis utiliser `/add-url` dans le salon de préparation. Le bot rappelle la destination de suivi choisie.

## Annuler et nettoyer

**Annuler** supprime définitivement les inscriptions, YAML courants, instantanés, historiques de génération, reçus d’envoi, informations de relance et fichiers de travail. Les validations individuelles déjà lancées se terminent avant la suppression de leurs fichiers. Une génération en cours reste verrouillée et ne peut pas être annulée par ce bouton.

Les suppressions sont limitées au répertoire de la préparation concernée sous `data/room-preparations/`. Les fichiers SQLite sont supprimés logiquement par des suppressions de lignes et leurs cascades ; les sauvegardes existantes ne sont pas réécrites. Les journaux d’audit techniques et les accès généraux au portail sont indépendants de la préparation et restent conservés. Le suivi des rooms existantes n’est pas supprimé.

Au redémarrage, AST reprend le nettoyage des préparations annulées et de celles dont la transmission a été enregistrée. Une génération interrompue revient à l’état fermé ; les validations individuelles interrompues doivent être relancées en redéposant les fichiers concernés. Aucune génération n’est relancée automatiquement.

La publication Discord et SQLite ne forment pas une transaction unique : un arrêt entre la publication du ZIP ou du lien et l’enregistrement de son reçu peut entraîner un nouvel envoi à la reprise.

## Vérification

Les tests couvrent les permissions, inscriptions concurrentes, propriété des YAML, validations, disponibilité, instantanés, suppressions en cascade et sur disque, réutilisation du salon, téléchargement temporaire après suppression, expiration, reprise et relances ciblées avec délai persistant. Le générateur et les envois sont simulés ; un essai réel Discord/Archipelago reste à faire sur l’instance déployée.
