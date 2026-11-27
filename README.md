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
| Teams | Détection locale des appels, pause/reprise du chronomètre, imputation ou création de ticket depuis la réunion |

## Détection Teams sans Microsoft Graph

1. **Durée** : Windows enregistre l'usage du micro par application
   (`HKCU\…\CapabilityAccessManager\ConsentStore\microphone`). Teams utilise le micro ⇒ appel en cours.
2. **Avec qui / quoi** : titre des fenêtres Teams (nom de la réunion ou de l'interlocuteur).
3. **Participants** : calendrier d'Outlook *classique* via COM, s'il est ouvert (le « nouvel Outlook » n'expose pas COM).

Tout reste sur le poste. Limites : un autre usage du micro dans Teams (test audio) est vu comme un appel
(filtré par la durée minimale) ; les conversations écrites ne sont pas détectées ; le format des titres
de fenêtres peut varier selon les versions de Teams.

## Connecteurs

- **Jira Cloud** : e-mail + jeton d'API ; le temps est envoyé en *worklog*.
- **Azure DevOps** : PAT (Work Items Read & Write) ; ajout au champ *Completed Work* (déduit de *Remaining Work*)
  + commentaire dans l'historique. Si le processus n'a pas ces champs, seul le commentaire est ajouté.

Les jetons sont chiffrés avec DPAPI (compte Windows courant). Ajouter un outil (Kantree, Zoho…) =
implémenter `IProjectConnector` et l'enregistrer dans `ConnectorFactory`.

## Architecture

```
src/Kronos.Core            Domaine et règles métier, sans dépendance (testable)
src/Kronos.Infrastructure  SQLite, DPAPI, connecteurs HTTP, détection Teams, Outlook COM
src/Kronos.App             WPF (MVVM, CommunityToolkit.Mvvm), icône système, agent de fond
tests/Kronos.Tests         xUnit : règles, services sur SQLite réel, connecteurs sur HTTP simulé
```

Données : `%LOCALAPPDATA%\Kronos\kronos.db` (erreurs : `errors.log` dans le même dossier).
