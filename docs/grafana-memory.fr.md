# Mémoire et notifications dans Grafana

Le dashboard AST comporte les sections **Memory & SQLite** et
**Notification backlog & collector**. Les panneaux existants sont conservés.
Le détail des notifications suspendues par destination nécessite la version du
bot exposant `ast_notification_deliveries_suspended`.

## Importer la version préparée

Le fichier `wiki/Grafana-Dashboard.json` est un dashboard complet au même
format `dashboard.grafana.app/v2` que l'export fourni. Il conserve les panneaux,
filtres, référence de source Prometheus et identité de cet export.

Dans Grafana, utiliser **Dashboards → New → Import**, puis charger ce JSON et
vérifier le dashboard de destination.

Pour l'éditeur **JSON Model** qui attend `annotations`, `cursorSync`, `elements`,
`layout`, `title`, etc. directement à la racine, utiliser plutôt
`artifacts/Grafana-AST-memory-editor.json`. Ce fichier contient uniquement le
contenu de `spec`, avec les mêmes 76 panneaux issus de l'export utilisateur.
Ne pas coller l'enveloppe `apiVersion`/`metadata`/`spec` dans cet éditeur : elle
provoquerait les erreurs « Missing property » sur les champs du dashboard.

Le fichier `wiki/Grafana-Dashboard.json` contient la version de référence du dépôt
(son contenu `spec`, sans l'enveloppe de métadonnées de l'instance Grafana).

Sélectionner le job et l'instance avec **AST job (health panels)** et
**AST instance (health panels)**. Ces choix filtrent les deux nouvelles sections ;
les anciens panneaux conservent leurs filtres guilde/room/joueur. Les options
proviennent d'`ast_info` pour distinguer les instances AST des autres applications
supervisées. L'option All regroupe les valeurs trouvées, sans ouvrir le filtre à
tous les jobs Prometheus.

## Mesures affichées

| Panneau | Mesure / interprétation |
| --- | --- |
| Process resident memory (RSS) | `process_working_set_bytes`, RAM résidente du processus |
| Managed objects (estimate) | `dotnet_total_memory_bytes`, estimation des objets .NET alloués |
| GC committed memory | `ast_gc_committed_bytes`, mémoire engagée au dernier GC |
| SQLite native allocations | `ast_sqlite_memory_bytes`, allocations suivies par SQLite |
| Memory over time | Comparaison des quatre mesures et de `ast_gc_fragmented_bytes` |
| GC collections per minute | `rate(dotnet_collection_count_total[...]) * 60`, par génération |
| Process RSS growth | Tendance linéaire de la RAM sur 30 minutes, en Mio/heure |
| Pending / failed / in progress | `ast_event_deliveries`, par état (`pending`, `failed`, `delivering`) |
| Suspended deliveries (base 5.0.22) | `ast_event_deliveries{state="suspended"}`, notifications conservées jusqu'au retour de l'accès Discord |
| Database metrics age | Temps depuis `ast_metrics_collection_last_success_timestamp_seconds` |
| Unfinished deliveries over time | Historique des états non terminés, sans le cumul des livraisons terminées |
| Process uptime | Temps depuis `process_start_time_seconds` |
| Backlog net growth | Tendance nette de la file sur 30 minutes, en événements/minute |

Le panneau de tendance de la file utilise `deriv()` sur les gauges : négatif =
rattrapage net, positif = accumulation. Il ne donne **pas** le débit réel d'envoi.
Les nouveaux événements et les suppressions de rooms influencent cette pente.
Un `rate()` sur le nombre de livraisons terminées serait trompeur, car cette
métrique est une gauge du contenu de la base, pas un compteur monotone.

Depuis la base `5.0.22`, les notifications d'un salon inaccessible passent en
`suspended`, avec conservation sans limite de durée. Leurs tentatives sont en
pause jusqu'à ce qu'une vérification d'accès permette de reprendre toute la file.
Le dashboard de référence inclut `suspended` dans la courbe des livraisons non
terminées et dans la tendance du backlog. Un passage de `pending` à `suspended`
ne doit pas être interprété comme un envoi réussi. Le nombre de salons suspendus
est disponible via `ast_notification_destinations_suspended`.


## Identifier les serveurs et salons/fils suspendus

Le panneau **Suspended notifications by destination**, dans **Notification
backlog & collector**, liste le bot, l’instance, le serveur, le salon ou fil,
le nombre de notifications suspendues et les deux IDs Discord. Un clic sur la
destination ouvre Discord. Les noms viennent du cache Discord du bot, sans appel
réseau supplémentaire. Si un nom est inconnu, les IDs restent exploitables.

Cette vue nécessite le redéploiement du bot avec la nouvelle métrique et
l’import du fichier `wiki/Grafana-Dashboard.json`. Attendez ensuite une collecte
SQLite et un scrape Prometheus. La métrique globale `ast_event_deliveries`
reste inchangée et ne permet pas, seule, de retrouver une destination.

Pour créer uniquement ce panneau dans un dashboard existant : visualisation
**Table**, source **Prometheus**, requête de type **Instant**, format **Table** :

```promql
sort_desc(ast_notification_deliveries_suspended{
  job=~"${ast_job:regex}",
  instance=~"${ast_instance:regex}"
} > 0)
```

Sans les variables du dashboard, utilisez simplement :

```promql
sort_desc(ast_notification_deliveries_suspended > 0)
```

Les destinations résolues disparaissent de cette vue après la prochaine collecte.
Seules les suspensions actives sont publiées ; les anciennes étiquettes sont
retirées, notamment lors d’un changement de nom. Cette vue expose uniquement
les notifications Discord, sans données de joueurs ni contenu de messages.

Un tableau vide correspond à l’absence de suspensions actives **ou** à une
métrique pas encore disponible : vérifiez d’abord le build et la fraîcheur de
la collecte, puis le compteur global de suspensions.

## Lire les résultats correctement

- Les courbes mémoire **ne doivent pas être additionnées** : elles se recouvrent
  ou utilisent des comptabilités différentes.
- Le RSS n'est pas la consommation totale du service systemd : le cache de
  fichiers et les autres charges du cgroup nécessitent un exporteur système
  distinct. Ne pas comparer directement les 667 Mio RSS et les 2,5 Go du service.
- Les mesures du GC correspondent à sa dernière collecte ; elles peuvent rester
  constantes entre deux collectes.
- Les métriques mémoire sont mises à jour à chaque scrape Prometheus, mais les
  gauges SQL (livraisons, rooms...) sont actualisées par AST **environ toutes les
  cinq minutes**. Augmenter le rafraîchissement Grafana ne change pas ce délai.
- Une métrique absente ou indisponible reste **No data**, pas un zéro artificiel.
- La taille de la base, les pages libres et le nombre de snapshots purgés ne sont
  pas encore exposés par le bot. Aucun panneau n'invente ces métriques.
- Le JSON contient des suggestions de seuils, sans créer de règles d'alerte.
  Configurer les alertes Grafana séparément, avec des seuils adaptés à la charge.

Les JSON sont contrôlés pour les identifiants uniques, les références de panneaux,
l'absence de chevauchement, la préservation des panneaux existants et les noms de
métriques. Le rendu et l'exécution des requêtes doivent être vérifiés après import
dans l'instance Grafana réelle.
