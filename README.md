# Kronos — saisie des temps pour développeurs

Application Windows (.NET 10 / WPF) qui centralise la saisie des temps sur plusieurs outils de gestion de projet,
tourne en tâche de fond et fonctionne hors ligne.

## Lancer

```powershell
dotnet build Kronos.sln
dotnet run --project src/Kronos.App          # ouvre la fenêtre
dotnet test                                  # tests unitaires et d'intégration
dotnet publish src/Kronos.App -c Release -r win-x64 --self-contained   # exécutable distribuable
```

Fermer la fenêtre réduit Kronos dans la zone de notification ; « Quitter » est dans le menu de l'icône.
Option `--background` : démarrage sans fenêtre (utilisée par « Lancer à l'ouverture de session »).

## Fonctionnalités

| Besoin | Mise en œuvre |
|---|---|
| Saisie unifiée | Recherche de tickets dans le cache local + Jira / Azure DevOps, chronomètre ou durée libre (`1h30`, `45m`, `1.5`, `2:15`, ou à la seconde `5m30s`, `0:05:30`) |
| Mode autonome | Sans connecteur, tickets locaux `LOC-n` ; saisie possible sans ticket |
| Hors ligne | SQLite local = source de vérité ; saisies `En attente` renvoyées automatiquement au retour du réseau ; tickets assignés mis en cache |
| Correction | Durée, date, ticket et commentaire modifiables (✎ ou double-clic), même après envoi : la correction ou la suppression est répercutée dans l'outil (voir *Connecteurs*) |
| Traçabilité | Historique de chaque saisie (création, modifications avec valeurs avant / après, envois, corrections et retraits distants, échecs), conservé même après suppression |
| Visualisation | Onglet Historique : par jour (jours ouvrés vides en rouge), projet, ticket, origine ; export CSV |
| Alertes | Veille sans saisie, journée sous X h, semaine en retard au prorata — une fois par jour max |
| Tâche de fond | Icône système, rappels « toujours sur cette tâche ? », détection de verrouillage de session, arrêt du chronomètre à l'extinction |
| Teams | Microsoft Graph (présence, calendrier, historique d'appels) avec bascule automatique en mode dégradé (micro) ; pause/reprise du chronomètre, imputation ou création de ticket depuis la réunion ; **temps de reprise** paramétrable (5 min par défaut) ajouté à chaque réunion imputée — appel de 30 s → 5 min 30 imputées — ajustable réunion par réunion |
| Agents d'IA | Temps de Claude Code lu automatiquement, autres agents via `kronos-cli` ; ticket reconnu depuis la branche git, imputé après validation |

## Microsoft Teams : Microsoft Graph, avec mode dégradé

**Mode principal — Microsoft Graph** (onglet *Microsoft 365*, permissions déléguées, connexion MSAL dans le navigateur,
jetons en cache chiffré DPAPI) :

| Fonction | Permission | Apport |
|---|---|---|
| Présence en direct | `Presence.Read` | Début / fin d'appel ou de réunion (`InACall`, `InAConferenceCall`, `InAMeeting`, `Presenting`) |
| Calendrier | `Calendars.Read` | Sujet et participants de la réunion planifiée |
| Historique d'appels | `Chat.Read` | Messages « appel terminé » de Teams : durée exacte, participants, appels manqués pendant que Kronos était fermé (synchro toutes les 10 min) |

Ces permissions ne nécessitent normalement pas d'administrateur. Chaque fonction peut être décochée ; le bouton
*Vérifier les permissions* indique ce qui est accordé ou refusé.

**Mode dégradé — automatique** quand Microsoft 365 n'est pas configuré, pas connecté, ou qu'une permission est refusée :
- présence → usage du micro par Teams (`HKCU\…\CapabilityAccessManager\ConsentStore\microphone`) ;
- calendrier → Outlook *classique* via COM, s'il est ouvert ;
- historique → indisponible (seuls les appels vus en direct sont proposés).

Le mode actif est affiché dans l'onglet *Réunions*.

### Inscription Entra ID (une fois pour l'équipe)

1. Portail Azure → Microsoft Entra ID → *Inscriptions d'applications* → *Nouvelle inscription* (comptes de ce répertoire).
2. *Authentification* → plateforme *Applications mobiles et de bureau* → URI de redirection `http://localhost`.
3. *Autorisations d'API* → Microsoft Graph → *Déléguées* : `User.Read`, `Presence.Read`, `Calendars.Read`, `Chat.Read`.
4. Copier l'*ID d'application (client)* (et l'ID du tenant) dans l'onglet *Microsoft 365* de Kronos → *Se connecter*.

Si le tenant interdit le consentement utilisateur, un administrateur peut accorder le consentement pour l'organisation
à l'étape 3 ; en attendant, Kronos reste en mode dégradé.

## Connecteurs

- **Jira Cloud** : e-mail + jeton d'API ; le temps est envoyé en *worklog*.
- **Jira Server / Data Center** (Jira interne) : API v2, *Personal Access Token* (identifiant laissé vide) ou identifiant + mot de passe ; le temps est envoyé en *worklog*. Les appels passent par le proxy système.
- **Tickets Jira proposés** (Cloud et Data Center) : seuls les tickets **affectés à l'utilisateur et non terminés** (catégorie de statut
  « Terminé » : Closed, Done, Resolved…) sont proposés, y compris dans la recherche par texte. Une clé exacte (`ABC-123`)
  trouve aussi le ticket ouvert d'un collègue. À chaque rafraîchissement, les tickets clos ou réaffectés cessent d'être
  proposés (ils restent connus pour corriger les saisies existantes).
- **Tickets Jira créés** (bouton « Créer un ticket », depuis une réunion ou le sélecteur) : le ticket est **affecté à
  l'utilisateur**, ajouté au **sprint actif** d'un tableau Scrum du projet (API Agile de Jira Software) et passé **en cours**
  (transition vers « In Progress » / « En cours », à défaut le premier statut de la catégorie « En cours »). Si une de ces
  étapes échoue (pas de sprint actif, droits, workflow), le ticket reste créé et un avertissement l'indique.
- **Azure DevOps** : PAT (Work Items Read & Write) ; ajout au champ *Completed Work* (déduit de *Remaining Work*)
  + commentaire dans l'historique. Si le processus n'a pas ces champs, seul le commentaire est ajouté.
- **Kantree** : clé d'API personnelle ; espaces indiqués par leur ID. L'API publique n'a pas de saisie de temps :
  Kronos commente la carte (durée, date, commentaire) et cumule les heures dans un champ numérique si vous en
  indiquez un (ex. « Temps passé »). Les cartes non terminées des espaces sont proposées (pas de filtre « assignées à moi »
  documenté dans l'API).
- **Zoho Projects** : OAuth « Self Client » (console API Zoho du bon centre de données) — Client ID, Client Secret et
  un code généré avec les scopes `ZohoProjects.portals.READ, projects.READ, tasks.READ, tasks.CREATE, timesheets.CREATE, timesheets.UPDATE, timesheets.DELETE`,
  échangé par Kronos contre un jeton de rafraîchissement chiffré. Tâches « Mes tâches » du portail ; le temps est
  enregistré en *time log* (`hh:mm`, facturable ou non).

Les jetons sont chiffrés avec DPAPI (compte Windows courant).

**Correction d'un temps déjà envoyé** : Kronos garde ce qu'il a envoyé et, à la synchronisation suivante, aligne
l'outil sur la saisie corrigée.

| Outil | Correction (même ticket) | Changement de ticket / suppression |
|---|---|---|
| Jira | Worklog modifié en place (recréé s'il a été supprimé à la main) | Worklog supprimé, puis créé sur le nouveau ticket |
| Zoho Projects | Time log modifié en place | Time log supprimé, puis créé sur la nouvelle tâche |
| Azure DevOps | *Completed Work* / *Remaining Work* corrigés de la différence + commentaire de correction | Heures retirées (rendues au reste à faire) + commentaire d'annulation |
| Kantree | Champ de temps corrigé de la différence + commentaire de correction | Heures retirées du champ + commentaire d'annulation |

Une saisie supprimée après envoi reste en attente (masquée) jusqu'à son retrait effectif dans l'outil.
Pour Zoho, un connecteur enregistré avant cette version doit être réenregistré avec un nouveau code incluant les scopes
`timesheets.UPDATE` et `timesheets.DELETE`.

**Ajouter un outil** : écrire un connecteur (`IProjectConnector`, en général en héritant de `ConnectorBase`) et son
descripteur (`IConnectorDescriptor` : libellés, champs de configuration, validation, préparation OAuth éventuelle),
puis l'ajouter à `ConnectorRegistry.BuiltIn`. L'écran Connecteurs se construit à partir des champs du descripteur :
ni le cœur ni l'interface ne changent.

## Agents d'IA : temps imputé sur les tickets

Le temps de travail des agents d'IA arrive dans l'onglet **Sessions IA**, avec le ticket reconnu à partir de la
branche git (`feature/ABC-123-…`, `users/x/4512-…`, `AB#77`). Après validation, il est imputé comme une saisie normale
(worklog envoyé à l'outil) ; « Imputer toutes les sessions reconnues » valide en une fois celles dont le ticket est trouvé.

- **Claude Code** : lecture automatique de l'historique local (`%USERPROFILE%\.claude\projects`, ou `CLAUDE_CONFIG_DIR`),
  sans rien installer. Le temps actif est la somme des écarts entre deux échanges ; une pause plus longue que le seuil
  (5 min par défaut) n'est pas comptée. Les sessions sont découpées par jour et par branche.
- **GitHub Copilot, autres agents, scripts** : la commande `kronos-cli`, livrée à côté de `Kronos.exe`, déclare le temps
  (même base locale ; l'application n'a pas besoin d'être ouverte) :

  ```
  kronos-cli ai log --tool "GitHub Copilot" --duration 40m --summary "Refonte du formulaire de connexion"
  kronos-cli ai log --start 14:00 --end 15:30 --ticket ABC-123
  ```

  Sans `--ticket`, la référence est déduite de la branche du dossier courant. Avec `--session <id>`, une nouvelle
  déclaration met à jour la précédente (utile pour un hook appelé plusieurs fois).

Le temps des agents s'ajoute au vôtre : s'ils travaillent pendant que votre chronomètre tourne sur le même ticket,
les deux sont imputés.

## Architecture

```
src/Kronos.Core            Domaine, règles métier et abstractions — aucune dépendance (ni SQLite, ni HTTP, ni WPF)
src/Kronos.Infrastructure  Implémentations : SQLite, DPAPI, connecteurs HTTP + descripteurs, Microsoft Graph (MSAL),
                           détection locale Teams, Outlook COM
src/Kronos.App             WPF (MVVM, CommunityToolkit.Mvvm), services d'interface, icône système, agent de fond ;
                           App.xaml.cs = Composition Root (Microsoft.Extensions.DependencyInjection)
tests/Kronos.Tests         xUnit : règles, services sur SQLite réel, connecteurs sur HTTP simulé, ViewModels,
                           règles d'architecture (sens des dépendances)
```

Dépendances : `App → Infrastructure → Core` et `App → Core`. Seul `App.xaml.cs` connaît les classes concrètes de
l'infrastructure ; un test d'architecture vérifie que le cœur ne référence rien et que les ViewModels ne dépendent
que d'abstractions.

| Principe / pattern | Mise en œuvre |
|---|---|
| Inversion de dépendances | Interfaces déclarées dans Core, implémentées dans Infrastructure, assemblées par le conteneur d'injection |
| Ségrégation des interfaces | Un dépôt par agrégat : `ITimeEntryRepository`, `IWorkItemRepository`, `IConnectorRepository`, `IMeetingRepository`, `ISettingsStore`, `IRuntimeStateStore`, `IAlertLog` |
| Ouvert / fermé | Registre de descripteurs (`IConnectorRegistry`) : un nouvel outil n'impose aucune modification ailleurs |
| Adapter + Template Method | Chaque outil adapte son API à `IProjectConnector` ; `ConnectorBase` factorise HTTP, erreurs et test de connexion |
| Strategy avec repli | `HybridMeetingDetector` (Graph → micro), `FallbackCalendarReader` (Graph → Outlook) |
| Abstractions d'interface | `IDialogService`, `IUiDispatcher`, `IStartupRegistration`, `IMicrosoft365Session` : ViewModels testables sans fenêtre |
| Séparation préférences / état | Le chronomètre en cours et la dernière synchro d'appels sont stockés à part des préférences (`IRuntimeStateStore`) |
Données : `%LOCALAPPDATA%\Kronos\kronos.db` (erreurs : `errors.log` dans le même dossier).
