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
| Saisie unifiée | Recherche de tickets dans le cache local + Jira / Azure DevOps, chronomètre ou durée libre (`1h30`, `45m`, `1.5`, `2:15`) |
| Mode autonome | Sans connecteur, tickets locaux `LOC-n` ; saisie possible sans ticket |
| Hors ligne | SQLite local = source de vérité ; saisies `En attente` renvoyées automatiquement au retour du réseau ; tickets assignés mis en cache |
| Visualisation | Onglet Historique : par jour (jours ouvrés vides en rouge), projet, ticket, origine ; export CSV |
| Alertes | Veille sans saisie, journée sous X h, semaine en retard au prorata — une fois par jour max |
| Tâche de fond | Icône système, rappels « toujours sur cette tâche ? », détection de verrouillage de session, arrêt du chronomètre à l'extinction |
| Teams | Microsoft Graph (présence, calendrier, historique d'appels) avec bascule automatique en mode dégradé (micro) ; pause/reprise du chronomètre, imputation ou création de ticket depuis la réunion |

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
- **Azure DevOps** : PAT (Work Items Read & Write) ; ajout au champ *Completed Work* (déduit de *Remaining Work*)
  + commentaire dans l'historique. Si le processus n'a pas ces champs, seul le commentaire est ajouté.
- **Kantree** : clé d'API personnelle ; espaces indiqués par leur ID. L'API publique n'a pas de saisie de temps :
  Kronos commente la carte (durée, date, commentaire) et cumule les heures dans un champ numérique si vous en
  indiquez un (ex. « Temps passé »). Les cartes non terminées des espaces sont proposées (pas de filtre « assignées à moi »
  documenté dans l'API).
- **Zoho Projects** : OAuth « Self Client » (console API Zoho du bon centre de données) — Client ID, Client Secret et
  un code généré avec les scopes `ZohoProjects.portals.READ, projects.READ, tasks.READ, tasks.CREATE, timesheets.CREATE`,
  échangé par Kronos contre un jeton de rafraîchissement chiffré. Tâches « Mes tâches » du portail ; le temps est
  enregistré en *time log* (`hh:mm`, facturable ou non).

Les jetons sont chiffrés avec DPAPI (compte Windows courant).

**Ajouter un outil** : écrire un connecteur (`IProjectConnector`, en général en héritant de `ConnectorBase`) et son
descripteur (`IConnectorDescriptor` : libellés, champs de configuration, validation, préparation OAuth éventuelle),
puis l'ajouter à `ConnectorRegistry.BuiltIn`. L'écran Connecteurs se construit à partir des champs du descripteur :
ni le cœur ni l'interface ne changent.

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
